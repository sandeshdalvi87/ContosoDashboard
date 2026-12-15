using System.Security.Claims;
using ContosoDashboard.Data;
using ContosoDashboard.Models;
using Microsoft.EntityFrameworkCore;

namespace ContosoDashboard.Services;

public sealed record DocumentUploadFile(string FileName, string ContentType, Stream Content);

public sealed record DocumentUploadItemResult(
    bool Accepted,
    int? DocumentId,
    DocumentState? State,
    string? ErrorCode,
    string? SafeFileName);

public sealed class DocumentUploadService
{
    private readonly ApplicationDbContext _context;
    private readonly IDocumentAuthorizationService _authorization;
    private readonly IDocumentStorage _storage;
    private readonly IMalwareScanner _scanner;
    private readonly DocumentValidationService _validation;
    private readonly INotificationService _notifications;
    private readonly int _maximumFiles;

    public DocumentUploadService(
        ApplicationDbContext context,
        IDocumentAuthorizationService authorization,
        IDocumentStorage storage,
        IMalwareScanner scanner,
        DocumentValidationService validation,
        INotificationService notifications,
        IConfiguration configuration)
    {
        _context = context;
        _authorization = authorization;
        _storage = storage;
        _scanner = scanner;
        _validation = validation;
        _notifications = notifications;
        _maximumFiles = int.TryParse(configuration["DocumentManagement:MaximumFilesPerUpload"], out var maximum)
            ? Math.Clamp(maximum, 1, 50)
            : 10;
    }

    public async Task<IReadOnlyList<DocumentUploadItemResult>> UploadAsync(
        ClaimsPrincipal principal,
        IReadOnlyCollection<DocumentUploadFile> files,
        DocumentUploadMetadata metadata,
        CancellationToken cancellationToken = default)
    {
        if (files.Count == 0)
        {
            return [Rejected("no_files_selected")];
        }

        if (files.Count > _maximumFiles)
        {
            return [Rejected("too_many_files")];
        }

        var ownerId = await _authorization.GetUserIdAsync(principal, cancellationToken);
        if (ownerId is null)
        {
            return [Rejected("authentication_required")];
        }

        if (metadata.ProjectId.HasValue)
        {
            var canAddToProject = await _context.Projects.AsNoTracking()
                .AnyAsync(project =>
                    project.ProjectId == metadata.ProjectId.Value &&
                    (project.ProjectManagerId == ownerId.Value ||
                     _context.ProjectMembers.Any(member =>
                         member.ProjectId == project.ProjectId && member.UserId == ownerId.Value)),
                    cancellationToken);
            if (!canAddToProject)
            {
                return [Rejected("project_not_found_or_forbidden")];
            }
        }

        var readiness = await _scanner.CheckReadinessAsync(cancellationToken);
        if (!readiness.IsReady)
        {
            return files.Select(_ => Rejected("scanner_unavailable")).ToArray();
        }

        var results = new List<DocumentUploadItemResult>(files.Count);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var validation = await _validation.ValidateAsync(
                file.Content,
                file.FileName,
                file.ContentType,
                metadata,
                cancellationToken);
            if (!validation.IsValid)
            {
                results.Add(Rejected(validation.ErrorCode ?? "invalid_file"));
                continue;
            }

            var stored = await _storage.StoreQuarantineAsync(
                file.Content,
                DocumentValidationService.MaximumFileSizeBytes,
                cancellationToken);
            if (!stored.Succeeded || stored.StorageKey is null)
            {
                results.Add(Rejected(stored.ErrorCode ?? "storage_write_failed"));
                continue;
            }

            var candidateVersionId = Guid.NewGuid();
            var document = new Document
            {
                OwnerId = ownerId.Value,
                ProjectId = metadata.ProjectId,
                Title = metadata.Title.Trim(),
                Description = string.IsNullOrWhiteSpace(metadata.Description)
                    ? null
                    : metadata.Description.Trim(),
                Category = metadata.Category.Trim(),
                OriginalFileName = validation.SafeFileName!,
                ContentType = validation.ContentType!,
                FileSize = stored.BytesWritten,
                StorageKey = stored.StorageKey,
                CurrentVersionId = Guid.Empty,
                PendingVersionId = candidateVersionId,
                PendingStorageKey = stored.StorageKey,
                PendingOriginalFileName = validation.SafeFileName,
                PendingContentType = validation.ContentType,
                PendingFileSize = stored.BytesWritten,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                State = DocumentState.PendingScan
            };
            foreach (var tag in metadata.Tags ?? [])
            {
                var normalizedTag = tag.Trim().ToLowerInvariant();
                if (!document.Tags.Any(existing => existing.Tag == normalizedTag))
                {
                    document.Tags.Add(new DocumentTag { Tag = normalizedTag });
                }
            }

            var scanJob = new ScanJob
            {
                CandidateVersionId = candidateVersionId,
                QuarantineKey = stored.StorageKey,
                ExternalJobToken = Guid.NewGuid().ToString("N"),
                State = ScanJobState.Pending,
                AttemptCount = 0,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                Document = document
            };
            var outboxMessage = new OutboxMessage
            {
                ScanJob = scanJob,
                DispatchState = OutboxDispatchState.Pending,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            try
            {
                await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
                _context.Documents.Add(document);
                _context.ScanJobs.Add(scanJob);
                _context.OutboxMessages.Add(outboxMessage);
                await _context.SaveChangesAsync(cancellationToken);
                _context.DocumentActivities.Add(new DocumentActivity
                {
                    DocumentId = document.DocumentId,
                    DocumentIdentifier = $"document:{document.DocumentId.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
                    Actor = ownerId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Action = "upload",
                    Time = DateTime.UtcNow,
                    Outcome = "pending_scan"
                });
                await _context.SaveChangesAsync(cancellationToken);
                if (metadata.ProjectId.HasValue)
                {
                    await _notifications.NotifyProjectMembersOfUploadAsync(
                        metadata.ProjectId.Value, ownerId.Value, cancellationToken);
                }

                await transaction.CommitAsync(cancellationToken);
                results.Add(new DocumentUploadItemResult(
                    true,
                    document.DocumentId,
                    DocumentState.PendingScan,
                    null,
                    document.OriginalFileName));
            }
            catch (OperationCanceledException)
            {
                var cleanup = await _storage.DeleteAsync(stored.StorageKey, CancellationToken.None);
                if (!cleanup.Succeeded)
                {
                    await _storage.MarkCleanupPendingAsync(stored.StorageKey, CancellationToken.None);
                }

                throw;
            }
            catch (Exception exception) when (exception is DbUpdateException or InvalidOperationException)
            {
                var cleanup = await _storage.DeleteAsync(stored.StorageKey, CancellationToken.None);
                if (!cleanup.Succeeded)
                {
                    await _storage.MarkCleanupPendingAsync(stored.StorageKey, CancellationToken.None);
                }

                _context.ChangeTracker.Clear();
                _ = exception;
                results.Add(Rejected(
                    cleanup.Succeeded ? "upload_persistence_failed" : "upload_failed_cleanup_pending"));
            }
        }

        return results;
    }

    private static DocumentUploadItemResult Rejected(string errorCode) =>
        new(false, null, null, errorCode, null);
}
