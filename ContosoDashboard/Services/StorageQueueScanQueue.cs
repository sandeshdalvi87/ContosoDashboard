using Azure;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;

namespace ContosoDashboard.Services;

public sealed class StorageQueueScanQueue : IScanQueue
{
    private readonly QueueClient _queueClient;

    public StorageQueueScanQueue(IConfiguration configuration)
    {
        var connectionString = configuration["DocumentScanQueue:ConnectionString"]
            ?? "UseDevelopmentStorage=true";
        var queueName = configuration["DocumentScanQueue:QueueName"] ?? "document-scan";
        _queueClient = new QueueClient(connectionString, queueName, new QueueClientOptions
        {
            MessageEncoding = QueueMessageEncoding.Base64
        });
    }

    public async Task<QueueDispatchResult> EnqueueAsync(
        string opaqueJobId,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParseExact(opaqueJobId, "N", out _))
        {
            return QueueDispatchResult.Failure("invalid_job_token");
        }

        try
        {
            await _queueClient.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
            await _queueClient.SendMessageAsync(opaqueJobId, cancellationToken: cancellationToken);
            return QueueDispatchResult.Success();
        }
        catch (RequestFailedException)
        {
            return QueueDispatchResult.Failure("queue_unavailable");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return QueueDispatchResult.Failure("queue_timeout");
        }
    }

    public async Task<bool> IsReadyAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _queueClient.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
            return true;
        }
        catch (RequestFailedException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
