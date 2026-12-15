using ContosoDashboard.Data;
using ContosoDashboard.Models;
using Microsoft.EntityFrameworkCore;

namespace ContosoDashboard.Services;

public enum ScanProcessOutcome
{
    Published,
    Rejected,
    RetryScheduled,
    Failed,
    Skipped
}

public sealed record ScanProcessResult(ScanProcessOutcome Outcome, string? ErrorCode = null);

public sealed class ScanJobProcessor
{
    private readonly ApplicationDbContext _context;
    private readonly IDocumentStorage _storage;
    private readonly IMalwareScanner _scanner;
    private readonly int _maximumAttempts;
    private readonly int _leaseDurationSeconds;
    private readonly int _maximumRetryDelaySeconds;

    public ScanJobProcessor(
        ApplicationDbContext context,
        IDocumentStorage storage,
        IMalwareScanner scanner,
        IConfiguration configuration)
    {
        _context = context;
        _storage = storage;
        _scanner = scanner;
        _maximumAttempts = ReadInt(configuration, "DocumentScanQueue:MaximumAttempts", 5, 1, 20);
        _leaseDurationSeconds = ReadInt(configuration, "DocumentScanQueue:LeaseDurationSeconds", 120, 10, 3600);
        _maximumRetryDelaySeconds = ReadInt(configuration, "DocumentScanQueue:MaximumRetryDelaySeconds", 60, 1, 3600);
    }

    public async Task<ScanProcessResult> ProcessAsync(
        string opaqueJobId,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParseExact(opaqueJobId, "N", out _))
        {
            return new ScanProcessResult(ScanProcessOutcome.Skipped, "invalid_job_token");
        }

        var job = await _context.ScanJobs
            .Include(scanJob => scanJob.Document)
            .SingleOrDefaultAsync(scanJob => scanJob.ExternalJobToken == opaqueJobId, cancellationToken);
        if (job is null || IsTerminal(job.State))
        {
            return new ScanProcessResult(ScanProcessOutcome.Skipped);
        }

        var now = DateTime.UtcNow;
        if (job.LeaseExpiry.HasValue && job.LeaseExpiry.Value > now)
        {
            return new ScanProcessResult(ScanProcessOutcome.Skipped, "job_lease_active");
        }

        var document = job.Document;
        if (!IsCurrentCandidate(document, job) || document.State == DocumentState.Deleting)
        {
            await MarkStaleJobAsync(job, cancellationToken);
            await CleanupAsync(job.QuarantineKey);
            return new ScanProcessResult(ScanProcessOutcome.Skipped, "stale_candidate");
        }

