using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ContosoDashboard.Data;
using ContosoDashboard.Models;
using ContosoDashboard.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ContosoDashboard.Tests.Scanning;

public sealed class ScanLifecycleTests
{
    [Theory]
    [InlineData("stream: OK", MalwareScanVerdict.Clean)]
    [InlineData("stream: Eicar-Test-Signature FOUND", MalwareScanVerdict.Unsafe)]
    [InlineData("unexpected reply", MalwareScanVerdict.Error)]
    public async Task Scanner_returns_explicit_clean_unsafe_or_error_verdicts(
        string reply,
        MalwareScanVerdict expected)
    {
        await using var server = await FakeClamServer.StartAsync(reply);
        var scanner = CreateScanner(server.Port);

        var result = await scanner.ScanAsync(new MemoryStream("sample"u8.ToArray()));

        Assert.Equal(expected, result.Verdict);
        await server.Completion;
    }

    [Fact]
    public async Task Scanner_timeout_fails_closed()
    {
        await using var server = await FakeClamServer.StartAsync("stream: OK", delayReply: true);
        var scanner = CreateScanner(server.Port, scanTimeoutMilliseconds: 100);

        var result = await scanner.ScanAsync(new MemoryStream("sample"u8.ToArray()));

        Assert.Equal(MalwareScanVerdict.Error, result.Verdict);
        Assert.Equal("scanner_timeout", result.ErrorCode);
    }

    [Fact]
    public async Task Readiness_accepts_fresh_signatures_from_a_single_command_connection()
    {
        await using var server = await FakeClamServer.StartAsync("stream: OK");
        var scanner = CreateScanner(server.Port);

        var readiness = await scanner.CheckReadinessAsync();

        Assert.True(readiness.IsReady, readiness.ErrorCode);
        await server.Completion;
    }

    [Fact]
    public async Task Readiness_rejects_stale_signatures()
    {
        await using var server = await FakeClamServer.StartAsync(
            "stream: OK",
            signatureDate: DateTime.UtcNow.AddDays(-2));
        var scanner = CreateScanner(server.Port, maximumSignatureAgeHours: 24);

        var readiness = await scanner.CheckReadinessAsync();

        Assert.False(readiness.IsReady);
        Assert.Equal("scanner_signatures_stale", readiness.ErrorCode);
        await server.Completion;
    }

    [Fact]
    public async Task Readiness_rejects_malformed_signature_version()
    {
        await using var server = await FakeClamServer.StartAsync(
            "stream: OK",
            signatureReply: "ClamAV version without signature date");
        var scanner = CreateScanner(server.Port);

        var readiness = await scanner.CheckReadinessAsync();

        Assert.False(readiness.IsReady);
        Assert.Equal("scanner_signature_date_unknown", readiness.ErrorCode);
        await server.Completion;
    }

    [Fact]
    public async Task Failed_outbox_dispatch_is_replayed_with_only_an_opaque_job_token()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var context = new ApplicationDbContext(options);
        await context.Database.EnsureCreatedAsync();
        var token = Guid.NewGuid().ToString("N");
        var document = new Document
        {
            OwnerId = 1,
            Title = "Pending",
            Category = "Other",
            OriginalFileName = "pending.pdf",
            ContentType = "application/pdf",
            FileSize = 10,
            StorageKey = Guid.NewGuid().ToString("N"),
            CurrentVersionId = Guid.Empty,
            PendingVersionId = Guid.NewGuid(),
            State = DocumentState.PendingScan
        };
        var job = new ScanJob
        {
            Document = document,
            CandidateVersionId = document.PendingVersionId!.Value,
            QuarantineKey = document.StorageKey,
            ExternalJobToken = token
        };
        context.OutboxMessages.Add(new OutboxMessage { ScanJob = job });
        await context.SaveChangesAsync();

        var queue = new FakeQueue(
            QueueDispatchResult.Failure("queue_unavailable"),
            QueueDispatchResult.Success());
        var dispatcher = new ScanOutboxDispatcher(context, queue);

