using Microsoft.AspNetCore.Hosting;

namespace ContosoDashboard.Services;

/// <summary>
/// Private, opaque-key storage for local training. The configured root is rejected if it
/// resolves inside the public web root, so uploaded bytes are never served as static files.
/// </summary>
public sealed class LocalDocumentStorage : IDocumentStorage
{
    private const long MaximumSupportedBytes = 26_214_400;
    private readonly string _quarantineDirectory;
    private readonly string _publishedDirectory;
    private readonly string _cleanupDirectory;

    public LocalDocumentStorage(IWebHostEnvironment environment, IConfiguration configuration)
        : this(
            ResolveRoot(environment, configuration),
            environment.WebRootPath)
    {
    }

    public LocalDocumentStorage(string privateStorageRoot)
        : this(privateStorageRoot, null)
    {
    }

    private LocalDocumentStorage(string privateStorageRoot, string? webRootPath)
    {
        var fullRoot = Path.GetFullPath(privateStorageRoot);
        EnsureOutsideWebRoot(fullRoot, webRootPath);

        _quarantineDirectory = Path.Combine(fullRoot, "quarantine");
        _publishedDirectory = Path.Combine(fullRoot, "published");
        _cleanupDirectory = Path.Combine(fullRoot, "cleanup");
        Directory.CreateDirectory(_quarantineDirectory);
        Directory.CreateDirectory(_publishedDirectory);
        Directory.CreateDirectory(_cleanupDirectory);
    }

    private static string ResolveRoot(IWebHostEnvironment environment, IConfiguration configuration)
    {
        var configuredRoot = configuration["PrivateDocumentStorage:RootPath"];
        return string.IsNullOrWhiteSpace(configuredRoot)
            ? Path.Combine(environment.ContentRootPath, "App_Data", "PrivateDocuments")
            : Path.IsPathRooted(configuredRoot)
                ? configuredRoot
                : Path.Combine(environment.ContentRootPath, configuredRoot);
    }

    public async Task<DocumentStorageWriteResult> StoreQuarantineAsync(
        Stream content,
        long maximumBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!content.CanRead || maximumBytes is <= 0 or > MaximumSupportedBytes)
        {
            return DocumentStorageWriteResult.Failure("invalid_storage_request");
        }

        var storageKey = Guid.NewGuid().ToString("N");
        var path = GetPath(_quarantineDirectory, storageKey);
        long bytesWritten = 0;
        try
        {
            await using var target = new FileStream(
                path,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var buffer = new byte[64 * 1024];
            while (true)
            {
                var read = await content.ReadAsync(buffer.AsMemory(), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                bytesWritten += read;
                if (bytesWritten > maximumBytes)
                {
                    await target.DisposeAsync();
                    if (!TryDeleteFile(path))
                    {
                        await MarkCleanupPendingAsync(storageKey, CancellationToken.None);
                    }

                    return DocumentStorageWriteResult.Failure("file_too_large", bytesWritten);
                }

                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }

            if (bytesWritten == 0)
            {
                await target.DisposeAsync();
                if (!TryDeleteFile(path))
                {
                    await MarkCleanupPendingAsync(storageKey, CancellationToken.None);
                }

                return DocumentStorageWriteResult.Failure("empty_file");
            }

            await target.FlushAsync(cancellationToken);
            return DocumentStorageWriteResult.Success(storageKey, bytesWritten);
        }
        catch (OperationCanceledException)
        {
            if (!TryDeleteFile(path))
            {
                await MarkCleanupPendingAsync(storageKey, CancellationToken.None);
            }

            throw;
        }
        catch (IOException)
        {
            if (!TryDeleteFile(path))
            {
                await MarkCleanupPendingAsync(storageKey, CancellationToken.None);
            }

            return DocumentStorageWriteResult.Failure("storage_write_failed", bytesWritten);
        }
        catch (UnauthorizedAccessException)
        {
            if (!TryDeleteFile(path))
            {
                await MarkCleanupPendingAsync(storageKey, CancellationToken.None);
            }

            return DocumentStorageWriteResult.Failure("storage_write_failed", bytesWritten);
        }
    }

    public Task<Stream?> OpenQuarantineReadAsync(
        string storageKey,
        CancellationToken cancellationToken = default) =>
        OpenReadAsync(_quarantineDirectory, storageKey, cancellationToken);

    public async Task<DocumentStorageOperationResult> PublishAsync(
        string storageKey,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = GetPath(_quarantineDirectory, storageKey);
        var destination = GetPath(_publishedDirectory, storageKey);

        try
        {
            if (File.Exists(destination))
            {
                return File.Exists(source)
                    ? DocumentStorageOperationResult.Failure("storage_key_conflict")
                    : DocumentStorageOperationResult.Success();
            }

            if (!File.Exists(source))
            {
                return DocumentStorageOperationResult.Failure("quarantine_object_missing");
            }

            File.Move(source, destination);
            return DocumentStorageOperationResult.Success();
        }
        catch (IOException)
        {
            return DocumentStorageOperationResult.Failure("storage_publish_failed");
        }
        catch (UnauthorizedAccessException)
        {
            return DocumentStorageOperationResult.Failure("storage_publish_failed");
        }
    }

    public Task<Stream?> OpenPublishedReadAsync(
        string storageKey,
        CancellationToken cancellationToken = default) =>
        OpenReadAsync(_publishedDirectory, storageKey, cancellationToken);

    public async Task<DocumentStorageOperationResult> DeleteAsync(
        string storageKey,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var deletedQuarantine = TryDeleteFile(GetPath(_quarantineDirectory, storageKey));
            var deletedPublished = TryDeleteFile(GetPath(_publishedDirectory, storageKey));
            if (!deletedQuarantine || !deletedPublished)
            {
                await MarkCleanupPendingAsync(storageKey, CancellationToken.None);
                return DocumentStorageOperationResult.Failure("storage_cleanup_failed");
            }

            TryDeleteFile(GetCleanupMarkerPath(storageKey));
            return DocumentStorageOperationResult.Success();
        }
        catch (IOException)
        {
            await MarkCleanupPendingAsync(storageKey, CancellationToken.None);
            return DocumentStorageOperationResult.Failure("storage_cleanup_failed");
        }
        catch (UnauthorizedAccessException)
        {
            await MarkCleanupPendingAsync(storageKey, CancellationToken.None);
            return DocumentStorageOperationResult.Failure("storage_cleanup_failed");
        }
    }

