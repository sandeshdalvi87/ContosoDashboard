using System.Security.Claims;
using ContosoDashboard.Data;
using ContosoDashboard.Models;
using Microsoft.EntityFrameworkCore;

namespace ContosoDashboard.Services;

public sealed record TaskDocumentResult(bool Succeeded, string? ErrorCode = null);
public sealed record TaskDocumentListItem(
    int DocumentId,
    string Title,
    string OriginalFileName,
    string ContentType,
    long FileSize,
    DateTime CreatedAt);
public sealed record TaskDocumentCandidate(
    int DocumentId,
    string Title,
    string Category,
    bool RequiresOwnerConfirmation);
public sealed record TaskDocumentUploadResult(
    bool Succeeded,
    IReadOnlyList<DocumentUploadItemResult> Files,
    string? ErrorCode = null);

public sealed class TaskDocumentService
{
    private readonly ApplicationDbContext _context;
    private readonly IDocumentAuthorizationService _authorization;
    private readonly DocumentUploadService? _uploadService;

    public TaskDocumentService(
        ApplicationDbContext context,
        IDocumentAuthorizationService authorization,
        DocumentUploadService? uploadService = null)
    {
        _context = context;
        _authorization = authorization;
        _uploadService = uploadService;
    }

    public async Task<IReadOnlyList<TaskDocumentListItem>> GetTaskDocumentsAsync(
        ClaimsPrincipal principal,
        int taskId,
        CancellationToken cancellationToken = default)
    {
        var userId = await _authorization.GetUserIdAsync(principal, cancellationToken);
        if (!userId.HasValue)
        {
            return [];
        }

        var task = await _context.Tasks.AsNoTracking()
            .SingleOrDefaultAsync(item => item.TaskId == taskId, cancellationToken);
        if (task?.ProjectId is not int projectId ||
            !await HasTaskAccessAsync(task, userId.Value, cancellationToken))
        {
            return [];
        }

        return await _context.TaskDocuments.AsNoTracking()
            .Where(link => link.TaskId == taskId &&
                           link.Document.ProjectId == projectId &&
                           link.Document.State == DocumentState.Available)
            .Where(link =>
                link.Document.OwnerId == userId.Value ||
                _context.ProjectMembers.Any(member =>
                    member.ProjectId == projectId && member.UserId == userId.Value) ||
                _context.DocumentShares.Any(share =>
                    share.DocumentId == link.DocumentId &&
                    (share.UserId == userId.Value ||
                     (share.TeamId.HasValue && _context.TeamMembers.Any(member =>
                         member.TeamId == share.TeamId.Value && member.UserId == userId.Value)))))
            .OrderByDescending(link => link.Document.CreatedAt)
            .Select(link => new TaskDocumentListItem(
                link.Document.DocumentId,
                link.Document.Title,
                link.Document.OriginalFileName,
                link.Document.ContentType,
                link.Document.FileSize,
                link.Document.CreatedAt))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<TaskDocumentCandidate>> GetAttachableDocumentsAsync(
        ClaimsPrincipal principal,
        int taskId,
        CancellationToken cancellationToken = default)
    {
        var userId = await _authorization.GetUserIdAsync(principal, cancellationToken);
        if (!userId.HasValue)
        {
            return [];
        }

        var task = await _context.Tasks.AsNoTracking()
            .SingleOrDefaultAsync(item => item.TaskId == taskId, cancellationToken);
        if (task?.ProjectId is not int projectId ||
            !await HasTaskAccessAsync(task, userId.Value, cancellationToken))
        {
            return [];
        }

        return await _context.Documents.AsNoTracking()
            .Where(document =>
                document.State == DocumentState.Available &&
                !_context.TaskDocuments.Any(link =>
                    link.TaskId == taskId && link.DocumentId == document.DocumentId) &&
                ((document.ProjectId == projectId &&
                  (document.OwnerId == userId.Value ||
                   _context.ProjectMembers.Any(member =>
                       member.ProjectId == projectId && member.UserId == userId.Value) ||
                   _context.DocumentShares.Any(share =>
                       share.DocumentId == document.DocumentId &&
                       (share.UserId == userId.Value ||
                        (share.TeamId.HasValue && _context.TeamMembers.Any(member =>
                            member.TeamId == share.TeamId.Value && member.UserId == userId.Value)))))) ||
                 (document.ProjectId == null && document.OwnerId == userId.Value)))
            .OrderBy(document => document.Title)
            .Select(document => new TaskDocumentCandidate(
                document.DocumentId,
                document.Title,
                document.Category,
                document.ProjectId == null))
            .ToListAsync(cancellationToken);
    }

    public async Task<DocumentOperationResult> AssociateAsync(
        ClaimsPrincipal principal,
        int taskId,
        int documentId,
        bool ownerConfirmed = false,
        CancellationToken cancellationToken = default)
    {
        var userId = await _authorization.GetUserIdAsync(principal, cancellationToken);
        if (!userId.HasValue)
        {
            return Failure("task_not_found_or_forbidden");
        }

        var task = await _context.Tasks.AsNoTracking()
            .SingleOrDefaultAsync(item => item.TaskId == taskId, cancellationToken);
        if (task is null || !await HasTaskAccessAsync(task, userId.Value, cancellationToken))
        {
            return Failure("task_not_found_or_forbidden");
        }

        if (!task.ProjectId.HasValue)
        {
            return Failure("task_without_project");
        }

        var document = await _context.Documents
            .SingleOrDefaultAsync(item => item.DocumentId == documentId, cancellationToken);
        if (document is null || document.State != DocumentState.Available)
        {
            return Failure("document_not_available");
        }

        if (document.ProjectId.HasValue && document.ProjectId.Value != task.ProjectId.Value)
        {
            return Failure("cross_project_document");
        }

        if (!document.ProjectId.HasValue)
        {
            if (document.OwnerId != userId.Value)
            {
                return Failure("personal_document_owner_required");
            }

            if (!ownerConfirmed)
            {
                return Failure("owner_confirmation_required");
            }
        }
        else if (!await _authorization.CanReadAsync(principal, documentId, cancellationToken))
        {
            return Failure("document_not_found_or_forbidden");
        }

        if (await _context.TaskDocuments.AnyAsync(
                link => link.TaskId == taskId && link.DocumentId == documentId,
                cancellationToken))
        {
            return Failure("already_linked");
        }

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        var currentTask = await _context.Tasks.AsNoTracking()
            .SingleOrDefaultAsync(item => item.TaskId == taskId, cancellationToken);
        if (currentTask is null ||
            currentTask.ProjectId != task.ProjectId ||
            !await HasTaskAccessAsync(currentTask, userId.Value, cancellationToken))
        {
            return Failure("task_not_found_or_forbidden");
        }

        var currentDocument = await _context.Documents
            .SingleOrDefaultAsync(item => item.DocumentId == documentId, cancellationToken);
        if (currentDocument is null || currentDocument.State != DocumentState.Available)
        {
            return Failure("document_not_available");
        }

        if (currentDocument.ProjectId.HasValue &&
            currentDocument.ProjectId.Value != currentTask.ProjectId.Value)
        {
            return Failure("cross_project_document");
        }

        if (!currentDocument.ProjectId.HasValue)
        {
            if (currentDocument.OwnerId != userId.Value)
            {
                return Failure("personal_document_owner_required");
            }

            if (!ownerConfirmed)
            {
                return Failure("owner_confirmation_required");
            }

            currentDocument.ProjectId = currentTask.ProjectId;
            currentDocument.UpdatedAt = DateTime.UtcNow;
            currentDocument.ConcurrencyVersion++;
        }
        else if (!await _authorization.CanReadAsync(principal, documentId, cancellationToken))
        {
            return Failure("document_not_found_or_forbidden");
        }

        if (await _context.TaskDocuments.AnyAsync(
                link => link.TaskId == taskId && link.DocumentId == documentId,
                cancellationToken))
        {
            return Failure("already_linked");
        }

        _context.TaskDocuments.Add(new TaskDocument
        {
            TaskId = taskId,
            DocumentId = documentId,
            CreatedAt = DateTime.UtcNow
        });
        _context.DocumentActivities.Add(new DocumentActivity
        {
            DocumentId = documentId,
            DocumentIdentifier = $"document:{documentId}",
            Actor = userId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Action = "task_link",
            Time = DateTime.UtcNow,
            Outcome = "associated"
        });

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new DocumentOperationResult(true, DocumentId: documentId);
        }
        catch (DbUpdateException)
        {
            _context.ChangeTracker.Clear();
            return Failure("already_linked");
        }
    }

