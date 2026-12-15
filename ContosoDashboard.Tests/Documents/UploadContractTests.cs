using System.IO.Compression;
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

public sealed class UploadContractTests
{
    [Fact]
    public async Task Supported_pdf_and_openxml_files_require_matching_declared_type_and_content()
    {
        var validator = new DocumentValidationService();
        using var pdf = new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.7\nsample"));
        using var docx = CreateOfficeFile("word/document.xml");

        var pdfResult = await validator.ValidateAsync(
            pdf, "brief.pdf", "application/pdf", ValidMetadata());
        var docxResult = await validator.ValidateAsync(
            docx, "brief.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ValidMetadata());

        Assert.True(pdfResult.IsValid, pdfResult.ErrorCode);
        Assert.True(docxResult.IsValid, docxResult.ErrorCode);
    }

    [Fact]
    public async Task Mismatched_extension_mime_and_magic_bytes_are_rejected()
    {
        var validator = new DocumentValidationService();
        using var content = new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.7\nnot an image"));

        var result = await validator.ValidateAsync(
            content, "photo.png", "image/png", ValidMetadata());

        Assert.False(result.IsValid);
        Assert.Equal("file_content_mismatch", result.ErrorCode);
    }

    [Fact]
    public async Task Files_over_25_mib_and_invalid_metadata_are_rejected()
    {
        var validator = new DocumentValidationService();
        using var oversized = new MemoryStream(new byte[26_214_401]);

        var sizeResult = await validator.ValidateAsync(
            oversized, "brief.pdf", "application/pdf", ValidMetadata());
        using var pdf = new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.7\nsample"));
        var metadataResult = await validator.ValidateAsync(
            pdf, "brief.pdf", "application/pdf",
            new DocumentUploadMetadata(" ", null, "Unknown"));

        Assert.Equal("file_too_large", sizeResult.ErrorCode);
        Assert.Equal("invalid_metadata", metadataResult.ErrorCode);
    }

    [Fact]
    public async Task Display_filename_is_reduced_to_a_safe_basename()
    {
        var validator = new DocumentValidationService();
        using var pdf = new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.7\nsample"));

        var result = await validator.ValidateAsync(
            pdf, @"..\..\private\budget.pdf", "application/pdf", ValidMetadata());

        Assert.True(result.IsValid, result.ErrorCode);
        Assert.Equal("budget.pdf", result.SafeFileName);
    }

    [Fact]
    public async Task Multiple_files_create_pending_jobs_without_exposing_pending_content()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var context = new ApplicationDbContext(options);
        await context.Database.EnsureCreatedAsync();
        var storage = new MemoryDocumentStorage();
        var service = CreateUploadService(context, storage, new TestScanner(ScannerReadiness.Ready()));
        var principal = Principal(1);
        var pdf = Encoding.ASCII.GetBytes("%PDF-1.7\nsample");

        var results = await service.UploadAsync(principal,
        [
            new DocumentUploadFile("one.pdf", "application/pdf", new MemoryStream(pdf)),
            new DocumentUploadFile("two.pdf", "application/pdf", new MemoryStream(pdf))
        ], ValidMetadata());

        Assert.All(results, result => Assert.True(result.Accepted));
        Assert.Equal(2, await context.Documents.CountAsync());
        Assert.Equal(2, await context.ScanJobs.CountAsync());
        Assert.Equal(2, await context.OutboxMessages.CountAsync());
        Assert.Equal(2, await context.DocumentActivities.CountAsync());
        var firstDocumentId = results[0].DocumentId
            ?? throw new InvalidOperationException("Accepted upload did not return a document ID.");
        Assert.All(await context.Documents.ToListAsync(), document =>
            Assert.Equal(DocumentState.PendingScan, document.State));
        Assert.False(await new DocumentAuthorizationService(context)
            .CanReadAsync(principal, firstDocumentId));
        Assert.True(await new DocumentAuthorizationService(context)
            .CanViewMetadataAsync(principal, firstDocumentId));
        Assert.Empty(storage.Published);
        var contentService = new DocumentContentService(
            context, storage, new DocumentActivityService(context));
        var pendingContent = await contentService.OpenAsync(principal, firstDocumentId, preview: false);
        var pendingStatus = await contentService.GetScanStatusAsync(principal, firstDocumentId);
        Assert.False(pendingContent.Found);
        Assert.Equal(nameof(DocumentState.PendingScan), pendingStatus?.State);
        Assert.Equal("Quarterly brief", pendingStatus?.Title);
        Assert.DoesNotContain("StorageKey", string.Join(",", typeof(DocumentScanStatus).GetProperties().Select(p => p.Name)));
        var failedDocument = await context.Documents.SingleAsync(document =>
            document.DocumentId == results[1].DocumentId);
        failedDocument.State = DocumentState.ScanFailed;
        await context.SaveChangesAsync();
        var failedContent = await contentService.OpenAsync(
            principal, failedDocument.DocumentId, preview: false);
        Assert.False(failedContent.Found);
    }

