using System.Security.Claims;
using ContosoDashboard.Data;
using ContosoDashboard.Models;
using Microsoft.EntityFrameworkCore;

namespace ContosoDashboard.Services;

public sealed class DocumentDeletionService
{
    private readonly ApplicationDbContext _context;
    private readonly IDocumentAuthorizationService _authorization;
    private readonly IDocumentStorage _storage;

    public DocumentDeletionService(
        ApplicationDbContext context,
        IDocumentAuthorizationService authorization,
        IDocumentStorage storage)
    {
        _context = context;
        _authorization = authorization;
        _storage = storage;
    }

    public async Task<DocumentOperationResult> DeleteAsync(
        ClaimsPrincipal principal,
        int documentId,
        bool confirmed,
        CancellationToken cancellationToken = default)
    {
        if (!await _authorization.CanDeleteAsync(principal, documentId, cancellationToken))
        {
            return new DocumentOperationResult(false, "not_found_or_forbidden");
        }

        if (!confirmed)
        {
            return new DocumentOperationResult(false, "confirmation_required");
        }

        var document = await _context.Documents
            .SingleOrDefaultAsync(item => item.DocumentId == documentId, cancellationToken);
        if (document is null || document.State == DocumentState.Deleting)
        {
            return new DocumentOperationResult(false, "not_found_or_forbidden");
        }

        var now = DateTime.UtcNow;
        document.State = DocumentState.Deleting;
        document.UpdatedAt = now;
        document.ConcurrencyVersion++;
        _context.DocumentActivities.Add(new DocumentActivity
        {
            DocumentId = documentId,
            DocumentIdentifier = $"document:{documentId}",
            Actor = principal.FindFirstValue(ClaimTypes.NameIdentifier),
            Action = "delete",
            Time = now,
            Outcome = "confirmed"
        });

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            _context.ChangeTracker.Clear();
            return new DocumentOperationResult(false, "document_changed");
        }

        var keys = new HashSet<string>(StringComparer.Ordinal)
        {
            document.StorageKey
        };
        if (!string.IsNullOrWhiteSpace(document.PendingStorageKey))
        {
            keys.Add(document.PendingStorageKey);
        }

        var jobKeys = await _context.ScanJobs.AsNoTracking()
            .Where(job => job.DocumentId == documentId)
            .Select(job => job.QuarantineKey)
            .ToListAsync(cancellationToken);
        foreach (var key in jobKeys)
        {
            keys.Add(key);
        }

        var cleanupSucceeded = true;
        foreach (var key in keys)
        {
            var deleted = await _storage.DeleteAsync(key, cancellationToken);
            if (deleted.Succeeded)
            {
                continue;
            }

            cleanupSucceeded = false;
            await _storage.MarkCleanupPendingAsync(key, cancellationToken);
        }

        var activeLease = await _context.ScanJobs.AnyAsync(job =>
            job.DocumentId == documentId &&
            job.State == ScanJobState.Scanning &&
            job.LeaseExpiry.HasValue &&
            job.LeaseExpiry.Value > DateTime.UtcNow,
            cancellationToken);
        if (cleanupSucceeded && !activeLease)
        {
            await RemoveDocumentRecordAsync(document, cancellationToken);
        }

        return new DocumentOperationResult(
            true,
            cleanupSucceeded && !activeLease ? null : "cleanup_pending",
            documentId);
    }

    public async Task<int> ReconcileDeletingDocumentsAsync(CancellationToken cancellationToken = default)
    {
        var deletingDocuments = await _context.Documents
            .Where(document => document.State == DocumentState.Deleting)
            .OrderBy(document => document.UpdatedAt)
            .Take(100)
            .ToListAsync(cancellationToken);

        var removed = 0;
        foreach (var document in deletingDocuments)
        {
            var activeLease = await _context.ScanJobs.AnyAsync(job =>
                job.DocumentId == document.DocumentId &&
                job.State == ScanJobState.Scanning &&
                job.LeaseExpiry.HasValue &&
                job.LeaseExpiry.Value > DateTime.UtcNow,
                cancellationToken);
            if (activeLease)
            {
                continue;
            }

            var keys = new HashSet<string>(StringComparer.Ordinal) { document.StorageKey };
            if (!string.IsNullOrWhiteSpace(document.PendingStorageKey))
            {
                keys.Add(document.PendingStorageKey);
            }

            var jobKeys = await _context.ScanJobs.AsNoTracking()
                .Where(job => job.DocumentId == document.DocumentId)
                .Select(job => job.QuarantineKey)
                .ToListAsync(cancellationToken);
            foreach (var key in jobKeys)
            {
                keys.Add(key);
            }

            var allRemoved = true;
            foreach (var key in keys)
            {
                var deletion = await _storage.DeleteAsync(key, cancellationToken);
                if (!deletion.Succeeded)
                {
                    allRemoved = false;
                    await _storage.MarkCleanupPendingAsync(key, cancellationToken);
                }
            }

            if (allRemoved)
            {
                await RemoveDocumentRecordAsync(document, cancellationToken);
                removed++;
            }
        }

        return removed;
    }

    private async Task RemoveDocumentRecordAsync(Document document, CancellationToken cancellationToken)
    {
        var jobs = await _context.ScanJobs
            .Where(job => job.DocumentId == document.DocumentId)
            .ToListAsync(cancellationToken);
        var jobIds = jobs.Select(job => job.Id).ToArray();
        var outbox = await _context.OutboxMessages
            .Where(message => jobIds.Contains(message.ScanJobId))
            .ToListAsync(cancellationToken);
        _context.OutboxMessages.RemoveRange(outbox);
        _context.ScanJobs.RemoveRange(jobs);
        _context.Documents.Remove(document);
        await _context.SaveChangesAsync(cancellationToken);
    }
}
