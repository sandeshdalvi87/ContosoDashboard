using System.Security.Claims;
using ContosoDashboard.Data;
using ContosoDashboard.Models;
using Microsoft.EntityFrameworkCore;

namespace ContosoDashboard.Services;

public interface IDocumentAuthorizationService
{
    Task<int?> GetUserIdAsync(ClaimsPrincipal principal, CancellationToken cancellationToken = default);
    Task<bool> CanReadAsync(ClaimsPrincipal principal, int documentId, CancellationToken cancellationToken = default);
    Task<bool> CanViewMetadataAsync(ClaimsPrincipal principal, int documentId, CancellationToken cancellationToken = default);
    Task<bool> CanManageAsync(ClaimsPrincipal principal, int documentId, CancellationToken cancellationToken = default);
    Task<bool> CanDeleteAsync(ClaimsPrincipal principal, int documentId, CancellationToken cancellationToken = default);
    Task<bool> IsAdministratorAsync(ClaimsPrincipal principal, CancellationToken cancellationToken = default);
}

public sealed class DocumentAuthorizationService : IDocumentAuthorizationService
{
    private readonly ApplicationDbContext _context;

    public DocumentAuthorizationService(ApplicationDbContext context) => _context = context;

    public async Task<int?> GetUserIdAsync(
        ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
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

    public async Task<bool> CanReadAsync(
        ClaimsPrincipal principal,
        int documentId,
        CancellationToken cancellationToken = default)
    {
        var userId = await GetUserIdAsync(principal, cancellationToken);
        if (userId is null)
        {
            return false;
        }

        return await _context.Documents.AsNoTracking()
            .Where(document => document.DocumentId == documentId &&
                document.State == DocumentState.Available)
            .AnyAsync(document =>
                document.OwnerId == userId.Value ||
                (document.ProjectId.HasValue &&
                 _context.ProjectMembers.Any(member =>
                     member.ProjectId == document.ProjectId.Value && member.UserId == userId.Value)) ||
                _context.DocumentShares.Any(share =>
                    share.DocumentId == document.DocumentId &&
                    (share.UserId == userId.Value ||
                     (share.TeamId.HasValue &&
                      _context.TeamMembers.Any(member =>
                          member.TeamId == share.TeamId.Value && member.UserId == userId.Value)))),
                cancellationToken);
    }

    public async Task<bool> CanViewMetadataAsync(
        ClaimsPrincipal principal,
        int documentId,
        CancellationToken cancellationToken = default)
    {
        var userId = await GetUserIdAsync(principal, cancellationToken);
        if (userId is null)
        {
            return false;
        }

        var isOwner = await _context.Documents.AsNoTracking()
            .AnyAsync(document => document.DocumentId == documentId && document.OwnerId == userId.Value,
                cancellationToken);
        return isOwner || await CanReadAsync(principal, documentId, cancellationToken);
    }

    public async Task<bool> CanManageAsync(
        ClaimsPrincipal principal,
        int documentId,
        CancellationToken cancellationToken = default)
    {
        var userId = await GetUserIdAsync(principal, cancellationToken);
        return userId.HasValue && await _context.Documents.AsNoTracking()
            .AnyAsync(document =>
                document.DocumentId == documentId &&
                document.OwnerId == userId.Value &&
                document.State != DocumentState.Deleting,
                cancellationToken);
    }

    public async Task<bool> CanDeleteAsync(
        ClaimsPrincipal principal,
        int documentId,
        CancellationToken cancellationToken = default)
    {
        var userId = await GetUserIdAsync(principal, cancellationToken);
        if (userId is null)
        {
            return false;
        }

        return await _context.Documents.AsNoTracking()
            .AnyAsync(document =>
                document.DocumentId == documentId &&
                document.State != DocumentState.Deleting &&
                (document.OwnerId == userId.Value ||
                 (document.ProjectId.HasValue &&
                  _context.Projects.Any(project =>
                      project.ProjectId == document.ProjectId.Value &&
                      project.ProjectManagerId == userId.Value))),
                cancellationToken);
    }

    public async Task<bool> IsAdministratorAsync(
        ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        var userId = await GetUserIdAsync(principal, cancellationToken);
        return userId.HasValue && await _context.Users.AsNoTracking()
            .AnyAsync(user => user.UserId == userId.Value && user.Role == UserRole.Administrator,
                cancellationToken);
    }
}
