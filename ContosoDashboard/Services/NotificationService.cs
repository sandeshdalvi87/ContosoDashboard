using Microsoft.EntityFrameworkCore;
using ContosoDashboard.Data;
using ContosoDashboard.Models;

namespace ContosoDashboard.Services;

public interface INotificationService
{
    Task<List<Notification>> GetUserNotificationsAsync(int userId, bool unreadOnly = false);
    Task<Notification> CreateNotificationAsync(Notification notification);
    Task<int> NotifyProjectMembersOfUploadAsync(
        int projectId,
        int uploaderId,
        CancellationToken cancellationToken = default);
    Task<int> CreateDocumentShareNotificationsAsync(
        IReadOnlyCollection<int> recipientIds,
        CancellationToken cancellationToken = default);
    Task<bool> MarkAsReadAsync(int notificationId, int requestingUserId);
    Task<int> GetUnreadCountAsync(int userId);
}

public class NotificationService : INotificationService
{
    private readonly ApplicationDbContext _context;

    public NotificationService(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<List<Notification>> GetUserNotificationsAsync(int userId, bool unreadOnly = false)
    {
        var query = _context.Notifications
            .Where(n => n.UserId == userId);

        if (unreadOnly)
            query = query.Where(n => !n.IsRead);

        return await query
            .OrderByDescending(n => n.Priority)
            .ThenByDescending(n => n.CreatedDate)
            .Take(50)
            .ToListAsync();
    }

    public async Task<Notification> CreateNotificationAsync(Notification notification)
    {
        notification.CreatedDate = DateTime.UtcNow;
        notification.IsRead = false;

        _context.Notifications.Add(notification);
        await _context.SaveChangesAsync();

        return notification;
    }

    public async Task<int> NotifyProjectMembersOfUploadAsync(
        int projectId,
        int uploaderId,
        CancellationToken cancellationToken = default)
    {
        var recipientIds = await _context.ProjectMembers.AsNoTracking()
            .Where(member => member.ProjectId == projectId &&
                             member.UserId != uploaderId &&
                             member.User.InAppNotificationsEnabled)
            .Select(member => member.UserId)
            .Distinct()
            .ToListAsync(cancellationToken);

        foreach (var recipientId in recipientIds)
        {
            _context.Notifications.Add(new Notification
            {
                UserId = recipientId,
                Title = "New project document",
                Message = "A project document is waiting for security scanning. It will be available only after it passes.",
                Type = NotificationType.ProjectUpdate,
                Priority = NotificationPriority.Informational,
                CreatedDate = DateTime.UtcNow,
                IsRead = false
            });
        }

        if (recipientIds.Count > 0)
        {
            await _context.SaveChangesAsync(cancellationToken);
        }

        return recipientIds.Count;
    }

    public async Task<int> CreateDocumentShareNotificationsAsync(
        IReadOnlyCollection<int> recipientIds,
        CancellationToken cancellationToken = default)
    {
        var currentRecipients = await _context.Users.AsNoTracking()
            .Where(user => recipientIds.Contains(user.UserId) && user.InAppNotificationsEnabled)
            .Select(user => user.UserId)
            .Distinct()
            .ToListAsync(cancellationToken);

        foreach (var recipientId in currentRecipients)
        {
            _context.Notifications.Add(new Notification
            {
                UserId = recipientId,
                Title = "A document was shared with you",
                Message = "A document owner shared a document with you. Open Documents to view it.",
                Type = NotificationType.ProjectUpdate,
                Priority = NotificationPriority.Informational,
                CreatedDate = DateTime.UtcNow,
                IsRead = false
            });
        }

        if (currentRecipients.Count > 0)
        {
            await _context.SaveChangesAsync(cancellationToken);
        }

        return currentRecipients.Count;
    }

    public async Task<bool> MarkAsReadAsync(int notificationId, int requestingUserId)
    {
        var notification = await _context.Notifications.FindAsync(notificationId);
        if (notification == null) return false;

        // Authorization: Users can only mark their own notifications as read
        if (notification.UserId != requestingUserId)
        {
            return false; // User not authorized to mark this notification as read
        }

        notification.IsRead = true;
        await _context.SaveChangesAsync();

        return true;
    }

    public async Task<int> GetUnreadCountAsync(int userId)
    {
        return await _context.Notifications
            .CountAsync(n => n.UserId == userId && !n.IsRead);
    }
}
