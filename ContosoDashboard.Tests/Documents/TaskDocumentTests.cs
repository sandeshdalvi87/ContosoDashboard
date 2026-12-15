using System.Security.Claims;
using System.Text;
using ContosoDashboard.Data;
using ContosoDashboard.Models;
using ContosoDashboard.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ContosoDashboard.Tests.Documents;

public sealed class TaskDocumentTests
{
    [Fact]
    public async Task Authorized_user_can_attach_document_from_the_task_project()
    {
        await using var fixture = await TaskFixture.CreateAsync();

        var result = await fixture.Service.AssociateAsync(
            Principal(2), fixture.Task.TaskId, fixture.ProjectDocument.DocumentId);

        Assert.True(result.Succeeded);
        Assert.Single(await fixture.Context.TaskDocuments.ToListAsync());
        var listed = await fixture.Service.GetTaskDocumentsAsync(Principal(2), fixture.Task.TaskId);
        Assert.Equal(fixture.ProjectDocument.DocumentId, Assert.Single(listed).DocumentId);
    }

    [Fact]
    public async Task Missing_project_and_cross_project_documents_are_rejected()
    {
        await using var fixture = await TaskFixture.CreateAsync(includeSecondProject: true);

        var wrongProject = await fixture.Service.AssociateAsync(
            Principal(2), fixture.Task.TaskId, fixture.OtherProjectDocument!.DocumentId);
        var personalTask = await fixture.Service.AssociateAsync(
            Principal(2), fixture.TaskWithoutProject.TaskId, fixture.PersonalDocument.DocumentId);

        Assert.False(wrongProject.Succeeded);
        Assert.Equal("cross_project_document", wrongProject.ErrorCode);
        Assert.False(personalTask.Succeeded);
        Assert.Equal("task_without_project", personalTask.ErrorCode);
        Assert.Empty(await fixture.Context.TaskDocuments.ToListAsync());
    }

    [Fact]
    public async Task Personal_document_requires_owner_confirmation_and_cancellation_changes_nothing()
    {
        await using var fixture = await TaskFixture.CreateAsync();

        var cancelled = await fixture.Service.AssociateAsync(
            Principal(2), fixture.Task.TaskId, fixture.PersonalDocument.DocumentId, ownerConfirmed: false);
        Assert.False(cancelled.Succeeded);
        Assert.Equal("owner_confirmation_required", cancelled.ErrorCode);
        Assert.Null(fixture.PersonalDocument.ProjectId);
        Assert.Empty(await fixture.Context.TaskDocuments.ToListAsync());

        var confirmed = await fixture.Service.AssociateAsync(
            Principal(2), fixture.Task.TaskId, fixture.PersonalDocument.DocumentId, ownerConfirmed: true);

        Assert.True(confirmed.Succeeded);
        Assert.Equal(fixture.Project.ProjectId, fixture.PersonalDocument.ProjectId);
        Assert.Single(await fixture.Context.TaskDocuments.ToListAsync());
    }

    [Fact]
    public async Task Non_owner_cannot_associate_personal_document_and_duplicate_links_are_rejected()
    {
        await using var fixture = await TaskFixture.CreateAsync();

        var denied = await fixture.Service.AssociateAsync(
            Principal(2), fixture.Task.TaskId, fixture.OwnerPersonalDocument.DocumentId, ownerConfirmed: true);
        var first = await fixture.Service.AssociateAsync(
            Principal(2), fixture.Task.TaskId, fixture.ProjectDocument.DocumentId);
        var duplicate = await fixture.Service.AssociateAsync(
            Principal(2), fixture.Task.TaskId, fixture.ProjectDocument.DocumentId);

        Assert.False(denied.Succeeded);
        Assert.Equal("personal_document_owner_required", denied.ErrorCode);
        Assert.True(first.Succeeded);
        Assert.False(duplicate.Succeeded);
        Assert.Equal("already_linked", duplicate.ErrorCode);
    }

    [Fact]
    public async Task Revoked_project_membership_blocks_task_document_association()
    {
        await using var fixture = await TaskFixture.CreateAsync(memberUserId: 4);
        fixture.Context.ProjectMembers.RemoveRange(fixture.Context.ProjectMembers);
        await fixture.Context.SaveChangesAsync();

        var result = await fixture.Service.AssociateAsync(
            Principal(4), fixture.Task.TaskId, fixture.ProjectDocument.DocumentId);

        Assert.False(result.Succeeded);
        Assert.Equal("task_not_found_or_forbidden", result.ErrorCode);
        Assert.Empty(await fixture.Context.TaskDocuments.ToListAsync());
    }

