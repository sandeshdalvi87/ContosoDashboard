using System.Security.Claims;
using ContosoDashboard.Data;
using ContosoDashboard.Models;
using Microsoft.EntityFrameworkCore;

namespace ContosoDashboard.Services;

public enum DocumentSortField
{
    Title,
    UploadedAt,
    Category,
    FileSize
}

public sealed record DocumentQueryOptions(
    string? SearchText = null,
    string? Category = null,
    int? ProjectId = null,
    DateTime? CreatedFrom = null,
    DateTime? CreatedThrough = null,
    DocumentSortField SortBy = DocumentSortField.UploadedAt,
    bool Descending = true,
    int Page = 1,
    int PageSize = 50);

public sealed record DocumentListItem(
    int DocumentId,
    string Title,
    string? Description,
    string Category,
    int? ProjectId,
    string? ProjectName,
    int OwnerId,
    string UploaderName,
    string OriginalFileName,
    string ContentType,
    long FileSize,
    DateTime CreatedAt,
    DocumentState State,
    bool ReplacementPending,
    string? ScanStatus,
    IReadOnlyList<string> Tags);

public sealed record DocumentPage(
    IReadOnlyList<DocumentListItem> Items,
    int TotalCount,
    int Page,
    int PageSize);

public sealed class DocumentQueryService
{
    private readonly ApplicationDbContext _context;
    private readonly IDocumentAuthorizationService _authorization;

    public DocumentQueryService(
        ApplicationDbContext context,
        IDocumentAuthorizationService authorization)
    {
        _context = context;
        _authorization = authorization;
    }

    public async Task<DocumentPage> SearchAsync(
        ClaimsPrincipal principal,
        DocumentQueryOptions options,
        CancellationToken cancellationToken = default)
    {
        var userId = await _authorization.GetUserIdAsync(principal, cancellationToken);
        if (!userId.HasValue)
        {
            return EmptyPage(options);
        }

        var query = ApplyOptions(AccessibleDocuments(userId.Value), options);
        return await MaterializePageAsync(query, options, cancellationToken);
    }

    public async Task<DocumentPage> GetMyDocumentsAsync(
        ClaimsPrincipal principal,
        DocumentQueryOptions options,
        CancellationToken cancellationToken = default)
    {
        var userId = await _authorization.GetUserIdAsync(principal, cancellationToken);
        if (!userId.HasValue)
        {
            return EmptyPage(options);
        }

        var query = _context.Documents.AsNoTracking()
            .Where(document =>
                document.OwnerId == userId.Value &&
                document.State != DocumentState.Deleting);
        query = ApplyOptions(query, options);
        return await MaterializePageAsync(query, options, cancellationToken);
    }

    public async Task<DocumentPage> GetProjectDocumentsAsync(
        ClaimsPrincipal principal,
        int projectId,
        DocumentQueryOptions options,
        CancellationToken cancellationToken = default)
    {
        var userId = await _authorization.GetUserIdAsync(principal, cancellationToken);
        if (!userId.HasValue || projectId <= 0)
        {
            return EmptyPage(options);
        }

        var query = AccessibleDocuments(userId.Value)
            .Where(document => document.ProjectId == projectId);
        query = ApplyOptions(query, options with { ProjectId = null });
        return await MaterializePageAsync(query, options, cancellationToken);
    }

    public async Task<DocumentPage> GetSharedWithMeAsync(
        ClaimsPrincipal principal,
        DocumentQueryOptions options,
        CancellationToken cancellationToken = default)
    {
        var userId = await _authorization.GetUserIdAsync(principal, cancellationToken);
        if (!userId.HasValue)
        {
            return EmptyPage(options);
        }

        var query = _context.Documents.AsNoTracking()
            .Where(document =>
                document.State == DocumentState.Available &&
                _context.DocumentShares.Any(share =>
                    share.DocumentId == document.DocumentId &&
                    (share.UserId == userId.Value ||
                     (share.TeamId.HasValue && _context.TeamMembers.Any(member =>
                         member.TeamId == share.TeamId.Value && member.UserId == userId.Value)))));
        query = ApplyOptions(query, options);
        return await MaterializePageAsync(query, options, cancellationToken);
    }

    private IQueryable<Document> AccessibleDocuments(int userId) =>
        _context.Documents.AsNoTracking()
            .Where(document =>
                (document.OwnerId == userId && document.State != DocumentState.Deleting) ||
                (document.State == DocumentState.Available &&
                 (document.OwnerId == userId ||
                  (document.ProjectId.HasValue && _context.ProjectMembers.Any(member =>
                      member.ProjectId == document.ProjectId.Value && member.UserId == userId)) ||
                  _context.DocumentShares.Any(share =>
                      share.DocumentId == document.DocumentId &&
                      (share.UserId == userId ||
                       (share.TeamId.HasValue && _context.TeamMembers.Any(member =>
                           member.TeamId == share.TeamId.Value && member.UserId == userId)))))));