    public async Task<DocumentStorageOperationResult> MarkCleanupPendingAsync(
        string storageKey,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var marker = GetCleanupMarkerPath(storageKey);
            if (!File.Exists(marker))
            {
                await using var markerStream = new FileStream(
                    marker, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    bufferSize: 1, FileOptions.Asynchronous);
            }

            return DocumentStorageOperationResult.Success();
        }
        catch (IOException)
        {
            return DocumentStorageOperationResult.Failure("cleanup_marker_write_failed");
        }
        catch (UnauthorizedAccessException)
        {
            return DocumentStorageOperationResult.Failure("cleanup_marker_write_failed");
        }
    }

    public Task<IReadOnlyList<string>> GetPendingCleanupKeysAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var keys = Directory.EnumerateFiles(_cleanupDirectory, "*.cleanup")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(name => name is not null && Guid.TryParseExact(name, "N", out _))
            .Cast<string>()
            .ToArray();
        return Task.FromResult<IReadOnlyList<string>>(keys);
    }

    private static Task<Stream?> OpenReadAsync(
        string directory,
        string storageKey,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var path = GetPath(directory, storageKey);
            Stream? stream = File.Exists(path)
                ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan)
                : null;
            return Task.FromResult(stream);
        }
        catch (IOException)
        {
            return Task.FromResult<Stream?>(null);
        }
        catch (UnauthorizedAccessException)
        {
            return Task.FromResult<Stream?>(null);
        }
    }

    private static string GetPath(string directory, string storageKey)
    {
        if (!Guid.TryParseExact(storageKey, "N", out _))
        {
            throw new ArgumentException("Storage keys must be server-generated GUID values.", nameof(storageKey));
        }

        return Path.Combine(directory, storageKey);
    }

    private string GetCleanupMarkerPath(string storageKey)
    {
        if (!Guid.TryParseExact(storageKey, "N", out _))
        {
            throw new ArgumentException("Storage keys must be server-generated GUID values.", nameof(storageKey));
        }

        return Path.Combine(_cleanupDirectory, $"{storageKey}.cleanup");
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void EnsureOutsideWebRoot(string storageRoot, string? webRoot)
    {
        if (string.IsNullOrWhiteSpace(webRoot))
        {
            return;
        }

        var fullWebRoot = Path.GetFullPath(webRoot);
        var relative = Path.GetRelativePath(fullWebRoot, storageRoot);
        if (relative == "." ||
            (!Path.IsPathRooted(relative) &&
             !relative.Equals("..", StringComparison.Ordinal) &&
             !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
             !relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("Private document storage must be outside the public web root.");
        }
    }
}
