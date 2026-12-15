using ContosoDashboard.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ContosoDashboard.ScanWorker;

public sealed class ScanDocumentFunction
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ScanDocumentFunction> _logger;

    public ScanDocumentFunction(IServiceScopeFactory scopeFactory, ILogger<ScanDocumentFunction> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    [Function(nameof(ScanDocumentFunction))]
    public async Task Run(
        [QueueTrigger("document-scan", Connection = "AzureWebJobsStorage")] string opaqueJobId,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var processor = scope.ServiceProvider.GetRequiredService<ScanJobProcessor>();
        var result = await processor.ProcessAsync(opaqueJobId, cancellationToken);
        if (result.Outcome == ScanProcessOutcome.Failed)
        {
            _logger.LogWarning("Document scan ended in a terminal state. OutcomeCode={OutcomeCode}",
                result.ErrorCode ?? "scan_failed");
        }
    }
}
