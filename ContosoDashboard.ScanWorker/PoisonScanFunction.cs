using ContosoDashboard.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ContosoDashboard.ScanWorker;

public sealed class PoisonScanFunction
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PoisonScanFunction> _logger;

    public PoisonScanFunction(IServiceScopeFactory scopeFactory, ILogger<PoisonScanFunction> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    [Function(nameof(PoisonScanFunction))]
    public async Task Run(
        [QueueTrigger("document-scan-poison", Connection = "AzureWebJobsStorage")] string opaqueJobId,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var processor = scope.ServiceProvider.GetRequiredService<ScanJobProcessor>();
        var result = await processor.HandlePoisonAsync(opaqueJobId, cancellationToken);
        if (result.Outcome == ScanProcessOutcome.Failed)
        {
            _logger.LogWarning("Poison scan message was recorded as terminal. OutcomeCode={OutcomeCode}",
                result.ErrorCode ?? "poison_queue");
        }
    }
}
