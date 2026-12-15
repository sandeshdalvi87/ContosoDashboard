using ContosoDashboard.Data;
using ContosoDashboard.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ContosoDashboard.Services;

/// <summary>
/// Replays durable outbox entries, releases expired processing leases, and retries
/// private-storage cleanup markers. Queue and filesystem operations are intentionally
/// idempotent because this service may run in both the web host and worker.
/// </summary>
public sealed class ScanReconciliationService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ScanReconciliationService> _logger;
    private readonly TimeSpan _interval;
    private readonly TimeSpan _lostMessageAge;

    public ScanReconciliationService(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<ScanReconciliationService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _interval = TimeSpan.FromSeconds(ReadInt(configuration, "DocumentScanQueue:ReconciliationIntervalSeconds", 30, 5, 3600));
        _lostMessageAge = TimeSpan.FromSeconds(ReadInt(configuration, "DocumentScanQueue:LostMessageAgeSeconds", 300, 30, 86_400));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Document scan reconciliation failed; it will be retried.");
            }

            await Task.Delay(_interval, stoppingToken);
        }
    }

    public async Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IDocumentStorage>();
        var dispatcher = scope.ServiceProvider.GetRequiredService<ScanOutboxDispatcher>();
        var processor = scope.ServiceProvider.GetRequiredService<ScanJobProcessor>();
        var deletionService = scope.ServiceProvider.GetRequiredService<DocumentDeletionService>();
        var now = DateTime.UtcNow;

        var expiredJobs = await context.ScanJobs
            .Include(job => job.Document)
            .Where(job => job.State == ScanJobState.Scanning &&
                          job.LeaseExpiry.HasValue &&
                          job.LeaseExpiry.Value <= now)
            .OrderBy(job => job.LeaseExpiry)
            .Take(100)
            .ToListAsync(cancellationToken);

        foreach (var job in expiredJobs)
        {
            if (job.Document.State == DocumentState.Deleting)
            {
                job.State = ScanJobState.Failed;
                job.LastErrorCode = "document_deleting";
                job.LeaseExpiry = null;
                job.CompletedAt = now;
                job.UpdatedAt = now;
                job.ConcurrencyVersion++;
                var deletionOutbox = await context.OutboxMessages
                    .SingleOrDefaultAsync(item => item.ScanJobId == job.Id, cancellationToken);
                if (deletionOutbox is not null)
                {
                    deletionOutbox.DispatchState = OutboxDispatchState.Failed;
                    deletionOutbox.UpdatedAt = now;
                }

                continue;
            }

            if (job.AttemptCount >= ReadInt(
                    scope.ServiceProvider.GetRequiredService<IConfiguration>(),
                    "DocumentScanQueue:MaximumAttempts", 5, 1, 20))
            {
                await processor.HandlePoisonAsync(job.ExternalJobToken, cancellationToken);
                continue;
            }

            job.State = ScanJobState.Pending;
            job.LeaseExpiry = null;
            job.UpdatedAt = now;
            job.ConcurrencyVersion++;
            var message = await context.OutboxMessages
                .SingleOrDefaultAsync(item => item.ScanJobId == job.Id, cancellationToken);
            if (message is not null)
            {
                message.DispatchState = OutboxDispatchState.Pending;
                message.DispatchedAt = null;
                message.UpdatedAt = now;
            }
        }

        var lostMessageCutoff = now - _lostMessageAge;
        var lostMessages = await context.OutboxMessages
            .Include(message => message.ScanJob)
            .Where(message =>
                message.DispatchState == OutboxDispatchState.Dispatched &&
                message.DispatchedAt.HasValue &&
                message.DispatchedAt.Value <= lostMessageCutoff &&
                message.ScanJob.State == ScanJobState.Pending &&
                (!message.ScanJob.LeaseExpiry.HasValue || message.ScanJob.LeaseExpiry <= now))
            .Take(100)
            .ToListAsync(cancellationToken);
        foreach (var message in lostMessages)
        {
            message.DispatchState = OutboxDispatchState.Pending;
            message.DispatchedAt = null;
            message.UpdatedAt = now;
        }

        await context.SaveChangesAsync(cancellationToken);
        await dispatcher.DispatchPendingAsync(cancellationToken: cancellationToken);
        await ReconcileCleanupAsync(context, storage, cancellationToken);
        await deletionService.ReconcileDeletingDocumentsAsync(cancellationToken);
    }

    private static async Task ReconcileCleanupAsync(
        ApplicationDbContext context,
        IDocumentStorage storage,
        CancellationToken cancellationToken)
    {
        var cleanupKeys = (await storage.GetPendingCleanupKeysAsync(cancellationToken)).ToArray();
        foreach (var key in cleanupKeys)
        {
            var isReferenced = await context.Documents.AsNoTracking().AnyAsync(document =>
                (document.StorageKey == key &&
                 document.CurrentVersionId != Guid.Empty &&
                 document.State != DocumentState.Deleting) ||
                document.PendingStorageKey == key,
                cancellationToken);
            if (!isReferenced)
            {
                await storage.DeleteAsync(key, cancellationToken);
            }
        }
    }

    private static int ReadInt(IConfiguration configuration, string key, int fallback, int minimum, int maximum) =>
        int.TryParse(configuration[key], out var value)
            ? Math.Clamp(value, minimum, maximum)
            : fallback;
}