        await dispatcher.DispatchPendingAsync();
        Assert.Equal(OutboxDispatchState.Failed, (await context.OutboxMessages.SingleAsync()).DispatchState);
        await dispatcher.DispatchPendingAsync();

        Assert.Equal(OutboxDispatchState.Dispatched, (await context.OutboxMessages.SingleAsync()).DispatchState);
        Assert.Equal([token, token], queue.Messages);
        Assert.DoesNotContain(document.StorageKey, string.Join(";", queue.Messages));
        Assert.DoesNotContain(document.OriginalFileName, string.Join(";", queue.Messages));
    }

    [Fact]
    public async Task Clean_scan_publishes_exact_candidate_and_duplicate_delivery_is_a_no_op()
    {
        await using var fixture = await ScanFixture.CreateAsync();
        var processor = fixture.CreateProcessor(MalwareScanResult.Clean());

        var first = await processor.ProcessAsync(fixture.Job.ExternalJobToken);
        var duplicate = await processor.ProcessAsync(fixture.Job.ExternalJobToken);

        Assert.Equal(ScanProcessOutcome.Published, first.Outcome);
        Assert.Equal(ScanProcessOutcome.Skipped, duplicate.Outcome);
        Assert.Equal(DocumentState.Available, fixture.Document.State);
        Assert.Equal(fixture.Job.CandidateVersionId, fixture.Document.CurrentVersionId);
        Assert.Equal(ScanJobState.Clean, fixture.Job.State);
        Assert.Contains(fixture.Storage.Published, pair => pair.Key == fixture.StorageKey);
    }

    [Fact]
    public async Task Unsafe_scan_never_publishes_and_transient_errors_retry_then_fail_closed()
    {
        await using var unsafeFixture = await ScanFixture.CreateAsync();
        var unsafeProcessor = unsafeFixture.CreateProcessor(MalwareScanResult.Unsafe());
        var unsafeResult = await unsafeProcessor.ProcessAsync(unsafeFixture.Job.ExternalJobToken);

        Assert.Equal(ScanProcessOutcome.Rejected, unsafeResult.Outcome);
        Assert.Equal(DocumentState.Rejected, unsafeFixture.Document.State);
        Assert.Empty(unsafeFixture.Storage.Published);

        await using var failedFixture = await ScanFixture.CreateAsync(maximumAttempts: 2);
        var failedProcessor = failedFixture.CreateProcessor(MalwareScanResult.Error("scanner_timeout"));
        var firstAttempt = await failedProcessor.ProcessAsync(failedFixture.Job.ExternalJobToken);
        failedFixture.Job.LeaseExpiry = DateTime.UtcNow.AddSeconds(-1);
        await failedFixture.Context.SaveChangesAsync();
        var terminalAttempt = await failedProcessor.ProcessAsync(failedFixture.Job.ExternalJobToken);

        Assert.Equal(ScanProcessOutcome.RetryScheduled, firstAttempt.Outcome);
        Assert.Equal(OutboxDispatchState.Pending, failedFixture.Outbox.DispatchState);
        Assert.Equal(ScanProcessOutcome.Failed, terminalAttempt.Outcome);
        Assert.Equal(DocumentState.ScanFailed, failedFixture.Document.State);
        Assert.Equal(ScanJobState.Failed, failedFixture.Job.State);
        Assert.Empty(failedFixture.Storage.Published);
    }

    [Fact]
    public async Task Stale_candidate_and_unexpired_lease_cannot_be_published()
    {
        await using var fixture = await ScanFixture.CreateAsync();
        var processor = fixture.CreateProcessor(MalwareScanResult.Clean());
        fixture.Job.State = ScanJobState.Scanning;
        fixture.Job.LeaseExpiry = DateTime.UtcNow.AddMinutes(2);
        await fixture.Context.SaveChangesAsync();

        var leasedResult = await processor.ProcessAsync(fixture.Job.ExternalJobToken);
        Assert.Equal(ScanProcessOutcome.Skipped, leasedResult.Outcome);
        Assert.Empty(fixture.Storage.Published);

        fixture.Job.LeaseExpiry = DateTime.UtcNow.AddMinutes(-1);
        fixture.Document.PendingVersionId = Guid.NewGuid();
        await fixture.Context.SaveChangesAsync();

        var staleResult = await processor.ProcessAsync(fixture.Job.ExternalJobToken);
        Assert.Equal(ScanProcessOutcome.Skipped, staleResult.Outcome);
        Assert.Empty(fixture.Storage.Published);
    }

    [Fact]
    public async Task Poisoned_job_is_terminal_audited_and_notifies_its_owner()
    {
        await using var fixture = await ScanFixture.CreateAsync();
        var processor = fixture.CreateProcessor(MalwareScanResult.Error("scanner_timeout"));

        var result = await processor.HandlePoisonAsync(fixture.Job.ExternalJobToken);

        Assert.Equal(ScanProcessOutcome.Failed, result.Outcome);
        Assert.Equal(ScanJobState.Failed, fixture.Job.State);
        Assert.Equal(DocumentState.ScanFailed, fixture.Document.State);
        Assert.Equal("poison_queue", fixture.Job.LastErrorCode);
        var notification = await fixture.Context.Notifications.SingleAsync();
        Assert.Equal(fixture.Document.OwnerId, notification.UserId);
        Assert.Contains("not made available", notification.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Interrupted_publication_is_retried_without_exposing_pending_bytes()
    {
        await using var fixture = await ScanFixture.CreateAsync();
        fixture.Storage.FailAfterPublishOnce = true;
        var processor = fixture.CreateProcessor(MalwareScanResult.Clean());

        var interrupted = await processor.ProcessAsync(fixture.Job.ExternalJobToken);
        Assert.Equal(ScanProcessOutcome.RetryScheduled, interrupted.Outcome);
        Assert.Equal(DocumentState.PendingScan, fixture.Document.State);
        Assert.False(await new DocumentAuthorizationService(fixture.Context)
            .CanReadAsync(new System.Security.Claims.ClaimsPrincipal(
                new System.Security.Claims.ClaimsIdentity(
                    [new System.Security.Claims.Claim(
                        System.Security.Claims.ClaimTypes.NameIdentifier, "1")], "test")),
                fixture.Document.DocumentId));

        fixture.Job.LeaseExpiry = DateTime.UtcNow.AddSeconds(-1);
        await fixture.Context.SaveChangesAsync();
        var recovered = await processor.ProcessAsync(fixture.Job.ExternalJobToken);

        Assert.Equal(ScanProcessOutcome.Published, recovered.Outcome);
        Assert.Equal(DocumentState.Available, fixture.Document.State);
    }

    [Fact]
    public async Task Failed_byte_cleanup_is_persisted_for_reconciliation()
    {
        await using var fixture = await ScanFixture.CreateAsync();
        fixture.Storage.FailDelete = true;
        var processor = fixture.CreateProcessor(MalwareScanResult.Unsafe());

        var result = await processor.ProcessAsync(fixture.Job.ExternalJobToken);

        Assert.Equal(ScanProcessOutcome.Rejected, result.Outcome);
        Assert.Contains(fixture.StorageKey, fixture.Storage.PendingCleanup);

        fixture.Storage.FailDelete = false;
        await fixture.CreateReconciliationService(new FakeQueue(QueueDispatchResult.Success()))
            .RunOnceAsync();

        Assert.DoesNotContain(fixture.StorageKey, fixture.Storage.PendingCleanup);
        Assert.DoesNotContain(fixture.StorageKey, fixture.Storage.Quarantine.Keys);
    }

    [Fact]
    public async Task Reconciliation_releases_expired_lease_and_requeues_job()
    {
        await using var fixture = await ScanFixture.CreateAsync();
        fixture.Job.State = ScanJobState.Scanning;
        fixture.Job.AttemptCount = 1;
        fixture.Job.LeaseExpiry = DateTime.UtcNow.AddMinutes(-1);
        fixture.Outbox.DispatchState = OutboxDispatchState.Dispatched;
        fixture.Outbox.DispatchedAt = DateTime.UtcNow.AddMinutes(-2);
        await fixture.Context.SaveChangesAsync();
        var queue = new FakeQueue(QueueDispatchResult.Success());

        await fixture.CreateReconciliationService(queue).RunOnceAsync();

        Assert.Equal(ScanJobState.Pending, fixture.Job.State);
        Assert.Null(fixture.Job.LeaseExpiry);
        Assert.Equal(OutboxDispatchState.Dispatched, fixture.Outbox.DispatchState);
        Assert.Equal([fixture.Job.ExternalJobToken], queue.Messages);
    }

    [Fact]
    public async Task Reconciliation_replays_old_dispatched_message_for_pending_job()
    {
        await using var fixture = await ScanFixture.CreateAsync();
        fixture.Outbox.DispatchState = OutboxDispatchState.Dispatched;
        fixture.Outbox.DispatchedAt = DateTime.UtcNow.AddHours(-1);
        await fixture.Context.SaveChangesAsync();
        var queue = new FakeQueue(QueueDispatchResult.Success());

        await fixture.CreateReconciliationService(queue).RunOnceAsync();

        Assert.Equal(OutboxDispatchState.Dispatched, fixture.Outbox.DispatchState);
        Assert.Equal([fixture.Job.ExternalJobToken], queue.Messages);
    }

    private static ClamAvScanner CreateScanner(
        int port,
        int scanTimeoutMilliseconds = 2000,
        int maximumSignatureAgeHours = 24)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["ClamAv:Host"] = IPAddress.Loopback.ToString(),
                ["ClamAv:Port"] = port.ToString(CultureInfo.InvariantCulture),
                ["ClamAv:ScanTimeoutMilliseconds"] = scanTimeoutMilliseconds.ToString(CultureInfo.InvariantCulture),
                ["ClamAv:ReadinessTimeoutMilliseconds"] = "500",
                ["ClamAv:MaximumSignatureAgeHours"] = maximumSignatureAgeHours.ToString(CultureInfo.InvariantCulture),
                ["ClamAv:MaximumFileSizeBytes"] = "26214400"
            }).Build();
        return new ClamAvScanner(configuration);
    }

    private sealed class FakeQueue(params QueueDispatchResult[] results) : IScanQueue
    {
        private readonly Queue<QueueDispatchResult> _results = new(results);
        public List<string> Messages { get; } = [];

        public Task<QueueDispatchResult> EnqueueAsync(
            string opaqueJobId,
            CancellationToken cancellationToken = default)
        {
            Messages.Add(opaqueJobId);
            return Task.FromResult(_results.Dequeue());
        }

        public Task<bool> IsReadyAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

        private sealed class ScanFixture : IAsyncDisposable
        {
            private readonly SqliteConnection _connection;
            private readonly int _maximumAttempts;
            private readonly List<ServiceProvider> _serviceProviders = [];
            public ApplicationDbContext Context { get; }
            public Document Document { get; }
            public ScanJob Job { get; }
            public OutboxMessage Outbox { get; }
            public TestStorage Storage { get; } = new();
            public string StorageKey { get; }

            private ScanFixture(
                SqliteConnection connection,
                ApplicationDbContext context,
                Document document,
                ScanJob job,
                OutboxMessage outbox,
                string storageKey,
                int maximumAttempts)
            {
                _connection = connection;
                Context = context;
                Document = document;
                Job = job;
                Outbox = outbox;
                StorageKey = storageKey;
                _maximumAttempts = maximumAttempts;
            }

            public static async Task<ScanFixture> CreateAsync(int maximumAttempts = 5)
            {
                var connection = new SqliteConnection("Data Source=:memory:");
                await connection.OpenAsync();
                var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
                var context = new ApplicationDbContext(options);
                await context.Database.EnsureCreatedAsync();
                var storageKey = Guid.NewGuid().ToString("N");
                var candidateId = Guid.NewGuid();
                var document = new Document
                {
                    OwnerId = 1,
                    Title = "Pending scan",
                    Category = "Other",
                    OriginalFileName = "pending.pdf",
                    ContentType = "application/pdf",
                    FileSize = 10,
                    StorageKey = storageKey,
                    CurrentVersionId = Guid.Empty,
                    PendingVersionId = candidateId,
                    PendingStorageKey = storageKey,
                    PendingOriginalFileName = "pending.pdf",
                    PendingContentType = "application/pdf",
                    PendingFileSize = 10,
                    State = DocumentState.PendingScan
                };
                var job = new ScanJob
                {
                    Document = document,
                    CandidateVersionId = candidateId,
                    QuarantineKey = storageKey,
                    ExternalJobToken = Guid.NewGuid().ToString("N"),
                    State = ScanJobState.Pending
                };
                var outbox = new OutboxMessage { ScanJob = job };
                context.OutboxMessages.Add(outbox);
                await context.SaveChangesAsync();
                var fixture = new ScanFixture(
                    connection, context, document, job, outbox, storageKey, maximumAttempts);
                fixture.Storage.Quarantine[storageKey] = "test bytes"u8.ToArray();
                return fixture;
            }

            public ScanJobProcessor CreateProcessor(MalwareScanResult result) =>
                new(
                    Context,
                    Storage,
                    new FixedScanner(result),
                    new ConfigurationBuilder().AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["DocumentScanQueue:MaximumAttempts"] = _maximumAttempts.ToString(CultureInfo.InvariantCulture),
                            ["DocumentScanQueue:LeaseDurationSeconds"] = "30"
                        }).Build());

            public ScanReconciliationService CreateReconciliationService(FakeQueue queue)
            {
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["DocumentScanQueue:MaximumAttempts"] = _maximumAttempts.ToString(CultureInfo.InvariantCulture),
                        ["DocumentScanQueue:LostMessageAgeSeconds"] = "30"
                    }).Build();
                var services = new ServiceCollection();
                services.AddSingleton(Context);
                services.AddSingleton<IDocumentStorage>(Storage);
                services.AddSingleton<IScanQueue>(queue);
                services.AddSingleton<IConfiguration>(configuration);
                services.AddSingleton<IDocumentAuthorizationService>(new DocumentAuthorizationService(Context));
                services.AddSingleton<DocumentDeletionService>();
                services.AddSingleton<ScanOutboxDispatcher>();
                services.AddSingleton(CreateProcessor(MalwareScanResult.Error("test_error")));
                var provider = services.BuildServiceProvider();
                _serviceProviders.Add(provider);
                return new ScanReconciliationService(
                    provider.GetRequiredService<IServiceScopeFactory>(),
                    configuration,
                    NullLogger<ScanReconciliationService>.Instance);
            }

            public async ValueTask DisposeAsync()
            {
                foreach (var provider in _serviceProviders)
                {
                    await provider.DisposeAsync();
                }

                await Context.DisposeAsync();
                await _connection.DisposeAsync();
            }
        }

        private sealed class FixedScanner(MalwareScanResult result) : IMalwareScanner
        {
            public Task<ScannerReadiness> CheckReadinessAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult(ScannerReadiness.Ready());

            public Task<MalwareScanResult> ScanAsync(Stream content, CancellationToken cancellationToken = default) =>
                Task.FromResult(result);
        }

        private sealed class TestStorage : IDocumentStorage
        {
            public Dictionary<string, byte[]> Quarantine { get; } = [];
            public Dictionary<string, byte[]> Published { get; } = [];
            public List<string> PendingCleanup { get; } = [];
            public bool FailAfterPublishOnce { get; set; }
            public bool FailDelete { get; set; }

            public Task<DocumentStorageWriteResult> StoreQuarantineAsync(
                Stream content,
                long maximumBytes,
                CancellationToken cancellationToken = default) =>
                throw new NotImplementedException();

            public Task<Stream?> OpenQuarantineReadAsync(string storageKey, CancellationToken cancellationToken = default) =>
                Task.FromResult<Stream?>(Quarantine.TryGetValue(storageKey, out var bytes) ? new MemoryStream(bytes) : null);

            public Task<DocumentStorageOperationResult> PublishAsync(string storageKey, CancellationToken cancellationToken = default)
            {
                if (!Quarantine.Remove(storageKey, out var bytes))
                {
                    return Task.FromResult(Published.ContainsKey(storageKey)
                        ? DocumentStorageOperationResult.Success()
                        : DocumentStorageOperationResult.Failure("missing"));
                }

                Published[storageKey] = bytes;
                if (FailAfterPublishOnce)
                {
                    FailAfterPublishOnce = false;
                    return Task.FromResult(DocumentStorageOperationResult.Failure("simulated_interruption"));
                }

                return Task.FromResult(DocumentStorageOperationResult.Success());
            }

            public Task<Stream?> OpenPublishedReadAsync(string storageKey, CancellationToken cancellationToken = default) =>
                Task.FromResult<Stream?>(Published.TryGetValue(storageKey, out var bytes) ? new MemoryStream(bytes) : null);

            public Task<DocumentStorageOperationResult> DeleteAsync(string storageKey, CancellationToken cancellationToken = default)
            {
                if (FailDelete)
                {
                    return Task.FromResult(DocumentStorageOperationResult.Failure("simulated_cleanup_failure"));
                }

                Quarantine.Remove(storageKey);
                Published.Remove(storageKey);
                PendingCleanup.Remove(storageKey);
                return Task.FromResult(DocumentStorageOperationResult.Success());
            }

            public Task<DocumentStorageOperationResult> MarkCleanupPendingAsync(string storageKey, CancellationToken cancellationToken = default)
            {
                PendingCleanup.Add(storageKey);
                return Task.FromResult(DocumentStorageOperationResult.Success());
            }

            public Task<IReadOnlyList<string>> GetPendingCleanupKeysAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<string>>(PendingCleanup);

        }

    private sealed class FakeClamServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        public int Port { get; }
        public Task Completion { get; }

        private FakeClamServer(TcpListener listener, Task completion)
        {
            _listener = listener;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Completion = completion;
        }

        public static async Task<FakeClamServer> StartAsync(
            string scanReply,
            bool delayReply = false,
            DateTime? signatureDate = null,
            string? signatureReply = null)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var completion = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                while (true)
                {
                    var command = await ReadNulTerminatedAsync(stream);
                    if (command == "zPING")
                    {
                        await stream.WriteAsync("PONG\0"u8.ToArray());
                        return;
                    }

                    if (command == "zVERSION")
                    {
                        if (signatureReply is not null)
                        {
                            await stream.WriteAsync(Encoding.ASCII.GetBytes($"{signatureReply}\0"));
                            return;
                        }

                        var date = (signatureDate ?? DateTime.UtcNow)
                            .ToString("ddd MMM d HH:mm:ss yyyy", CultureInfo.InvariantCulture);
                        var version = Encoding.ASCII.GetBytes($"ClamAV 1.0/12345/{date}\0");
                        await stream.WriteAsync(version);
                        return;
                    }

                    if (command != "zINSTREAM")
                    {
                        throw new InvalidDataException($"Unexpected scanner command {command}.");
                    }

                    while (true)
                    {
                        var lengthBytes = new byte[sizeof(int)];
                        await stream.ReadExactlyAsync(lengthBytes);
                        var length = BinaryPrimitives.ReadInt32BigEndian(lengthBytes);
                        if (length == 0)
                        {
                            break;
                        }

                        var discardBuffer = new byte[length];
                        await stream.ReadExactlyAsync(discardBuffer);
                    }

                    if (delayReply)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1));
                    }

                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"{scanReply}\0"));
                    return;
                }
            });

            await Task.Yield();
            return new FakeClamServer(listener, completion);
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            try
            {
                await Completion.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception) when (Completion.IsFaulted || Completion.IsCanceled)
            {
            }
            catch (TimeoutException)
            {
            }
        }

        private static async Task<string> ReadNulTerminatedAsync(NetworkStream stream)
        {
            var bytes = new List<byte>();
            var value = new byte[1];
            while (true)
            {
                await stream.ReadExactlyAsync(value);
                if (value[0] == 0)
                {
                    return Encoding.ASCII.GetString(bytes.ToArray());
                }

                bytes.Add(value[0]);
                if (bytes.Count > 64)
                {
                    throw new InvalidDataException("Scanner command exceeded the test limit.");
                }
            }
        }
    }
}