    [Fact]
    public async Task Task_context_upload_creates_project_scoped_document_and_link()
    {
        await using var fixture = await TaskFixture.CreateAsync();

        var result = await fixture.Service.UploadForTaskAsync(
            Principal(2),
            fixture.Task.TaskId,
            [new DocumentUploadFile(
                "task-brief.pdf", "application/pdf",
                new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.7\nsample")))],
            new DocumentUploadMetadata("Task brief", "Context upload", "Project Documents"));

        Assert.True(result.Succeeded);
        var uploaded = Assert.Single(result.Files);
        Assert.True(uploaded.Accepted);
        var document = await fixture.Context.Documents.SingleAsync(item => item.DocumentId == uploaded.DocumentId);
        Assert.Equal(fixture.Project.ProjectId, document.ProjectId);
        Assert.Equal(DocumentState.PendingScan, document.State);
        Assert.Equal(document.DocumentId, Assert.Single(await fixture.Context.TaskDocuments.ToListAsync()).DocumentId);
    }

    private static ClaimsPrincipal Principal(int userId) =>
        new(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, userId.ToString())],
            "test"));

    private sealed class TaskFixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        public ApplicationDbContext Context { get; }
        public TaskDocumentService Service { get; }
        public Project Project { get; }
        public TaskItem Task { get; }
        public TaskItem TaskWithoutProject { get; }
        public Document ProjectDocument { get; }
        public Document PersonalDocument { get; }
        public Document OwnerPersonalDocument { get; }
        public Document? OtherProjectDocument { get; }

        private TaskFixture(
            SqliteConnection connection,
            ApplicationDbContext context,
            Project project,
            TaskItem task,
            TaskItem taskWithoutProject,
            Document projectDocument,
            Document personalDocument,
            Document ownerPersonalDocument,
            Document? otherProjectDocument,
            MemoryStorage storage)
        {
            _connection = connection;
            Context = context;
            Project = project;
            Task = task;
            TaskWithoutProject = taskWithoutProject;
            ProjectDocument = projectDocument;
            PersonalDocument = personalDocument;
            OwnerPersonalDocument = ownerPersonalDocument;
            OtherProjectDocument = otherProjectDocument;
            var authorization = new DocumentAuthorizationService(context);
            var uploadService = new DocumentUploadService(
                context,
                authorization,
                storage,
                new ReadyScanner(),
                new DocumentValidationService(),
                new NotificationService(context),
                new ConfigurationBuilder().AddInMemoryCollection().Build());
            Service = new TaskDocumentService(context, authorization, uploadService);
        }

        public static async Task<TaskFixture> CreateAsync(
            bool includeSecondProject = false,
            int memberUserId = 2)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
            var context = new ApplicationDbContext(options);
            await context.Database.EnsureCreatedAsync();
            var project = new Project { Name = "Task project", ProjectManagerId = 2 };
            Project? secondProject = includeSecondProject
                ? new Project { Name = "Other project", ProjectManagerId = 3 }
                : null;
            context.Projects.Add(project);
            if (secondProject is not null)
            {
                context.Projects.Add(secondProject);
            }

            var task = NewTask(project, assignedUserId: 2);
            var taskWithoutProject = NewTask(null, assignedUserId: 2);
            context.Tasks.AddRange(task, taskWithoutProject);
            context.ProjectMembers.Add(new ProjectMember { Project = project, UserId = memberUserId });

            var projectDocument = NewDocument(1, project);
            var personalDocument = NewDocument(2, null);
            var ownerPersonal = NewDocument(1, null);
            var otherProjectDocument = secondProject is null ? null : NewDocument(3, secondProject);
            context.Documents.AddRange(
                projectDocument, personalDocument, ownerPersonal);
            if (otherProjectDocument is not null)
            {
                context.Documents.Add(otherProjectDocument);
            }

            await context.SaveChangesAsync();
            var storage = new MemoryStorage();
            return new TaskFixture(
                connection, context, project, task, taskWithoutProject,
                projectDocument, personalDocument, ownerPersonal, otherProjectDocument, storage);
        }

        private static TaskItem NewTask(Project? project, int assignedUserId) => new()
        {
            Title = "Task with documents",
            AssignedUserId = assignedUserId,
            CreatedByUserId = 1,
            Project = project
        };

        private static Document NewDocument(int ownerId, Project? project) => new()
        {
            OwnerId = ownerId,
            Project = project,
            Title = "Task document",
            Category = "Other",
            OriginalFileName = "task.pdf",
            ContentType = "application/pdf",
            FileSize = 10,
            StorageKey = Guid.NewGuid().ToString("N"),
            CurrentVersionId = Guid.NewGuid(),
            State = DocumentState.Available
        };

        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    private sealed class ReadyScanner : IMalwareScanner
    {
        public Task<ScannerReadiness> CheckReadinessAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ScannerReadiness.Ready());
        public Task<MalwareScanResult> ScanAsync(Stream content, CancellationToken cancellationToken = default) =>
            Task.FromResult(MalwareScanResult.Error("not_used_during_admission"));
    }

    private sealed class MemoryStorage : IDocumentStorage
    {
        private readonly Dictionary<string, byte[]> _quarantine = [];

        public async Task<DocumentStorageWriteResult> StoreQuarantineAsync(
            Stream content, long maximumBytes, CancellationToken cancellationToken = default)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            if (buffer.Length > maximumBytes)
            {
                return DocumentStorageWriteResult.Failure("file_too_large", buffer.Length);
            }

            var key = Guid.NewGuid().ToString("N");
            _quarantine[key] = buffer.ToArray();
            return DocumentStorageWriteResult.Success(key, buffer.Length);
        }

        public Task<Stream?> OpenQuarantineReadAsync(string storageKey, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream?>(_quarantine.TryGetValue(storageKey, out var bytes) ? new MemoryStream(bytes) : null);
        public Task<DocumentStorageOperationResult> PublishAsync(string storageKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(DocumentStorageOperationResult.Success());
        public Task<Stream?> OpenPublishedReadAsync(string storageKey, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream?>(null);
        public Task<DocumentStorageOperationResult> DeleteAsync(string storageKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(DocumentStorageOperationResult.Success());
        public Task<DocumentStorageOperationResult> MarkCleanupPendingAsync(string storageKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(DocumentStorageOperationResult.Success());
        public Task<IReadOnlyList<string>> GetPendingCleanupKeysAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }
}
