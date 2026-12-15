namespace ContosoDashboard.Services;

public interface IScanQueue
{
    Task<QueueDispatchResult> EnqueueAsync(
        string opaqueJobId,
        CancellationToken cancellationToken = default);

    Task<bool> IsReadyAsync(CancellationToken cancellationToken = default);
}

public sealed record QueueDispatchResult(bool Succeeded, string? ErrorCode)
{
    public static QueueDispatchResult Success() => new(true, null);
    public static QueueDispatchResult Failure(string errorCode) => new(false, errorCode);
}
