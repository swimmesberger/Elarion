using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Queues;
using Elarion.Journals;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Events;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Messaging;

/// <summary>The durable events of the module <c>EventTests</c> on whatever database the host has (spec 0127).</summary>
public static class EventSetup {
    public static void Add(IServiceCollection services) {
        services.AddSingleton<EventScript>();
        EventTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        services.AddElarionQueues(configure: static options => {
            options.PollingInterval = TimeSpan.FromMilliseconds(50);
            options.RetryDelay = static _ => TimeSpan.Zero;
            options.ShutdownGrace = TimeSpan.FromMilliseconds(200);
        });
        services.AddElarionJournals(configure: static options => {
            options.PollingInterval = TimeSpan.FromMilliseconds(50);
            options.LeaseDuration = TimeSpan.FromSeconds(10);
            options.RetryDelay = static _ => TimeSpan.FromMilliseconds(20);
            options.ShutdownGrace = TimeSpan.FromMilliseconds(200);
        });
        services.AddElarionDurableEvents();
    }

    /// <summary>Changes the composed consumer <paramref name="name"/>, or leaves it out as an older build would.</summary>
    public static void Change(IServiceCollection services, string name, Func<EventSubscriptionDescriptor, EventSubscriptionDescriptor?> change) {
        var found = services.Single(service => service.ImplementationInstance is EventSubscriptionDescriptor subscription && subscription.Name == name);
        services.Remove(found);
        if (change((EventSubscriptionDescriptor)found.ImplementationInstance!) is { } changed) services.AddSingleton(changed);
    }
}

public interface IEventFixture {
    Task<EventNode> StartAsync(StoreHost kind = StoreHost.Sql, bool start = true, Action<IServiceCollection>? services = null);

    /// <summary>Another node on the same database.</summary>
    Task<EventNode> JoinAsync(EventNode node, bool start = true, Action<IServiceCollection>? services = null);
}

public sealed class PostgreSqlEventFixture : PostgreSqlStoreFixture, IEventFixture {
    protected override void AddStore(IServiceCollection services) {
        EventSetup.Add(services);
    }

    public async Task<EventNode> StartAsync(StoreHost kind, bool start, Action<IServiceCollection>? services) {
        var host = await CreateHostAsync(kind, services);
        return await new EventNode(StoreHostView.Of(host), host).BeginAsync(start);
    }

    public Task<EventNode> JoinAsync(EventNode node, bool start, Action<IServiceCollection>? services) {
        var peer = CreatePeer((StoreTestHost)node.Owner, services);
        return new EventNode(StoreHostView.Of(peer), peer).BeginAsync(start);
    }
}

public sealed class SqliteEventFixture : SqliteStoreFixture, IEventFixture {
    protected override void AddStore(IServiceCollection services) {
        EventSetup.Add(services);
    }

    public async Task<EventNode> StartAsync(StoreHost kind, bool start, Action<IServiceCollection>? services) {
        var host = await CreateHostAsync(kind, services);
        return await new EventNode(StoreHostView.Of(host), host).BeginAsync(start);
    }

    public Task<EventNode> JoinAsync(EventNode node, bool start, Action<IServiceCollection>? services) {
        var peer = CreatePeer((SqliteStoreTestHost)node.Owner, services);
        return new EventNode(StoreHostView.Of(peer), peer).BeginAsync(start);
    }
}

/// <summary>A node whose workers a test starts and stops.</summary>
public sealed class EventNode(StoreHostView host, IAsyncDisposable owner) : IAsyncDisposable {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private bool _started;

    public StoreHostView Host => host;
    public IAsyncDisposable Owner => owner;
    public EventScript Script => host.Services.GetRequiredService<EventScript>();
    internal QueueWorker Queues => host.Services.GetRequiredService<QueueWorker>();
    private JournalWorker Journals => host.Services.GetRequiredService<JournalWorker>();

    internal async Task<EventNode> BeginAsync(bool start) {
        if (start) await StartAsync();
        return this;
    }

    public async Task StartAsync() {
        await Queues.StartAsync(Ct);
        await Journals.StartAsync(Ct);
        _started = true;
    }

    public async Task StopAsync() {
        if (!_started) return;

        _started = false;
        await Journals.StopAsync(CancellationToken.None);
        await Queues.StopAsync(CancellationToken.None);
    }

    public async Task PublishAsync<TEvent>(TEvent @event) where TEvent : IIntegrationEvent {
        await using var scope = host.CreateScope();
        await scope.Get<IIntegrationEventBus>().PublishAsync(@event, Ct);
    }

    /// <summary>The deliveries that wait, run or are dead; one that is done is gone.</summary>
    public async Task<IReadOnlyList<MessageInfo>> DeliveriesAsync() {
        await using var scope = host.CreateScope();
        return await scope.Get<IQueueStore>().ListAsync(new MessageFilter { NamePrefix = "event:" }, Ct);
    }

    public async Task<MessageInfo> DeliveryAsync(string consumer, Func<MessageInfo, bool> until) {
        MessageInfo? found = null;
        await WaitAsync(async () => (found = (await DeliveriesAsync()).SingleOrDefault(info => info.Name == "event:" + consumer)) is not null && until(found));
        return found!;
    }

    /// <summary>Until every published event was sent on and no delivery waits or runs.</summary>
    public Task DoneAsync() {
        return WaitAsync(async () => {
            if (!await SentOnAsync()) return false;

            await using var scope = host.CreateScope();
            return (await scope.Get<IJournalControl>().ListAsync(Ct)).All(static info => info.Waiting == 0)
                   && (await DeliveriesAsync()).All(static info => info.State == MessageState.Dead);
        });
    }

    /// <summary>Whether every consumer has read every published event, each at its own pace, so that all deliveries exist or have ended.</summary>
    public async Task<bool> SentOnAsync() {
        if (await ValueAsync<long>(new SqlStatement($"SELECT count(*) FROM elarion_journal_inbox")) > 0) return false;

        await using var scope = host.CreateScope();
        return (await scope.Get<IJournalControl>().ListAsync(Ct)).All(static info => info.Behind == 0);
    }

    public async Task WaitAsync(Func<Task<bool>> condition) {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        while (!await condition()) {
            await Task.WhenAny(Task.Delay(20, limit.Token));
            if (!limit.IsCancellationRequested) continue;

            await using var scope = host.CreateScope();
            var consumers = await scope.Get<IJournalControl>().ListAsync(CancellationToken.None);
            Assert.Fail($"Not reached in a minute. {string.Join(Environment.NewLine, [.. consumers, .. await DeliveriesAsync()])}");
        }
    }

    public async Task<T> ValueAsync<T>(SqlStatement sql) {
        await using var scope = host.CreateScope();
        return await scope.Session.QueryValueAsync<T>(sql, Ct);
    }

    /// <summary>The worker dies: what the open transactions commit still counts, and it writes no end.</summary>
    public void Crash() {
        Queues.Crash();
        Journals.Crash();
    }

    public async ValueTask DisposeAsync() {
        await StopAsync();
        await owner.DisposeAsync();
    }
}