    public async Task<TaskDocumentUploadResult> UploadForTaskAsync(
        ClaimsPrincipal principal,
        int taskId,
        IReadOnlyCollection<DocumentUploadFile> files,
        DocumentUploadMetadata metadata,
        CancellationToken cancellationToken = default)
    {
        if (_uploadService is null)
        {
            return new TaskDocumentUploadResult(false, [], "upload_service_unavailable");
        }

        var userId = await _authorization.GetUserIdAsync(principal, cancellationToken);
        var task = userId.HasValue
            ? await _context.Tasks.AsNoTracking().SingleOrDefaultAsync(
                item => item.TaskId == taskId, cancellationToken)
            : null;
        if (task is null || !await HasTaskAccessAsync(task, userId!.Value, cancellationToken))
        {
            return new TaskDocumentUploadResult(false, [], "task_not_found_or_forbidden");
        }

        if (!task.ProjectId.HasValue)
        {
            return new TaskDocumentUploadResult(false, [], "task_without_project");
        }

        if (!await HasProjectWriteAccessAsync(task.ProjectId.Value, userId.Value, cancellationToken))
        {
            return new TaskDocumentUploadResult(false, [], "project_membership_required");
        }

        var uploaded = await _uploadService.UploadAsync(
            principal,
            files,
            metadata with { ProjectId = task.ProjectId },
            cancellationToken);
        var acceptedIds = uploaded
            .Where(result => result.Accepted && result.DocumentId.HasValue)
            .Select(result => result.DocumentId!.Value)
            .ToArray();
        if (acceptedIds.Length == 0)
        {
            return new TaskDocumentUploadResult(false, uploaded, "no_files_accepted");
        }

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        var currentTask = await _context.Tasks.AsNoTracking()
            .SingleOrDefaultAsync(item => item.TaskId == taskId, cancellationToken);
        if (currentTask is null ||
            currentTask.ProjectId != task.ProjectId ||
            !await HasTaskAccessAsync(currentTask, userId.Value, cancellationToken) ||
            !await HasProjectWriteAccessAsync(currentTask.ProjectId!.Value, userId.Value, cancellationToken))
        {
            return new TaskDocumentUploadResult(false, uploaded, "task_not_found_or_forbidden");
        }

        foreach (var id in acceptedIds)
        {
            var document = await _context.Documents.SingleOrDefaultAsync(
                item => item.DocumentId == id &&
                        item.OwnerId == userId.Value &&
                        item.ProjectId == currentTask.ProjectId,
                cancellationToken);
            if (document is not null &&
                !await _context.TaskDocuments.AnyAsync(
                    link => link.TaskId == taskId && link.DocumentId == id,
                    cancellationToken))
            {
                _context.TaskDocuments.Add(new TaskDocument { TaskId = taskId, DocumentId = id });
            }
        }

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new TaskDocumentUploadResult(true, uploaded);
        }
        catch (DbUpdateException)
        {
            _context.ChangeTracker.Clear();
            return new TaskDocumentUploadResult(false, uploaded, "association_failed");
        }
    }

    private async Task<bool> HasTaskAccessAsync(
        TaskItem task,
        int userId,
        CancellationToken cancellationToken)
    {
        if (task.AssignedUserId == userId || task.CreatedByUserId == userId)
        {
            return true;
        }

        if (!task.ProjectId.HasValue)
        {
            return false;
        }

        return await _context.Projects.AnyAsync(project =>
            project.ProjectId == task.ProjectId.Value &&
            (project.ProjectManagerId == userId ||
             _context.ProjectMembers.Any(member =>
                 member.ProjectId == project.ProjectId && member.UserId == userId)),
            cancellationToken);
    }

    private Task<bool> HasProjectWriteAccessAsync(
        int projectId,
        int userId,
        CancellationToken cancellationToken) =>
        _context.Projects.AnyAsync(project =>
            project.ProjectId == projectId &&
            (project.ProjectManagerId == userId ||
             _context.ProjectMembers.Any(member =>
                 member.ProjectId == project.ProjectId && member.UserId == userId)),
            cancellationToken);

    private static DocumentOperationResult Failure(string errorCode) => new(false, errorCode);
}
