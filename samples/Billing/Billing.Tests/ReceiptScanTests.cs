using System.Collections.Concurrent;
using AwesomeAssertions;
using Billing.Application.Domain;
using Billing.Application.Modules.Clients.Handlers;
using Billing.Application.Modules.Invoicing.Receipts;
using Billing.Application.Modules.Invoicing.Services;
using Elarion.Abstractions;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Billing.Tests;

/// <summary>
/// Receipt scans wait in a queue chosen by the client's tier when the receipt is uploaded (<see cref="UploadReceipt"/>),
/// and the host serves the premium queue first. Against real PostgreSQL; the tests skip without a container runtime.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ReceiptScanTests(BillingHost host) : IClassFixture<BillingHost> {
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheTierAtUpload_ChoosesTheQueue_AndAChangeOfTierMovesNoWaitingScan() {
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(BillingHost.Admin, Ct);
        var db = scope.GetRequiredService<ISqlSession>();
        var now = DateTimeOffset.UtcNow;
        var free = await TestData.InsertClientAsync(db, "C-000001", ClientTier.Free, now, Ct);
        var premium = await TestData.InsertClientAsync(db, "C-000002", ClientTier.Premium, now, Ct);

        var freeScan = await UploadAsync(scope, free, "free.jpg");
        var premiumScan = await UploadAsync(scope, premium, "premium.jpg");
        await scope.SendAsync<SetClientTier.Command, SetClientTier.Response>(
            new SetClientTier.Command(free, ClientTier.Premium), Ct);

        var scans = await scope.Jobs.EnqueuedAsync<ScanReceipt.Command>(Ct);
        scans.Single(s => s.Id == freeScan).Info.Queue.Should().Be(ScanReceipt.StandardQueue, "it was enqueued while the client was free");
        scans.Single(s => s.Id == premiumScan).Info.Queue.Should().Be(ScanReceipt.PremiumQueue);
    }

    [Fact]
    public async Task APremiumClientsScan_StartsBeforeAFreeClientsScan_ThatWaitedLonger() {
        host.SkipWhenUnavailable();
        await host.ResetAsync(Ct);
        await host.RunInScopeAsync(async (services, ct) => {
            var db = services.GetRequiredService<ISqlSession>();
            var now = DateTimeOffset.UtcNow;
            var free = await TestData.InsertClientAsync(db, "C-000001", ClientTier.Free, now, ct);
            var premium = await TestData.InsertClientAsync(db, "C-000002", ClientTier.Premium, now, ct);
            var handlers = services.GetRequiredService<IHandlerSender>();
            await handlers.SendAsync<UploadReceipt.Command, UploadReceipt.Response>(Receipt(free, "free.jpg"), ct);
            await handlers.SendAsync<UploadReceipt.Command, UploadReceipt.Response>(Receipt(premium, "premium.jpg"), ct);
        }, BillingHost.Admin, Ct);

        // A node with one place: whichever scan it claims first runs alone.
        var reader = new RecordingReceiptReader();
        await using var node = host.CreateHost(runWorker: true,
            services => services.AddSingleton<IReceiptReader>(reader),
            new Dictionary<string, string> { ["Elarion:Jobs:MaxConcurrentJobs"] = "1" });
        _ = node.Services; // starts the host and its worker
        await reader.WaitForAsync(2, WaitTimeout, Ct);

        reader.Read.Should().Equal("premium.jpg", "free.jpg");
    }

    private static async Task<Guid> UploadAsync(Elarion.Testing.Sql.ElarionTestScope scope, Guid client, string fileName) {
        var uploaded = await scope.SendAsync<UploadReceipt.Command, UploadReceipt.Response>(Receipt(client, fileName), Ct);
        uploaded.IsSuccess.Should().BeTrue();
        return uploaded.Value.ScanJobId;
    }

    private static UploadReceipt.Command Receipt(Guid client, string fileName) {
        return new UploadReceipt.Command { ClientId = client, FileName = fileName, Content = [0x25, 0x50, 0x44, 0x46] };
    }

    private sealed class RecordingReceiptReader : IReceiptReader {
        private readonly ConcurrentQueue<string> _read = new();

        public IReadOnlyList<string> Read => [.. _read];

        public Task<ReceiptText> ReadAsync(string fileName, ReadOnlyMemory<byte> content, CancellationToken ct) {
            _read.Enqueue(fileName);
            return Task.FromResult(new ReceiptText { Merchant = "Test", TotalCents = 100 });
        }

        public async Task WaitForAsync(int count, TimeSpan timeout, CancellationToken ct) {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);
            while (_read.Count < count) await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token);
        }
    }
}
