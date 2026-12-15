namespace ContosoDashboard.Services;

public interface IDocumentStorage
{
    Task<DocumentStorageWriteResult> StoreQuarantineAsync(
        Stream content,
        long maximumBytes,
        CancellationToken cancellationToken = default);

    Task<Stream?> OpenQuarantineReadAsync(
        string storageKey,
        CancellationToken cancellationToken = default);

    Task<DocumentStorageOperationResult> PublishAsync(
        string storageKey,
        CancellationToken cancellationToken = default);

    Task<Stream?> OpenPublishedReadAsync(
        string storageKey,
        CancellationToken cancellationToken = default);

    Task<DocumentStorageOperationResult> DeleteAsync(
        string storageKey,
        CancellationToken cancellationToken = default);

    Task<DocumentStorageOperationResult> MarkCleanupPendingAsync(
        string storageKey,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetPendingCleanupKeysAsync(
        CancellationToken cancellationToken = default);
}

public sealed record DocumentStorageWriteResult(
    bool Succeeded,
    string? StorageKey,
    long BytesWritten,
    string? ErrorCode)
{
    public static DocumentStorageWriteResult Success(string key, long bytes) =>
        new(true, key, bytes, null);

    public static DocumentStorageWriteResult Failure(string errorCode, long bytes = 0) =>
        new(false, null, bytes, errorCode);
}

public sealed record DocumentStorageOperationResult(bool Succeeded, string? ErrorCode)
{
    public static DocumentStorageOperationResult Success() => new(true, null);
    public static DocumentStorageOperationResult Failure(string errorCode) => new(false, errorCode);
}