        job.State = ScanJobState.Scanning;
        job.AttemptCount++;
        job.LeaseExpiry = now.AddSeconds(_leaseDurationSeconds);
        job.UpdatedAt = now;
        job.ConcurrencyVersion++;
        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            _context.ChangeTracker.Clear();
            return new ScanProcessResult(ScanProcessOutcome.Skipped, "job_claimed_elsewhere");
        }

        await using var quarantined =
            await _storage.OpenQuarantineReadAsync(job.QuarantineKey, cancellationToken) ??
            await _storage.OpenPublishedReadAsync(job.QuarantineKey, cancellationToken);
        if (quarantined is null)
        {
            return await HandleScannerErrorAsync(job, document, "quarantine_object_missing", cancellationToken);
        }

        var scanResult = await _scanner.ScanAsync(quarantined, cancellationToken);
        if (scanResult.Verdict == MalwareScanVerdict.Error)
        {
            return await HandleScannerErrorAsync(
                job, document, string.IsNullOrWhiteSpace(scanResult.ErrorCode) ? "scanner_error" : scanResult.ErrorCode,
                cancellationToken);
        }

        await _context.Entry(job).ReloadAsync(cancellationToken);
        await _context.Entry(document).ReloadAsync(cancellationToken);
        if (job.State != ScanJobState.Scanning ||
            !job.LeaseExpiry.HasValue ||
            job.LeaseExpiry.Value <= DateTime.UtcNow)
        {
            return new ScanProcessResult(ScanProcessOutcome.Skipped, "job_lease_lost");
        }

        if (!IsCurrentCandidate(document, job) || document.State == DocumentState.Deleting)
        {
            await MarkStaleJobAsync(job, cancellationToken);
            await CleanupAsync(job.QuarantineKey);
            return new ScanProcessResult(ScanProcessOutcome.Skipped, "stale_candidate");
        }

        if (scanResult.Verdict == MalwareScanVerdict.Unsafe)
        {
            return await RejectCandidateAsync(job, document, cancellationToken);
        }

        var publishResult = await _storage.PublishAsync(job.QuarantineKey, cancellationToken);
        if (!publishResult.Succeeded)
        {
            return await HandleScannerErrorAsync(
                job, document, publishResult.ErrorCode ?? "storage_publish_failed", cancellationToken);
        }

        var oldStorageKey = document.CurrentVersionId == Guid.Empty ? null : document.StorageKey;
        var candidateKey = document.PendingStorageKey ?? job.QuarantineKey;
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        document.StorageKey = candidateKey;
        document.OriginalFileName = document.PendingOriginalFileName ?? document.OriginalFileName;
        document.ContentType = document.PendingContentType ?? document.ContentType;
        document.FileSize = document.PendingFileSize ?? document.FileSize;
        document.CurrentVersionId = job.CandidateVersionId;
        ClearPendingVersion(document);
        document.State = DocumentState.Available;
        document.UpdatedAt = DateTime.UtcNow;
        document.ConcurrencyVersion++;
        job.State = ScanJobState.Clean;
        job.LeaseExpiry = null;
        job.CompletedAt = DateTime.UtcNow;
        job.UpdatedAt = job.CompletedAt.Value;
        job.LastErrorCode = null;
        job.ConcurrencyVersion++;
        AddActivity(document.DocumentId, "scan", "clean");
        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        if (!string.IsNullOrEmpty(oldStorageKey) &&
            !string.Equals(oldStorageKey, candidateKey, StringComparison.Ordinal))
        {
            await CleanupAsync(oldStorageKey);
        }

        return new ScanProcessResult(ScanProcessOutcome.Published);
    }

    public async Task<ScanProcessResult> HandlePoisonAsync(
        string opaqueJobId,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParseExact(opaqueJobId, "N", out _))
        {
            return new ScanProcessResult(ScanProcessOutcome.Skipped, "invalid_job_token");
        }

        var job = await _context.ScanJobs
            .Include(scanJob => scanJob.Document)
            .SingleOrDefaultAsync(scanJob => scanJob.ExternalJobToken == opaqueJobId, cancellationToken);
        if (job is null || IsTerminal(job.State))
        {
            return new ScanProcessResult(ScanProcessOutcome.Skipped);
        }

        var document = job.Document;
        var now = DateTime.UtcNow;
        job.State = ScanJobState.Failed;
        job.LastErrorCode = "poison_queue";
        job.LeaseExpiry = null;
        job.CompletedAt = now;
        job.UpdatedAt = now;
        job.ConcurrencyVersion++;

        if (document.State != DocumentState.Deleting &&
            document.PendingVersionId == job.CandidateVersionId)
        {
            document.State = document.CurrentVersionId == Guid.Empty
                ? DocumentState.ScanFailed
                : DocumentState.Available;
            ClearPendingVersion(document);
            document.UpdatedAt = now;
            document.ConcurrencyVersion++;
        }

        var outbox = await _context.OutboxMessages
            .SingleOrDefaultAsync(message => message.ScanJobId == job.Id, cancellationToken);
        if (outbox is not null)
        {
            outbox.DispatchState = OutboxDispatchState.Failed;
            outbox.UpdatedAt = now;
        }

        AddActivity(document.DocumentId, "scan", "poison_queue");
        _context.Notifications.Add(new Notification
        {
            UserId = document.OwnerId,
            Title = "Document scan failed",
            Message = "A document could not be scanned and was not made available.",
            Type = NotificationType.SystemAnnouncement,
            Priority = NotificationPriority.Important,
            CreatedDate = now,
            IsRead = false
        });

        await _context.SaveChangesAsync(cancellationToken);
        await CleanupAsync(job.QuarantineKey);
        return new ScanProcessResult(ScanProcessOutcome.Failed, "poison_queue");
    }

    private async Task<ScanProcessResult> RejectCandidateAsync(
        ScanJob job,
        Document document,
        CancellationToken cancellationToken)
    {
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        job.State = ScanJobState.Rejected;
        job.LeaseExpiry = null;
        job.CompletedAt = DateTime.UtcNow;
        job.UpdatedAt = job.CompletedAt.Value;
        job.ConcurrencyVersion++;
        document.State = document.CurrentVersionId == Guid.Empty
            ? DocumentState.Rejected
            : DocumentState.Available;
        ClearPendingVersion(document);
        document.UpdatedAt = DateTime.UtcNow;
        document.ConcurrencyVersion++;
        AddActivity(document.DocumentId, "scan", "unsafe");
        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await CleanupAsync(job.QuarantineKey);
        return new ScanProcessResult(ScanProcessOutcome.Rejected, "unsafe_file");
    }

    private async Task<ScanProcessResult> HandleScannerErrorAsync(
        ScanJob job,
        Document document,
        string errorCode,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        job.LastErrorCode = errorCode.Length > 100 ? errorCode[..100] : errorCode;
        job.UpdatedAt = now;
        job.ConcurrencyVersion++;
        if (job.AttemptCount < _maximumAttempts)
        {
            var delaySeconds = Math.Min(
                _maximumRetryDelaySeconds,
                2 * (int)Math.Pow(2, Math.Max(0, job.AttemptCount - 1)));
            job.State = ScanJobState.Pending;
            job.LeaseExpiry = now.AddSeconds(delaySeconds);
            var outbox = await _context.OutboxMessages
                .SingleOrDefaultAsync(message => message.ScanJobId == job.Id, cancellationToken);
            if (outbox is not null)
            {
                outbox.DispatchState = OutboxDispatchState.Pending;
                outbox.UpdatedAt = now;
                outbox.DispatchedAt = null;
            }

            await _context.SaveChangesAsync(cancellationToken);
            return new ScanProcessResult(ScanProcessOutcome.RetryScheduled, errorCode);
        }

        job.State = ScanJobState.Failed;
        job.LeaseExpiry = null;
        job.CompletedAt = now;
        document.State = document.CurrentVersionId == Guid.Empty
            ? DocumentState.ScanFailed
            : DocumentState.Available;
        ClearPendingVersion(document);
        document.UpdatedAt = now;
        document.ConcurrencyVersion++;
        AddActivity(document.DocumentId, "scan", "failed");
        await _context.SaveChangesAsync(cancellationToken);
        await CleanupAsync(job.QuarantineKey);
        return new ScanProcessResult(ScanProcessOutcome.Failed, errorCode);
    }

    private async Task MarkStaleJobAsync(ScanJob job, CancellationToken cancellationToken)
    {
        job.State = ScanJobState.Failed;
        job.LastErrorCode = "stale_candidate";
        job.LeaseExpiry = null;
        job.CompletedAt = DateTime.UtcNow;
        job.UpdatedAt = job.CompletedAt.Value;
        job.ConcurrencyVersion++;
        await _context.SaveChangesAsync(cancellationToken);
    }

    private async Task CleanupAsync(string storageKey)
    {
        var result = await _storage.DeleteAsync(storageKey, CancellationToken.None);
        if (!result.Succeeded)
        {
            await _storage.MarkCleanupPendingAsync(storageKey, CancellationToken.None);
        }
    }

    private void AddActivity(int documentId, string action, string outcome)
    {
        _context.DocumentActivities.Add(new DocumentActivity
        {
            DocumentId = documentId,
            DocumentIdentifier = $"document:{documentId.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
            Actor = "system",
            Action = action,
            Outcome = outcome,
            Time = DateTime.UtcNow
        });
    }

    private static bool IsCurrentCandidate(Document document, ScanJob job) =>
        document.PendingVersionId == job.CandidateVersionId &&
        string.Equals(
            document.PendingStorageKey ?? document.StorageKey,
            job.QuarantineKey,
            StringComparison.Ordinal);

    private static void ClearPendingVersion(Document document)
    {
        document.PendingVersionId = null;
        document.PendingStorageKey = null;
        document.PendingOriginalFileName = null;
        document.PendingContentType = null;
        document.PendingFileSize = null;
    }

    private static bool IsTerminal(ScanJobState state) =>
        state is ScanJobState.Clean or ScanJobState.Rejected or ScanJobState.Failed;

    private static int ReadInt(IConfiguration configuration, string key, int fallback, int min, int max)
    {
        return int.TryParse(configuration[key], out var value)
            ? Math.Clamp(value, min, max)
            : fallback;
    }
}
