using ContosoDashboard.Data;
using ContosoDashboard.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var host = new HostBuilder()
    .ConfigureFunctionsWorkerDefaults()
    .ConfigureServices((context, services) =>
    {
        var connectionString = context.Configuration["DefaultConnection"]
            ?? "Data Source=..\\ContosoDashboard\\ContosoDashboard.db";
        var storageRoot = context.Configuration["PrivateDocumentStorage__RootPath"]
            ?? "..\\ContosoDashboard\\App_Data\\PrivateDocuments";

        services.AddDbContext<ApplicationDbContext>(options => options.UseSqlite(connectionString));
        services.AddSingleton<IDocumentStorage>(_ => new LocalDocumentStorage(storageRoot));
        services.AddSingleton<IMalwareScanner, ClamAvScanner>();
        services.AddScoped<IDocumentAuthorizationService, DocumentAuthorizationService>();
        services.AddSingleton<IScanQueue, StorageQueueScanQueue>();
        services.AddScoped<ScanOutboxDispatcher>();
        services.AddScoped<ScanJobProcessor>();
        services.AddScoped<DocumentDeletionService>();
        services.AddHostedService<ScanReconciliationService>();
    })
    .Build();

using (var scope = host.Services.CreateScope())
{
    var database = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    await DatabaseInitializer.InitializeAsync(database);
}

await host.RunAsync();
