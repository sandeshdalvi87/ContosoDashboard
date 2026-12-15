using ContosoDashboard.Data;
using ContosoDashboard.Models;
using Microsoft.EntityFrameworkCore;

namespace ContosoDashboard.Services;

public sealed class ScanOutboxDispatcher
{
    private readonly ApplicationDbContext _context;
    private readonly IScanQueue _queue;

    public ScanOutboxDispatcher(ApplicationDbContext context, IScanQueue queue)
    {
        _context = context;
        _queue = queue;
    }

    public async Task<int> DispatchPendingAsync(
        int batchSize = 50,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var pending = await _context.OutboxMessages
            .Include(message => message.ScanJob)
            .Where(message =>
                (message.DispatchState == OutboxDispatchState.Pending ||
                 message.DispatchState == OutboxDispatchState.Failed) &&
                message.ScanJob.State == ScanJobState.Pending &&
                (!message.ScanJob.LeaseExpiry.HasValue || message.ScanJob.LeaseExpiry <= now))
            .OrderBy(message => message.CreatedAt)
            .Take(Math.Clamp(batchSize, 1, 500))
            .ToListAsync(cancellationToken);

        var dispatchedCount = 0;
        foreach (var message in pending)
        {
            QueueDispatchResult result;
            try
            {
                // Queue payloads contain only a random opaque token, never a path or user data.
                result = await _queue.EnqueueAsync(message.ScanJob.ExternalJobToken, cancellationToken);
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException)
            {
                result = QueueDispatchResult.Failure("queue_unavailable");
            }

            message.UpdatedAt = DateTime.UtcNow;
            if (result.Succeeded)
            {
                message.DispatchState = OutboxDispatchState.Dispatched;
                message.DispatchedAt = message.UpdatedAt;
                dispatchedCount++;
            }
            else
            {
                message.DispatchState = OutboxDispatchState.Failed;
            }

            await _context.SaveChangesAsync(cancellationToken);
        }

        return dispatchedCount;
    }
}