    private IQueryable<Document> ApplyOptions(IQueryable<Document> query, DocumentQueryOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.SearchText))
        {
            var search = options.SearchText.Trim().ToLowerInvariant();
            query = query.Where(document =>
                document.Title.ToLower().Contains(search) ||
                (document.Description != null && document.Description.ToLower().Contains(search)) ||
                document.Tags.Any(tag => tag.Tag.ToLower().Contains(search)) ||
                _context.Users.Any(user =>
                    user.UserId == document.OwnerId && user.DisplayName.ToLower().Contains(search)) ||
                (document.ProjectId.HasValue && _context.Projects.Any(project =>
                    project.ProjectId == document.ProjectId.Value && project.Name.ToLower().Contains(search))));
        }

        if (!string.IsNullOrWhiteSpace(options.Category))
        {
            var category = options.Category.Trim().ToLowerInvariant();
            query = query.Where(document => document.Category.ToLower() == category);
        }

        if (options.ProjectId.HasValue)
        {
            query = query.Where(document => document.ProjectId == options.ProjectId.Value);
        }

        if (options.CreatedFrom.HasValue)
        {
            query = query.Where(document => document.CreatedAt >= options.CreatedFrom.Value);
        }

        if (options.CreatedThrough.HasValue)
        {
            var exclusiveEnd = options.CreatedThrough.Value.Date.AddDays(1);
            query = query.Where(document => document.CreatedAt < exclusiveEnd);
        }

        return query;
    }

    private static async Task<DocumentPage> MaterializePageAsync(
        IQueryable<Document> query,
        DocumentQueryOptions options,
        CancellationToken cancellationToken)
    {
        var page = Math.Max(1, options.Page);
        var pageSize = Math.Clamp(options.PageSize, 1, 200);
        var totalCount = await query.CountAsync(cancellationToken);
        var ordered = Order(query, options.SortBy, options.Descending);
        var documents = await ordered
            .Include(document => document.Project)
            .Include(document => document.Owner)
            .Include(document => document.Tags)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var items = documents.Select(document => new DocumentListItem(
            document.DocumentId,
            document.Title,
            document.Description,
            document.Category,
            document.ProjectId,
            document.Project?.Name,
            document.OwnerId,
            document.Owner.DisplayName,
            document.OriginalFileName,
            document.ContentType,
            document.FileSize,
            document.CreatedAt,
            document.State,
            document.PendingVersionId.HasValue,
            document.PendingVersionId.HasValue && document.CurrentVersionId != Guid.Empty
                ? "ReplacementScanning"
                : document.State.ToString(),
            document.Tags.Select(tag => tag.Tag).OrderBy(tag => tag, StringComparer.OrdinalIgnoreCase).ToArray()))
            .ToArray();

        return new DocumentPage(items, totalCount, page, pageSize);
    }

    private static IOrderedQueryable<Document> Order(
        IQueryable<Document> query,
        DocumentSortField sortBy,
        bool descending)
    {
        return (sortBy, descending) switch
        {
            (DocumentSortField.Title, false) => query.OrderBy(document => document.Title.ToLower()).ThenBy(document => document.DocumentId),
            (DocumentSortField.Title, true) => query.OrderByDescending(document => document.Title.ToLower()).ThenBy(document => document.DocumentId),
            (DocumentSortField.Category, false) => query.OrderBy(document => document.Category.ToLower()).ThenBy(document => document.DocumentId),
            (DocumentSortField.Category, true) => query.OrderByDescending(document => document.Category.ToLower()).ThenBy(document => document.DocumentId),
            (DocumentSortField.FileSize, false) => query.OrderBy(document => document.FileSize).ThenBy(document => document.DocumentId),
            (DocumentSortField.FileSize, true) => query.OrderByDescending(document => document.FileSize).ThenBy(document => document.DocumentId),
            (DocumentSortField.UploadedAt, false) => query.OrderBy(document => document.CreatedAt).ThenBy(document => document.DocumentId),
            _ => query.OrderByDescending(document => document.CreatedAt).ThenBy(document => document.DocumentId)
        };
    }

    private static DocumentPage EmptyPage(DocumentQueryOptions options) =>
        new([], 0, Math.Max(1, options.Page), Math.Clamp(options.PageSize, 1, 200));
}
