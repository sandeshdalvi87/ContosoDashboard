using System.Security.Claims;
using ContosoDashboard.Data;
using ContosoDashboard.Models;
using Microsoft.EntityFrameworkCore;

namespace ContosoDashboard.Services;

public sealed record DocumentOperationResult(
    bool Succeeded,
    string? ErrorCode = null,
    int? DocumentId = null,
    Guid? CandidateVersionId = null);

public sealed class DocumentManagementService
{
    private readonly ApplicationDbContext _context;
    private readonly IDocumentAuthorizationService _authorization;
    private readonly IDocumentStorage _storage;
    private readonly IMalwareScanner _scanner;
    private readonly DocumentValidationService _validation;

    public DocumentManagementService(
        ApplicationDbContext context,
        IDocumentAuthorizationService authorization,
        IDocumentStorage storage,
        IMalwareScanner scanner,
        DocumentValidationService validation)
    {
        _context = context;
        _authorization = authorization;
        _storage = storage;
        _scanner = scanner;
        _validation = validation;
    }

    public async Task<DocumentOperationResult> UpdateMetadataAsync(
        ClaimsPrincipal principal,
        int documentId,
        string title,
        string? description,
        string category,
        IReadOnlyCollection<string>? tags,
        CancellationToken cancellationToken = default)
    {
        if (!await _authorization.CanManageAsync(principal, documentId, cancellationToken))
        {
            return Failure("not_found_or_forbidden");
        }

        var document = await _context.Documents
            .Include(item => item.Tags)
            .SingleOrDefaultAsync(item => item.DocumentId == documentId, cancellationToken);
        if (document is null || document.State == DocumentState.Deleting)
        {
            return Failure("not_found_or_forbidden");
        }

        var metadata = new DocumentUploadMetadata(title, description, category, document.ProjectId, tags);
        if (!DocumentValidationService.IsValidMetadata(metadata))
        {
            return Failure("invalid_metadata");
        }

        document.Title = title.Trim();
        document.Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        document.Category = category.Trim();
        _context.DocumentTags.RemoveRange(document.Tags);
        document.Tags.Clear();
        foreach (var tag in tags ?? [])
        {
            var normalized = tag.Trim().ToLowerInvariant();
            if (!document.Tags.Any(existing => existing.Tag == normalized))
            {
                document.Tags.Add(new DocumentTag { DocumentId = documentId, Tag = normalized });
            }
        }

        document.UpdatedAt = DateTime.UtcNow;
        document.ConcurrencyVersion++;
        _context.DocumentActivities.Add(CreateActivity(principal, documentId, "metadata", "updated"));
        try
        {
            await _context.SaveChangesAsync(cancellationToken);
            return new DocumentOperationResult(true, DocumentId: documentId);
        }
        catch (DbUpdateConcurrencyException)
        {
            _context.ChangeTracker.Clear();
            return Failure("document_changed");
        }
    }

    public async Task<DocumentOperationResult> ReplaceFileAsync(
        ClaimsPrincipal principal,
        int documentId,
        DocumentUploadFile file,
        CancellationToken cancellationToken = default)
    {
        if (!await _authorization.CanManageAsync(principal, documentId, cancellationToken))
        {
            return Failure("not_found_or_forbidden");
        }

        var document = await _context.Documents
            .Include(item => item.Tags)
            .SingleOrDefaultAsync(item => item.DocumentId == documentId, cancellationToken);
        if (document is null || document.State != DocumentState.Available)
        {
            return Failure("document_not_available");
        }

        if (document.PendingVersionId.HasValue)
        {
            return Failure("replacement_in_progress");
        }

        var readiness = await _scanner.CheckReadinessAsync(cancellationToken);
        if (!readiness.IsReady)
        {
            return Failure("scanner_unavailable");
        }

        var metadata = new DocumentUploadMetadata(
            document.Title,
            document.Description,
            document.Category,
            document.ProjectId,
            document.Tags.Select(tag => tag.Tag).ToArray());
        var validation = await _validation.ValidateAsync(
            file.Content, file.FileName, file.ContentType, metadata, cancellationToken);
        if (!validation.IsValid)
        {
            return Failure(validation.ErrorCode ?? "invalid_file");
        }

        var stored = await _storage.StoreQuarantineAsync(
            file.Content, DocumentValidationService.MaximumFileSizeBytes, cancellationToken);
        if (!stored.Succeeded || stored.StorageKey is null)
        {
            return Failure(stored.ErrorCode ?? "storage_write_failed");
        }

        var candidateVersionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        try
        {
            await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            document.PendingVersionId = candidateVersionId;
            document.PendingStorageKey = stored.StorageKey;
            document.PendingOriginalFileName = validation.SafeFileName;
            document.PendingContentType = validation.ContentType;
            document.PendingFileSize = stored.BytesWritten;
            document.UpdatedAt = now;
            document.ConcurrencyVersion++;

            var job = new ScanJob
            {
                DocumentId = document.DocumentId,
                CandidateVersionId = candidateVersionId,
                QuarantineKey = stored.StorageKey,
                ExternalJobToken = Guid.NewGuid().ToString("N"),
                State = ScanJobState.Pending,
                CreatedAt = now,
                UpdatedAt = now
            };
            _context.ScanJobs.Add(job);
            _context.OutboxMessages.Add(new OutboxMessage
            {
                ScanJob = job,
                DispatchState = OutboxDispatchState.Pending,
                CreatedAt = now,
                UpdatedAt = now
            });
            _context.DocumentActivities.Add(CreateActivity(principal, documentId, "replace", "pending_scan"));
            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new DocumentOperationResult(true, DocumentId: documentId, CandidateVersionId: candidateVersionId);
        }
        catch (Exception exception) when (exception is DbUpdateException or InvalidOperationException)
        {
            var cleanup = await _storage.DeleteAsync(stored.StorageKey, CancellationToken.None);
            if (!cleanup.Succeeded)
            {
                await _storage.MarkCleanupPendingAsync(stored.StorageKey, CancellationToken.None);
            }

            _context.ChangeTracker.Clear();
            return Failure(cleanup.Succeeded ? "replacement_persistence_failed" : "replacement_cleanup_pending");
        }
    }

    private static DocumentOperationResult Failure(string errorCode) => new(false, errorCode);

    private static DocumentActivity CreateActivity(
        ClaimsPrincipal principal,
        int documentId,
        string action,
        string outcome)
    {
        var actor = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        return new DocumentActivity
        {
            DocumentId = documentId,
            DocumentIdentifier = $"document:{documentId}",
            Actor = int.TryParse(actor, out _) ? actor : null,
            Action = action,
            Time = DateTime.UtcNow,
            Outcome = outcome
        };
    }
}
