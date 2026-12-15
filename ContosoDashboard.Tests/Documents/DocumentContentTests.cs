using System.Security.Claims;
using System.Text;
using ContosoDashboard.Data;
using ContosoDashboard.Models;
using ContosoDashboard.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ContosoDashboard.Tests.Documents;

public sealed class DocumentContentTests
{
    [Fact]
    public async Task Preview_and_download_set_safe_headers_and_stream_only_published_bytes()
    {
        await using var fixture = await ContentFixture.CreateAsync();
        using var services = CreateHttpServices();
        var http = new DefaultHttpContext { RequestServices = services };
        http.Response.Body = new MemoryStream();

        var result = await DocumentContentEndpoints.WriteDocumentResponseAsync(
            fixture.Document.DocumentId,
            Principal(1),
            http,
            fixture.Service,
            preview: true);
        await result.ExecuteAsync(http);

        Assert.Equal(StatusCodes.Status200OK, http.Response.StatusCode);
        Assert.Equal("application/pdf", http.Response.ContentType);
        Assert.Equal("nosniff", http.Response.Headers["X-Content-Type-Options"]);
        Assert.Equal("private, no-store", http.Response.Headers["Cache-Control"]);
        Assert.StartsWith("inline;", http.Response.Headers["Content-Disposition"].ToString());
        Assert.Contains("budget.pdf", http.Response.Headers["Content-Disposition"].ToString());
        Assert.Equal("%PDF-1.7\nsample", Encoding.ASCII.GetString(((MemoryStream)http.Response.Body).ToArray()));
    }

    [Fact]
    public async Task Unauthorized_and_missing_content_return_the_same_not_found_response_and_audit_denial()
    {
        await using var fixture = await ContentFixture.CreateAsync();
        using var services = CreateHttpServices();
        var unauthorized = new DefaultHttpContext { RequestServices = services };
        unauthorized.Response.Body = new MemoryStream();
        var missing = new DefaultHttpContext { RequestServices = services };
        missing.Response.Body = new MemoryStream();

        var deniedResult = await DocumentContentEndpoints.WriteDocumentResponseAsync(
            fixture.Document.DocumentId, Principal(999), unauthorized, fixture.Service, preview: false);
        await deniedResult.ExecuteAsync(unauthorized);
        var missingResult = await DocumentContentEndpoints.WriteDocumentResponseAsync(
            999_999, Principal(1), missing, fixture.Service, preview: false);
        await missingResult.ExecuteAsync(missing);

        Assert.Equal(StatusCodes.Status404NotFound, unauthorized.Response.StatusCode);
        Assert.Equal(StatusCodes.Status404NotFound, missing.Response.StatusCode);
        Assert.Equal(0, unauthorized.Response.Headers["Content-Disposition"].Count);
        Assert.Equal(0, missing.Response.Headers["Content-Disposition"].Count);
        Assert.Equal(2, await fixture.Context.DocumentActivities.CountAsync());
    }

    [Fact]
    public async Task Revoking_project_membership_denies_the_next_content_request()
    {
        await using var fixture = await ContentFixture.CreateAsync(projectMemberId: 2);

        var firstRequest = await fixture.Service.OpenAsync(Principal(2), fixture.Document.DocumentId, preview: false);
        Assert.True(firstRequest.Found);
        await firstRequest.Content!.DisposeAsync();

        fixture.Context.ProjectMembers.RemoveRange(fixture.Context.ProjectMembers);
        await fixture.Context.SaveChangesAsync();

        var afterRevocation = await fixture.Service.OpenAsync(
            Principal(2), fixture.Document.DocumentId, preview: false);

        Assert.False(afterRevocation.Found);
        Assert.Equal(2, await fixture.Context.DocumentActivities.CountAsync());
    }

    [Fact]
    public async Task Pending_content_is_denied_and_private_files_are_not_written_to_web_root()
    {
        await using var fixture = await ContentFixture.CreateAsync(state: DocumentState.PendingScan);

        var result = await fixture.Service.OpenAsync(Principal(1), fixture.Document.DocumentId, preview: false);

        Assert.False(result.Found);
        var webRoot = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "ContosoDashboard", "wwwroot"));
        Assert.False(Directory.Exists(webRoot) &&
                     Directory.GetFiles(webRoot, "*", SearchOption.AllDirectories)
                         .Any(path => Path.GetFileName(path) == fixture.StorageKey));
    }

    private static ClaimsPrincipal Principal(int userId) =>
        new(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, userId.ToString())],
            "test"));

    private static ServiceProvider CreateHttpServices() =>
        new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();

    private sealed class ContentFixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        public ApplicationDbContext Context { get; }
        public Document Document { get; }
        public MemoryContentStorage Storage { get; } = new();
        public DocumentContentService Service { get; }
        public string StorageKey { get; }

        private ContentFixture(
            SqliteConnection connection,
            ApplicationDbContext context,
            Document document,
            string storageKey)
        {
            _connection = connection;
            Context = context;
            Document = document;
            StorageKey = storageKey;
            Service = new DocumentContentService(context, Storage, new DocumentActivityService(context));
        }

        public static async Task<ContentFixture> CreateAsync(
            int? projectMemberId = null,
            DocumentState state = DocumentState.Available)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
            var context = new ApplicationDbContext(options);
            await context.Database.EnsureCreatedAsync();

            var project = projectMemberId.HasValue
                ? new Project { Name = $"Project {Guid.NewGuid():N}", ProjectManagerId = 1 }
                : null;
            if (project is not null)
            {
                context.Projects.Add(project);
                context.ProjectMembers.Add(new ProjectMember { Project = project, UserId = projectMemberId!.Value });
            }

            var storageKey = Guid.NewGuid().ToString("N");
            var document = new Document
            {
                OwnerId = 1,
                Project = project,
                Title = "Published file",
                Category = "Other",
                OriginalFileName = @"..\private\budget.pdf",
                ContentType = "application/pdf",
                FileSize = 15,
                StorageKey = storageKey,
                CurrentVersionId = state == DocumentState.Available ? Guid.NewGuid() : Guid.Empty,
                State = state
            };
            context.Documents.Add(document);
            await context.SaveChangesAsync();
            var fixture = new ContentFixture(connection, context, document, storageKey);
            fixture.Storage.Published[storageKey] = "%PDF-1.7\nsample"u8.ToArray();
            return fixture;
        }

        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    private sealed class MemoryContentStorage : IDocumentStorage
    {
        public Dictionary<string, byte[]> Published { get; } = [];

        public Task<DocumentStorageWriteResult> StoreQuarantineAsync(
            Stream content, long maximumBytes, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
        public Task<Stream?> OpenQuarantineReadAsync(string storageKey, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream?>(null);
        public Task<DocumentStorageOperationResult> PublishAsync(string storageKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(DocumentStorageOperationResult.Success());
        public Task<Stream?> OpenPublishedReadAsync(string storageKey, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream?>(Published.TryGetValue(storageKey, out var bytes) ? new MemoryStream(bytes) : null);
        public Task<DocumentStorageOperationResult> DeleteAsync(string storageKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(DocumentStorageOperationResult.Success());
        public Task<DocumentStorageOperationResult> MarkCleanupPendingAsync(string storageKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(DocumentStorageOperationResult.Success());
        public Task<IReadOnlyList<string>> GetPendingCleanupKeysAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }
}
