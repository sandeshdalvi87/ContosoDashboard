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

public sealed class DocumentManagementTests
{
    [Fact]
    public async Task Owner_can_update_metadata_and_tags_but_non_owner_cannot()
    {
        await using var fixture = await ManagementFixture.CreateAsync();
        var service = fixture.CreateManagementService();

        var denied = await service.UpdateMetadataAsync(
            Principal(2), fixture.Document.DocumentId,
            "Changed", "Description", "Reports", ["Internal"]);
        var updated = await service.UpdateMetadataAsync(
            Principal(1), fixture.Document.DocumentId,
            "Revised plan", "Current summary", "Reports", ["Internal", "Project", "internal"]);

        Assert.False(denied.Succeeded);
        Assert.True(updated.Succeeded);
        Assert.Equal("Revised plan", fixture.Document.Title);
        Assert.Equal("Current summary", fixture.Document.Description);
        Assert.Equal(["internal", "project"], fixture.Document.Tags.Select(tag => tag.Tag).OrderBy(tag => tag));
    }

    [Fact]
    public async Task Unsafe_replacement_preserves_the_previous_available_version()
    {
        await using var fixture = await ManagementFixture.CreateAsync();
        var management = fixture.CreateManagementService();
        var replacementBytes = Encoding.ASCII.GetBytes("%PDF-1.7\nreplacement");

        var result = await management.ReplaceFileAsync(
            Principal(1), fixture.Document.DocumentId,
            new DocumentUploadFile("replacement.pdf", "application/pdf", new MemoryStream(replacementBytes)));
        var job = await fixture.Context.ScanJobs.SingleAsync();
        var processor = fixture.CreateProcessor(MalwareScanResult.Unsafe());
        var scanResult = await processor.ProcessAsync(job.ExternalJobToken);

        Assert.True(result.Succeeded);
        Assert.Equal(DocumentState.Available, fixture.Document.State);
        Assert.Equal(fixture.OriginalVersionId, fixture.Document.CurrentVersionId);
        Assert.Equal(fixture.OriginalStorageKey, fixture.Document.StorageKey);
        Assert.Equal("original.pdf", fixture.Document.OriginalFileName);
        Assert.Contains(fixture.OriginalStorageKey, fixture.Storage.Published.Keys);
        Assert.Equal(ScanProcessOutcome.Rejected, scanResult.Outcome);
    }

