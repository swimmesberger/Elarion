using Elarion.Abstractions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Elarion.Tests.Queues;

/// <summary>One key of a queue waits while the others go on (ADR-0314).</summary>
[Trait("Category", "Integration")]
public sealed class QueueKeyHoldTests(QueueFixture fixture) : IClassFixture<QueueFixture> {
    private const string Keyed = "tests.keyed";
    private const string LayerName = "layer.calls";
    private static readonly Guid Away = Guid.CreateVersion7();
    private static readonly Guid Here = Guid.CreateVersion7();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Adr0314_NoMessageOfAHeldKeyBegins_WhetherItWaitedOrIsSentLater_AndTheOthersGoOn() {
        await using var test = await fixture.StartAsync(start: false);
        await test.SendAsync(new KeyedMessage("t", 1, Away));
        await test.SendAsync(new KeyedMessage("t", 2, Here));
        await HoldAsync(test, Away, TimeSpan.FromHours(1), "It does not answer.");
        await test.SendAsync(new KeyedMessage("t", 3, Away));

        await test.StartWorkerAsync();
        await test.WaitAsync(async () => await test.CountAsync("waiting", "running") == 2);
        // Several polls find nothing they may start.
        await Task.Delay(300, Ct);

        Assert.Equal([2], Numbers(test));
        Assert.Equal(0, await test.Host.ScalarAsync<long>("SELECT sum(attempt) + count(postponed_count) FROM elarion_queue_messages"));
        await using var scope = test.Host.CreateScope();
        var control = scope.Get<IQueueControl>();
        var info = await ReadAsync(control);
        Assert.Equal((2, 1), (info.Waiting, info.HeldKeys));
        var held = Assert.Single(await control.FindHeldKeysAsync(Keyed, [Away, Here], Ct));
        Assert.Equal((Away, "It does not answer."), (held.Key, held.Reason));
        Assert.True(held.Until > DateTimeOffset.UtcNow.AddMinutes(50));

        Assert.True(await control.ResumeKeyAsync(Keyed, Away, Ct));
        Assert.False(await control.ResumeKeyAsync(Keyed, Away, Ct));
        await test.EmptyAsync();
        Assert.Equal([1, 2, 3], Numbers(test).Order());
    }

    [Fact]
    public async Task Adr0314_AHoldEndsByItself_ALongerOneStays_AndTheUpkeepForgetsWhatIsOver() {
        await using var test = await fixture.StartAsync(start: false);
        await HoldAsync(test, Away, TimeSpan.FromHours(1), "long");
        await HoldAsync(test, Away, TimeSpan.FromMinutes(1), "short");
        await HoldAsync(test, Here, TimeSpan.FromMilliseconds(400), "soon over");
        await test.SendAsync(new KeyedMessage("t", 1, Here));

        await test.StartWorkerAsync();
        await test.EmptyAsync();

        Assert.Equal([1], Numbers(test));
        await using var scope = test.Host.CreateScope();
        Assert.Equal("long", Assert.Single(await scope.Get<IQueueControl>().FindHeldKeysAsync(Keyed, [Away, Here], Ct)).Reason);
        Assert.Equal(1, (await ReadAsync(scope.Get<IQueueControl>())).HeldKeys);
        await test.StopWorkerAsync();
        var worker = await WorkerAsync(test);
        Assert.Equal((1, 0), (await worker.ForgetHoldsAsync(), await worker.ForgetHoldsAsync()));
        Assert.Equal(1, await test.Host.ScalarAsync<long>("SELECT count(*) FROM elarion_queue_keys"));
    }