    [Fact]
    public async Task Available_content_is_reauthorized_and_returned_with_a_safe_filename()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var context = new ApplicationDbContext(options);
        await context.Database.EnsureCreatedAsync();
        var storage = new MemoryDocumentStorage();
        var key = Guid.NewGuid().ToString("N");
        var document = new Document
        {
            OwnerId = 1,
            Title = "Published brief",
            Category = "Project Documents",
            OriginalFileName = @"..\private\budget.pdf",
            ContentType = "application/pdf",
            FileSize = 10,
            StorageKey = key,
            CurrentVersionId = Guid.NewGuid(),
            State = DocumentState.Available
        };
        context.Documents.Add(document);
        await context.SaveChangesAsync();
        storage.Published[key] = "%PDF-1.7\nsample"u8.ToArray();
        var service = new DocumentContentService(
            context, storage, new DocumentActivityService(context));

        var allowed = await service.OpenAsync(Principal(1), document.DocumentId, preview: true);
        var denied = await service.OpenAsync(Principal(999), document.DocumentId, preview: false);

        Assert.True(allowed.Found);
        Assert.Equal("budget.pdf", allowed.FileName);
        Assert.Equal("application/pdf", allowed.ContentType);
        Assert.True(allowed.Inline);
        Assert.False(denied.Found);
        Assert.Equal(2, await context.DocumentActivities.CountAsync());
        await allowed.Content!.DisposeAsync();
    }

    [Fact]
    public async Task Scan_status_is_owner_only_and_does_not_disclose_other_document_metadata()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var context = new ApplicationDbContext(options);
        await context.Database.EnsureCreatedAsync();
        var document = new Document
        {
            OwnerId = 1,
            Title = "Owner-only pending",
            Category = "Other",
            OriginalFileName = "pending.pdf",
            ContentType = "application/pdf",
            FileSize = 10,
            StorageKey = Guid.NewGuid().ToString("N"),
            CurrentVersionId = Guid.Empty,
            State = DocumentState.PendingScan
        };
        context.Documents.Add(document);
        await context.SaveChangesAsync();
        var service = new DocumentContentService(
            context, new MemoryDocumentStorage(), new DocumentActivityService(context));

        var ownerStatus = await service.GetScanStatusAsync(Principal(1), document.DocumentId);
        var otherStatus = await service.GetScanStatusAsync(Principal(999), document.DocumentId);

        Assert.Equal(nameof(DocumentState.PendingScan), ownerStatus?.State);
        Assert.Null(otherStatus);
    }

    [Fact]
    public async Task Scanner_unavailability_blocks_upload_before_storage_or_metadata()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var context = new ApplicationDbContext(options);
        await context.Database.EnsureCreatedAsync();
        var storage = new MemoryDocumentStorage();
        var service = CreateUploadService(
            context,
            storage,
            new TestScanner(ScannerReadiness.Unavailable("scanner_unavailable")));

        var result = await service.UploadAsync(
            Principal(1),
            [new DocumentUploadFile("one.pdf", "application/pdf",
                new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.7\nsample")))],
            ValidMetadata());

        Assert.False(result.Single().Accepted);
        Assert.Equal("scanner_unavailable", result.Single().ErrorCode);
        Assert.Equal(0, storage.StoreCount);
        Assert.Empty(await context.Documents.ToListAsync());
        Assert.Empty(await context.ScanJobs.ToListAsync());
    }

    [Fact]
    public async Task Project_upload_notification_targets_only_current_members_with_in_app_notifications()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var context = new ApplicationDbContext(options);
        await context.Database.EnsureCreatedAsync();
        context.Users.AddRange(
            new User
            {
                UserId = 9001,
                Email = "member@contoso.test",
                DisplayName = "Project Member",
                Role = UserRole.Employee,
                InAppNotificationsEnabled = true
            },
            new User
            {
                UserId = 9002,
                Email = "muted@contoso.test",
                DisplayName = "Muted Member",
                Role = UserRole.Employee,
                InAppNotificationsEnabled = false
            });
        var project = new Project { Name = "Upload project", ProjectManagerId = 1 };
        context.Projects.Add(project);
        context.ProjectMembers.AddRange(
            new ProjectMember { Project = project, UserId = 9001 },
            new ProjectMember { Project = project, UserId = 9002 });
        await context.SaveChangesAsync();
        var service = CreateUploadService(
            context, new MemoryDocumentStorage(), new TestScanner(ScannerReadiness.Ready()));

        var result = await service.UploadAsync(
            Principal(1),
            [new DocumentUploadFile(
                "brief.pdf", "application/pdf",
                new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.7\nsample")))],
            ValidMetadata() with { ProjectId = project.ProjectId });

        Assert.True(result.Single().Accepted);
        var notifications = await context.Notifications.ToListAsync();
        var notification = Assert.Single(notifications);
        Assert.Equal(9001, notification.UserId);
        Assert.Equal(NotificationType.ProjectUpdate, notification.Type);
        Assert.Contains("security scanning", notification.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static DocumentUploadMetadata ValidMetadata() =>
        new("Quarterly brief", "For review", "Project Documents");

    private static ClaimsPrincipal Principal(int userId) =>
        new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Role, "Administrator")
        ], "test"));

    private static DocumentUploadService CreateUploadService(
        ApplicationDbContext context,
        MemoryDocumentStorage storage,
        IMalwareScanner scanner) =>
        new(
            context,
            new DocumentAuthorizationService(context),
            storage,
            scanner,
            new DocumentValidationService(),
            new NotificationService(context),
            new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["DocumentManagement:MaximumFilesPerUpload"] = "10" }).Build());

    private static MemoryStream CreateOfficeFile(string documentEntry)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var contentTypes = archive.CreateEntry("[Content_Types].xml");
            using (var contentTypesWriter = new StreamWriter(contentTypes.Open()))
            {
                contentTypesWriter.Write("<Types/>");
            }

            var entry = archive.CreateEntry(documentEntry);
            using var writer = new StreamWriter(entry.Open());
            writer.Write("<document/>");
        }

        stream.Position = 0;
        return stream;
    }

    private sealed class TestScanner(ScannerReadiness readiness) : IMalwareScanner
    {
        public Task<ScannerReadiness> CheckReadinessAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(readiness);

        public Task<MalwareScanResult> ScanAsync(Stream content, CancellationToken cancellationToken = default) =>
            Task.FromResult(MalwareScanResult.Error("not_used_during_admission"));
    }

    private sealed class MemoryDocumentStorage : IDocumentStorage
    {
        private readonly Dictionary<string, byte[]> _quarantine = new();
        public Dictionary<string, byte[]> Published { get; } = new();
        public int StoreCount { get; private set; }

        public async Task<DocumentStorageWriteResult> StoreQuarantineAsync(
            Stream content,
            long maximumBytes,
            CancellationToken cancellationToken = default)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            if (buffer.Length > maximumBytes)
            {
                return DocumentStorageWriteResult.Failure("file_too_large", buffer.Length);
            }

            var key = Guid.NewGuid().ToString("N");
            _quarantine.Add(key, buffer.ToArray());
            StoreCount++;
            return DocumentStorageWriteResult.Success(key, buffer.Length);
        }

        public Task<Stream?> OpenQuarantineReadAsync(string storageKey, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream?>(_quarantine.TryGetValue(storageKey, out var bytes) ? new MemoryStream(bytes) : null);

        public Task<DocumentStorageOperationResult> PublishAsync(string storageKey, CancellationToken cancellationToken = default)
        {
            if (!_quarantine.Remove(storageKey, out var bytes))
            {
                return Task.FromResult(DocumentStorageOperationResult.Failure("missing"));
            }

            Published[storageKey] = bytes;
            return Task.FromResult(DocumentStorageOperationResult.Success());
        }

        public Task<Stream?> OpenPublishedReadAsync(string storageKey, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream?>(Published.TryGetValue(storageKey, out var bytes) ? new MemoryStream(bytes) : null);

        public Task<DocumentStorageOperationResult> DeleteAsync(string storageKey, CancellationToken cancellationToken = default)
        {
            _quarantine.Remove(storageKey);
            Published.Remove(storageKey);
            return Task.FromResult(DocumentStorageOperationResult.Success());
        }

        public Task<DocumentStorageOperationResult> MarkCleanupPendingAsync(
            string storageKey,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(DocumentStorageOperationResult.Success());

        public Task<IReadOnlyList<string>> GetPendingCleanupKeysAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }
}
