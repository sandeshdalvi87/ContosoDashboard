using ContosoDashboard.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Xunit;

namespace ContosoDashboard.Tests.Services;

public sealed class LocalDocumentStorageTests
{
    [Fact]
    public async Task Quarantine_object_is_private_until_promoted_and_delete_is_idempotent()
    {
        using var directory = new TemporaryDirectory();
        var storage = CreateStorage(directory.Path);

        var stored = await storage.StoreQuarantineAsync(
            new MemoryStream("private bytes"u8.ToArray()),
            1024);

        Assert.True(stored.Succeeded);
        Assert.NotNull(stored.StorageKey);
        Assert.False(File.Exists(Path.Combine(directory.Path, "wwwroot", stored.StorageKey!)));
        await using (var quarantined = await storage.OpenQuarantineReadAsync(stored.StorageKey!))
        {
            Assert.NotNull(quarantined);
        }

        Assert.True((await storage.PublishAsync(stored.StorageKey!)).Succeeded);
        Assert.Null(await storage.OpenQuarantineReadAsync(stored.StorageKey!));
        using (var published = await storage.OpenPublishedReadAsync(stored.StorageKey!))
        {
            Assert.NotNull(published);
        }

        Assert.True((await storage.DeleteAsync(stored.StorageKey!)).Succeeded);
        Assert.True((await storage.DeleteAsync(stored.StorageKey!)).Succeeded);
        Assert.Null(await storage.OpenPublishedReadAsync(stored.StorageKey!));
    }

    [Fact]
    public async Task Oversized_stream_is_rejected_and_partial_bytes_are_removed()
    {
        using var directory = new TemporaryDirectory();
        var storage = CreateStorage(directory.Path);

        var result = await storage.StoreQuarantineAsync(new MemoryStream(new byte[8]), 4);

        Assert.False(result.Succeeded);
        Assert.Equal("file_too_large", result.ErrorCode);
        Assert.Empty(Directory.GetFiles(Path.Combine(directory.Path, "private", "quarantine")));
    }

    [Fact]
    public async Task User_controlled_paths_are_not_accepted_as_storage_keys()
    {
        using var directory = new TemporaryDirectory();
        var storage = CreateStorage(directory.Path);

        await Assert.ThrowsAsync<ArgumentException>(
            () => storage.OpenPublishedReadAsync("..\\outside"));
    }

    [Fact]
    public async Task Cleanup_markers_survive_until_storage_cleanup_succeeds()
    {
        using var directory = new TemporaryDirectory();
        var storage = CreateStorage(directory.Path);
        var key = Guid.NewGuid().ToString("N");

        Assert.True((await storage.MarkCleanupPendingAsync(key)).Succeeded);
        Assert.Equal([key], await storage.GetPendingCleanupKeysAsync());

        Assert.True((await storage.DeleteAsync(key)).Succeeded);
        Assert.Empty(await storage.GetPendingCleanupKeysAsync());
    }

    [Fact]
    public void Storage_root_inside_public_web_root_is_rejected()
    {
        using var directory = new TemporaryDirectory();
        var webRoot = Path.Combine(directory.Path, "wwwroot");
        Directory.CreateDirectory(webRoot);
        var environment = new TestWebHostEnvironment(directory.Path, webRoot);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["PrivateDocumentStorage:RootPath"] = "wwwroot\\uploads" }).Build();

        Assert.Throws<InvalidOperationException>(() => new LocalDocumentStorage(environment, configuration));
    }

    private static LocalDocumentStorage CreateStorage(string root)
    {
        var webRoot = Path.Combine(root, "wwwroot");
        Directory.CreateDirectory(webRoot);
        return new LocalDocumentStorage(
            new TestWebHostEnvironment(root, webRoot),
            new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["PrivateDocumentStorage:RootPath"] = "private" }).Build());
    }

    private sealed class TestWebHostEnvironment(string contentRoot, string webRoot) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "ContosoDashboard.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = webRoot;
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "ContosoDashboard.StorageTests",
            Guid.NewGuid().ToString("N"));

        public TemporaryDirectory() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