    [Fact]
    public async Task Adr0314_AHoldBelongsToTheTransactionOfItsCaller() {
        await using var test = await fixture.StartAsync(start: false);
        await using (var scope = test.Host.CreateScope()) {
            await using var undone = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.Get<IQueueControl>().HoldKeyAsync(Keyed, Away, DateTimeOffset.UtcNow.AddHours(1), ct: Ct);
        }

        await using var after = test.Host.CreateScope();
        Assert.Empty(await after.Get<IQueueControl>().FindHeldKeysAsync(Keyed, [Away], Ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Adr0314_ALayerHoldsItsKey_InTheTransactionThatStoresItsFailure(bool inOrder) {
        var calls = 0;
        await using var test = await fixture.StartAsync(services: services => services.AddSingleton(new QueueHandlerDescriptor {
            Name = LayerName, ExclusiveKeys = !inOrder, InOrder = inOrder, RetryDelay = static _ => TimeSpan.Zero,
            OpenAsync = static (_, messages, _) => new ValueTask<object>(messages[0]),
            DispatchAsync = (_, request, _) => {
                Interlocked.Increment(ref calls);
                return new ValueTask<AppError?>(((StoredMessage)request).Key == "away" ? AppError.Internal("No answer.") : null);
            },
            WaitsAgainAsync = static (services, wait, ct) => services.GetRequiredService<IQueueControl>()
                .HoldKeyAsync(wait.Queue, "away", DateTimeOffset.UtcNow.AddHours(1), wait.Error.Message, ct)
        }));
        await using (var scope = test.Host.CreateScope())
            await scope.Get<IQueueStore>().EnqueueManyAsync([
                .. Enumerable.Range(0, 5).Select(_ => Message("away")), Message("here")
            ], Ct);

        await test.WaitAsync(async () => await test.CountAsync("waiting", "blocked", "running") == 5 && Volatile.Read(ref calls) == 2);
        await Task.Delay(300, Ct);

        // One call per rest, however much waits: the retry is due at once and does not begin either.
        Assert.Equal(2, Volatile.Read(ref calls));
        Assert.Equal(1, await test.Host.ScalarAsync<long>("SELECT sum(attempt) FROM elarion_queue_messages"));
        await using var read = test.Host.CreateScope();
        Assert.Equal("No answer.", Assert.Single(await read.Get<IQueueControl>().FindHeldKeysAsync(LayerName, ["away"], Ct)).Reason);

        StoredMessage Message(string key) => new() { Id = Guid.CreateVersion7(), Name = LayerName, Body = "{}", Key = key, InOrder = inOrder };
    }

    [Fact]
    public async Task Adr0314_AMessageOfAHeldKey_StillExpires() {
        await using var test = await fixture.StartAsync(start: false);
        await using (var scope = test.Host.CreateScope()) {
            await scope.Get<IQueue<KeyedMessage>>().EnqueueAsync(new KeyedMessage("t", 1, Away),
                new EnqueueOptions { ExpiresAt = DateTimeOffset.UtcNow.AddMilliseconds(200) }, Ct);
        }

        await HoldAsync(test, Away, TimeSpan.FromHours(1));
        await Task.Delay(300, Ct);

        Assert.Equal(1, await (await WorkerAsync(test)).EndOverAsync());
        Assert.Empty(Numbers(test));
        Assert.Equal(0, await test.Host.ScalarAsync<long>($"SELECT count(*) FROM elarion_queue_messages WHERE name = '{Keyed}'"));
    }

    [Fact]
    public async Task Adr0314_AKeyIsHeldForItsTenantOnly() {
        await using var test = await fixture.StartAsync(start: false, services: QueueTenantTests.AddTenants);
        foreach (var (tenant, number) in new[] { ("acme", 1), ("globex", 2) }) {
            await using var scope = test.Host.CreateScope();
            using var entered = scope.Get<ITenantContext>().Scope(tenant);
            await scope.Get<IQueue<KeyedMessage>>().EnqueueAsync(new KeyedMessage("t", number, Away), Ct);
            if (tenant == "acme")
                await scope.Get<IQueueControl>().HoldKeyAsync(Keyed, Away, DateTimeOffset.UtcNow.AddHours(1), ct: Ct);
            Assert.Equal(tenant == "acme" ? 1 : 0, (await scope.Get<IQueueControl>().FindHeldKeysAsync(Keyed, [Away], Ct)).Count);
        }

        await test.StartWorkerAsync();
        await test.WaitAsync(async () => await test.CountAsync("waiting", "running") == 1);
        await Task.Delay(200, Ct);
        Assert.Equal([2], Numbers(test));
    }

    [Fact]
    public async Task Adr0314_AQueueWithoutKeys_RefusesAHoldOfOne() {
        await using var test = await fixture.StartAsync(start: false);
        await using var scope = test.Host.CreateScope();
        var control = scope.Get<IQueueControl>();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await control.HoldKeyAsync("tests.single", "k", DateTimeOffset.UtcNow.AddHours(1), ct: Ct));
        Assert.Contains("HoldAsync", refused.Message);
        // Another node may consume a queue this one does not know.
        await control.HoldKeyAsync("elsewhere", "k", DateTimeOffset.UtcNow.AddHours(1), ct: Ct);
        Assert.Equal(1, (await control.ListAsync(Ct)).Single(static queue => queue.Queue == "elsewhere").HeldKeys);
    }

    private static IEnumerable<int> Numbers(QueueTestHost test) {
        return test.Script.Calls.SelectMany(static call => call.Numbers);
    }

    private static async Task HoldAsync(QueueTestHost test, MessageKey key, TimeSpan time, string? reason = null) {
        await using var scope = test.Host.CreateScope();
        await scope.Get<IQueueControl>().HoldKeyAsync(Keyed, key, DateTimeOffset.UtcNow + time, reason, Ct);
    }

    private static async Task<QueueInfo> ReadAsync(IQueueControl control) {
        return (await control.ListAsync(Ct)).Single(static queue => queue.Queue == Keyed);
    }

    // One whose loops do not run: a test calls its rounds.
    private static async Task<QueueStoreWorker> WorkerAsync(QueueTestHost test) {
        var services = test.Host.Services;
        await using var scope = test.Host.CreateScope();
        return new QueueStoreWorker("", services.GetRequiredService<IServiceScopeFactory>(),
            await services.GetRequiredService<QueueDatabase>().DialectAsync(scope.Session, Ct), QueueTables.Default,
            services.GetRequiredService<QueueCatalog>(), services.GetRequiredService<IOptionsMonitor<QueuesOptions>>(), TimeProvider.System,
            services.GetRequiredService<QueueHints>(), NullLogger.Instance, []);
    }
}