    [Fact]
    public async Task Stale_replacement_scan_cannot_overwrite_a_newer_candidate()
    {
        await using var fixture = await ManagementFixture.CreateAsync();
        var result = await fixture.CreateManagementService().ReplaceFileAsync(
            Principal(1), fixture.Document.DocumentId,
            new DocumentUploadFile("replacement.pdf", "application/pdf",
                new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.7\nreplacement"))));
        Assert.True(result.Succeeded);
        var oldJob = await fixture.Context.ScanJobs.SingleAsync();
        fixture.Document.PendingVersionId = Guid.NewGuid();
        fixture.Document.PendingStorageKey = Guid.NewGuid().ToString("N");
        await fixture.Context.SaveChangesAsync();

        var scan = await fixture.CreateProcessor(MalwareScanResult.Clean())
            .ProcessAsync(oldJob.ExternalJobToken);

        Assert.Equal(ScanProcessOutcome.Skipped, scan.Outcome);
        Assert.Equal(fixture.OriginalVersionId, fixture.Document.CurrentVersionId);
        Assert.Equal(fixture.OriginalStorageKey, fixture.Document.StorageKey);
        Assert.Equal(DocumentState.Available, fixture.Document.State);
    }

    [Fact]
    public async Task Project_manager_must_confirm_delete_and_deletion_immediately_denies_reads()
    {
        await using var fixture = await ManagementFixture.CreateAsync(projectOwnedByManager: true, failDelete: true);
        var service = fixture.CreateDeletionService();
        var manager = Principal(2);
        Assert.False(await new DocumentAuthorizationService(fixture.Context)
            .CanReadAsync(manager, fixture.Document.DocumentId));

        var confirmation = await service.DeleteAsync(manager, fixture.Document.DocumentId, confirmed: false);
        Assert.Equal("confirmation_required", confirmation.ErrorCode);
        Assert.Equal(DocumentState.Available, fixture.Document.State);

        var deleted = await service.DeleteAsync(manager, fixture.Document.DocumentId, confirmed: true);

        Assert.True(deleted.Succeeded);
        Assert.Equal(DocumentState.Deleting, fixture.Document.State);
        Assert.False(await new DocumentAuthorizationService(fixture.Context)
            .CanReadAsync(manager, fixture.Document.DocumentId));
        Assert.Contains(fixture.OriginalStorageKey, fixture.Storage.PendingCleanup);
        Assert.Equal("delete", (await fixture.Context.DocumentActivities.SingleAsync()).Action);
    }

    private static ClaimsPrincipal Principal(int userId) =>
        new(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, userId.ToString())],
            "test"));

    private sealed class ManagementFixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        public ApplicationDbContext Context { get; }
        public TestStorage Storage { get; } = new();
        public Document Document { get; }
        public string OriginalStorageKey { get; }
        public Guid OriginalVersionId { get; }

        private ManagementFixture(
            SqliteConnection connection,
            ApplicationDbContext context,
            Document document,
            string originalStorageKey,
            Guid originalVersionId)
        {
            _connection = connection;
            Context = context;
            Document = document;
            OriginalStorageKey = originalStorageKey;
            OriginalVersionId = originalVersionId;
        }

        public static async Task<ManagementFixture> CreateAsync(
            bool projectOwnedByManager = false,
            bool failDelete = false)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
            var context = new ApplicationDbContext(options);
            await context.Database.EnsureCreatedAsync();
            Project? project = null;
            if (projectOwnedByManager)
            {
                project = new Project { Name = "Managed project", ProjectManagerId = 2 };
                context.Projects.Add(project);
            }

            var storageKey = Guid.NewGuid().ToString("N");
            var versionId = Guid.NewGuid();
            var document = new Document
            {
                OwnerId = 1,
                Project = project,
                Title = "Original plan",
                Description = "Original",
                Category = "Project Documents",
                OriginalFileName = "original.pdf",
                ContentType = "application/pdf",
                FileSize = 15,
                StorageKey = storageKey,
                CurrentVersionId = versionId,
                State = DocumentState.Available
            };
            context.Documents.Add(document);
            await context.SaveChangesAsync();
            var fixture = new ManagementFixture(connection, context, document, storageKey, versionId);
            fixture.Storage.FailDelete = failDelete;
            fixture.Storage.Published[storageKey] = "%PDF-1.7\noriginal"u8.ToArray();
            return fixture;
        }

        public DocumentManagementService CreateManagementService() =>
            new(
                Context,
                new DocumentAuthorizationService(Context),
                Storage,
                new FixedScanner(ScannerReadiness.Ready()),
                new DocumentValidationService());

        public DocumentDeletionService CreateDeletionService() =>
            new(Context, new DocumentAuthorizationService(Context), Storage);

        public ScanJobProcessor CreateProcessor(MalwareScanResult result) =>
            new(
                Context,
                Storage,
                new FixedScanner(ScannerReadiness.Ready(), result),
                new ConfigurationBuilder().AddInMemoryCollection(
                    new Dictionary<string, string?> { ["DocumentScanQueue:MaximumAttempts"] = "3" }).Build());

        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    private sealed class FixedScanner(ScannerReadiness readiness, MalwareScanResult? result = null) : IMalwareScanner
    {
        public Task<ScannerReadiness> CheckReadinessAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(readiness);

        public Task<MalwareScanResult> ScanAsync(Stream content, CancellationToken cancellationToken = default) =>
            Task.FromResult(result ?? MalwareScanResult.Clean());
    }

    private sealed class TestStorage : IDocumentStorage
    {
        public Dictionary<string, byte[]> Quarantine { get; } = [];
        public Dictionary<string, byte[]> Published { get; } = [];
        public List<string> PendingCleanup { get; } = [];
        public bool FailDelete { get; set; }

        public async Task<DocumentStorageWriteResult> StoreQuarantineAsync(
            Stream content,
            long maximumBytes,
            CancellationToken cancellationToken = default)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            var key = Guid.NewGuid().ToString("N");
            Quarantine[key] = buffer.ToArray();
            return DocumentStorageWriteResult.Success(key, buffer.Length);
        }

        public Task<Stream?> OpenQuarantineReadAsync(string storageKey, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream?>(Quarantine.TryGetValue(storageKey, out var bytes) ? new MemoryStream(bytes) : null);

        public Task<DocumentStorageOperationResult> PublishAsync(string storageKey, CancellationToken cancellationToken = default)
        {
            if (Quarantine.Remove(storageKey, out var bytes))
            {
                Published[storageKey] = bytes;
            }

            return Task.FromResult(Published.ContainsKey(storageKey)
                ? DocumentStorageOperationResult.Success()
                : DocumentStorageOperationResult.Failure("missing"));
        }

        public Task<Stream?> OpenPublishedReadAsync(string storageKey, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream?>(Published.TryGetValue(storageKey, out var bytes) ? new MemoryStream(bytes) : null);

        public Task<DocumentStorageOperationResult> DeleteAsync(string storageKey, CancellationToken cancellationToken = default)
        {
            if (FailDelete)
            {
                return Task.FromResult(DocumentStorageOperationResult.Failure("cleanup_failed"));
            }

            Quarantine.Remove(storageKey);
            Published.Remove(storageKey);
            PendingCleanup.Remove(storageKey);
            return Task.FromResult(DocumentStorageOperationResult.Success());
        }

        public Task<DocumentStorageOperationResult> MarkCleanupPendingAsync(string storageKey, CancellationToken cancellationToken = default)
        {
            PendingCleanup.Add(storageKey);
            return Task.FromResult(DocumentStorageOperationResult.Success());
        }

        public Task<IReadOnlyList<string>> GetPendingCleanupKeysAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(PendingCleanup);
    }
}
