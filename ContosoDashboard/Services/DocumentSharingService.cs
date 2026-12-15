using System.Security.Claims;
using ContosoDashboard.Data;
using ContosoDashboard.Models;
using Microsoft.EntityFrameworkCore;

namespace ContosoDashboard.Services;

public sealed record DocumentShareRecipient(int Id, string Name, string Kind);
public sealed record DocumentShareListItem(int ShareId, string Recipient, DateTime CreatedAt);
public sealed record DocumentSharingOptions(
    IReadOnlyList<DocumentShareRecipient> Recipients,
    IReadOnlyList<DocumentShareListItem> Shares);

public sealed class DocumentSharingService
{
    private readonly ApplicationDbContext _context;
    private readonly IDocumentAuthorizationService _authorization;
    private readonly INotificationService _notifications;

    public DocumentSharingService(
        ApplicationDbContext context,
        IDocumentAuthorizationService authorization,
        INotificationService notifications)
    {
        _context = context;
        _authorization = authorization;
        _notifications = notifications;
    }

    public async Task<DocumentOperationResult> ShareWithUserAsync(
        ClaimsPrincipal principal,
        int documentId,
        int recipientUserId,
        CancellationToken cancellationToken = default)
    {
        var sharerId = await GetAuthorizedOwnerAsync(principal, documentId, cancellationToken);
        if (!sharerId.HasValue)
        {
            return Failure("not_found_or_forbidden");
        }

        if (recipientUserId <= 0 ||
            recipientUserId == sharerId.Value ||
            !await _context.Users.AnyAsync(user => user.UserId == recipientUserId, cancellationToken))
        {
            return Failure("recipient_not_found");
        }

        var document = await GetAvailableDocumentAsync(documentId, cancellationToken);
        if (document is null)
        {
            return Failure("document_not_available");
        }

        if (await _context.DocumentShares.AnyAsync(
                share => share.DocumentId == documentId && share.UserId == recipientUserId,
                cancellationToken))
        {
            return Failure("share_already_exists");
        }

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        _context.DocumentShares.Add(new DocumentShare
        {
            DocumentId = documentId,
            UserId = recipientUserId,
            SharerId = sharerId.Value,
            CreatedAt = DateTime.UtcNow
        });
        await _notifications.CreateDocumentShareNotificationsAsync([recipientUserId], cancellationToken);
        AddActivity(principal, documentId, "share", "user");
        try
        {
            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new DocumentOperationResult(true, DocumentId: documentId);
        }
        catch (DbUpdateException)
        {
            _context.ChangeTracker.Clear();
            return Failure("share_already_exists");
        }
    }

    public async Task<DocumentOperationResult> ShareWithTeamAsync(
        ClaimsPrincipal principal,
        int documentId,
        int teamId,
        CancellationToken cancellationToken = default)
    {
        var sharerId = await GetAuthorizedOwnerAsync(principal, documentId, cancellationToken);
        if (!sharerId.HasValue)
        {
            return Failure("not_found_or_forbidden");
        }

        if (teamId <= 0 || !await _context.Teams.AnyAsync(team => team.TeamId == teamId, cancellationToken))
        {
            return Failure("team_not_found");
        }

        var document = await GetAvailableDocumentAsync(documentId, cancellationToken);
        if (document is null)
        {
            return Failure("document_not_available");
        }

        if (await _context.DocumentShares.AnyAsync(
                share => share.DocumentId == documentId && share.TeamId == teamId,
                cancellationToken))
        {
            return Failure("share_already_exists");
        }

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        _context.DocumentShares.Add(new DocumentShare
        {
            DocumentId = documentId,
            TeamId = teamId,
            SharerId = sharerId.Value,
            CreatedAt = DateTime.UtcNow
        });
        var recipientIds = await _context.TeamMembers.AsNoTracking()
            .Where(member => member.TeamId == teamId &&
                             member.UserId != sharerId.Value &&
                             member.User.InAppNotificationsEnabled)
            .Select(member => member.UserId)
            .Distinct()
            .ToListAsync(cancellationToken);
        await _notifications.CreateDocumentShareNotificationsAsync(recipientIds, cancellationToken);
        AddActivity(principal, documentId, "share", "team");
        try
        {
            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new DocumentOperationResult(true, DocumentId: documentId);
        }
        catch (DbUpdateException)
        {
            _context.ChangeTracker.Clear();
            return Failure("share_already_exists");
        }
    }

    public async Task<DocumentOperationResult> RevokeAsync(
        ClaimsPrincipal principal,
        int documentId,
        int documentShareId,
        CancellationToken cancellationToken = default)
    {
        if (!await _authorization.CanManageAsync(principal, documentId, cancellationToken))
        {
            return Failure("not_found_or_forbidden");
        }

        var share = await _context.DocumentShares.SingleOrDefaultAsync(
            item => item.DocumentShareId == documentShareId && item.DocumentId == documentId,
            cancellationToken);
        if (share is null)
        {
            return Failure("share_not_found");
        }

        _context.DocumentShares.Remove(share);
        AddActivity(principal, documentId, "share", "revoked");
        await _context.SaveChangesAsync(cancellationToken);
        return new DocumentOperationResult(true, DocumentId: documentId);
    }

    public async Task<DocumentSharingOptions?> GetOptionsAsync(
        ClaimsPrincipal principal,
        int documentId,
        CancellationToken cancellationToken = default)
    {
        if (!await _authorization.CanManageAsync(principal, documentId, cancellationToken))
        {
            return null;
        }

        var users = await _context.Users.AsNoTracking()
            .OrderBy(user => user.DisplayName)
            .Select(user => new DocumentShareRecipient(user.UserId, user.DisplayName, "user"))
            .ToListAsync(cancellationToken);
        var teams = await _context.Teams.AsNoTracking()
            .OrderBy(team => team.Name)
            .Select(team => new DocumentShareRecipient(team.TeamId, team.Name, "team"))
            .ToListAsync(cancellationToken);
        var shares = await _context.DocumentShares.AsNoTracking()
            .Where(share => share.DocumentId == documentId)
            .Include(share => share.User)
            .Include(share => share.Team)
            .OrderBy(share => share.CreatedAt)
            .ToListAsync(cancellationToken);
        var items = shares.Select(share => new DocumentShareListItem(
            share.DocumentShareId,
            share.User?.DisplayName ?? share.Team?.Name ?? "Removed recipient",
            share.CreatedAt)).ToArray();

        return new DocumentSharingOptions(users.Concat(teams).ToArray(), items);
    }

    private async Task<int?> GetAuthorizedOwnerAsync(
        ClaimsPrincipal principal,
        int documentId,
        CancellationToken cancellationToken)
    {
        if (!await _authorization.CanManageAsync(principal, documentId, cancellationToken))
        {
            return null;
        }

        return await _authorization.GetUserIdAsync(principal, cancellationToken);
    }

    private Task<Document?> GetAvailableDocumentAsync(int documentId, CancellationToken cancellationToken) =>
        _context.Documents.SingleOrDefaultAsync(
            document => document.DocumentId == documentId && document.State == DocumentState.Available,
            cancellationToken);

    private void AddActivity(ClaimsPrincipal principal, int documentId, string action, string outcome)
    {
        var actor = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        _context.DocumentActivities.Add(new DocumentActivity
        {
            DocumentId = documentId,
            DocumentIdentifier = $"document:{documentId}",
            Actor = int.TryParse(actor, out _) ? actor : null,
            Action = action,
            Time = DateTime.UtcNow,
            Outcome = outcome
        });
    }

    private static DocumentOperationResult Failure(string errorCode) => new(false, errorCode);
}
