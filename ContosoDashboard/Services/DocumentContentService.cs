using System.Security.Claims;
using ContosoDashboard.Data;
using ContosoDashboard.Models;
using Microsoft.EntityFrameworkCore;

namespace ContosoDashboard.Services;

public sealed record DocumentScanStatus(
    int DocumentId,
    string State,
    string Title,
    DateTime UpdatedAt,
    string? ErrorCode,
    bool ReplacementPending);

public sealed record DocumentContentResult(
    bool Found,
    Stream? Content = null,
    string? ContentType = null,
    string? FileName = null,
    bool Inline = false);

public sealed class DocumentContentService
{
    private static readonly IReadOnlyDictionary<string, (string ContentType, bool Previewable)> Formats =
        new Dictionary<string, (string, bool)>(StringComparer.OrdinalIgnoreCase)
        {
            [".pdf"] = ("application/pdf", true),
            [".png"] = ("image/png", true),
            [".jpg"] = ("image/jpeg", true),
            [".jpeg"] = ("image/jpeg", true),
            [".doc"] = ("application/msword", false),
            [".docx"] = ("application/vnd.openxmlformats-officedocument.wordprocessingml.document", false),
            [".xls"] = ("application/vnd.ms-excel", false),
            [".xlsx"] = ("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", false),
            [".ppt"] = ("application/vnd.ms-powerpoint", false),
            [".pptx"] = ("application/vnd.openxmlformats-officedocument.presentationml.presentation", false),
            [".txt"] = ("text/plain", false)
        };

    private readonly ApplicationDbContext _context;
    private readonly IDocumentStorage _storage;
    private readonly IDocumentActivityService _activity;

    public DocumentContentService(
        ApplicationDbContext context,
        IDocumentStorage storage,
        IDocumentActivityService activity)
    {
        _context = context;
        _storage = storage;
        _activity = activity;
    }

    public async Task<DocumentScanStatus?> GetScanStatusAsync(
        ClaimsPrincipal principal,
        int documentId,
        CancellationToken cancellationToken = default)
    {
        var userId = await GetUserIdAsync(principal, cancellationToken);
        var document = userId.HasValue
            ? await _context.Documents.AsNoTracking()
                .Where(item => item.DocumentId == documentId &&
                               item.OwnerId == userId.Value &&
                               item.State != DocumentState.Deleting)
                .Select(item => new
                {
                    item.DocumentId,
                    item.State,
                    item.Title,
                    item.UpdatedAt,
                    item.PendingVersionId,
                    item.CurrentVersionId,
                    LatestJobState = _context.ScanJobs
                        .Where(job => job.DocumentId == item.DocumentId)
                        .OrderByDescending(job => job.CreatedAt)
                        .Select(job => new { job.State, job.LastErrorCode })
                        .FirstOrDefault()
                })
                .SingleOrDefaultAsync(cancellationToken)
            : null;

        if (document is null)
        {
            await _activity.RecordAsync(principal, documentId, "status", "denied_or_missing", cancellationToken);
            return null;
        }

        await _activity.RecordAsync(principal, documentId, "status", "success", cancellationToken);
        return new DocumentScanStatus(
            document.DocumentId,
            document.PendingVersionId.HasValue && document.CurrentVersionId != Guid.Empty
                ? "ReplacementScanning"
                : document.LatestJobState?.State == ScanJobState.Scanning
                    ? "Scanning"
                    : document.State.ToString(),
            document.Title,
            document.UpdatedAt,
            NormalizeErrorCode(document.LatestJobState?.LastErrorCode),
            document.PendingVersionId.HasValue);
    }

    public async Task<DocumentContentResult> OpenAsync(
        ClaimsPrincipal principal,
        int documentId,
        bool preview,
        CancellationToken cancellationToken = default)
    {
        var userId = await GetUserIdAsync(principal, cancellationToken);
        var document = userId.HasValue
            ? await _context.Documents.AsNoTracking()
                .Where(item =>
                    item.DocumentId == documentId &&
                    item.State == DocumentState.Available &&
                    (item.OwnerId == userId.Value ||
                     (item.ProjectId.HasValue && _context.ProjectMembers.Any(member =>
                         member.ProjectId == item.ProjectId.Value && member.UserId == userId.Value)) ||
                     _context.DocumentShares.Any(share =>
                         share.DocumentId == item.DocumentId &&
                         (share.UserId == userId.Value ||
                          (share.TeamId.HasValue && _context.TeamMembers.Any(member =>
                              member.TeamId == share.TeamId.Value && member.UserId == userId.Value))))))
                .Select(item => new
                {
                    item.StorageKey,
                    item.OriginalFileName,
                    item.ContentType
                })
                .SingleOrDefaultAsync(cancellationToken)
            : null;

        if (document is null)
        {
            await _activity.RecordAsync(
                principal, documentId, preview ? "preview" : "download", "denied_or_missing", cancellationToken);
            return new DocumentContentResult(false);
        }

        var safeFileName = GetSafeFileName(document.OriginalFileName);
        var extension = Path.GetExtension(safeFileName);
        if (!Formats.TryGetValue(extension, out var format) ||
            (preview && !format.Previewable) ||
            !string.Equals(document.ContentType, format.ContentType, StringComparison.OrdinalIgnoreCase))
        {
            await _activity.RecordAsync(
                principal, documentId, preview ? "preview" : "download", "unsupported_content", cancellationToken);
            return new DocumentContentResult(false);
        }

        var content = await _storage.OpenPublishedReadAsync(document.StorageKey, cancellationToken);
        if (content is null)
        {
            await _activity.RecordAsync(
                principal, documentId, preview ? "preview" : "download", "storage_missing", cancellationToken);
            return new DocumentContentResult(false);
        }

        try
        {
            await _activity.RecordAsync(
                principal, documentId, preview ? "preview" : "download", "success", cancellationToken);
        }
        catch
        {
            await content.DisposeAsync();
            throw;
        }

        return new DocumentContentResult(true, content, format.ContentType, safeFileName, preview);
    }

    private async Task<int?> GetUserIdAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        if (principal.Identity?.IsAuthenticated != true ||
            !int.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) ||
            userId <= 0)
        {
            return null;
        }

        return await _context.Users.AsNoTracking()
            .Where(user => user.UserId == userId)
            .Select(user => (int?)user.UserId)
            .SingleOrDefaultAsync(cancellationToken);
    }

    private static string GetSafeFileName(string fileName)
    {
        var basename = fileName.Replace('\\', '/').Split('/').LastOrDefault() ?? "document";
        var safe = new string(basename
            .Where(character => !char.IsControl(character) && character is not '"' and not '/' and not '\\')
            .Take(180)
            .ToArray())
            .Trim();
        return string.IsNullOrWhiteSpace(safe) ? "document" : safe;
    }

    private static string? NormalizeErrorCode(string? errorCode)
    {
        if (string.IsNullOrWhiteSpace(errorCode))
        {
            return null;
        }

        var normalized = new string(errorCode
            .Where(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-')
            .Take(100)
            .ToArray());
        return string.IsNullOrEmpty(normalized) ? null : normalized;
    }
}
