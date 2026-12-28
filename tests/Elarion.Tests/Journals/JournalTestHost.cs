using Elarion.Abstractions;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Pipeline;
using Elarion.Journals;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Elarion.Tests.Journals;

/// <summary>The test module's journals on whatever database the host has.</summary>
public static class JournalSetup {
    public static void Add(IServiceCollection services) {
        services.AddSingleton<JournalScript>();
        JournalTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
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
    }
}

public sealed class JournalFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        JournalSetup.Add(services);
    }

    public async Task<JournalNode> StartAsync(StoreHost kind = StoreHost.Sql, bool start = true, Action<IServiceCollection>? services = null) {
        var host = await CreateHostAsync(kind, services);
        var node = new JournalNode(StoreHostView.Of(host), host);
        if (start) await node.StartAsync();
        return node;
    }

    /// <summary>Another node on the same database.</summary>
    public async Task<JournalNode> JoinAsync(JournalNode node, bool start = true, Action<IServiceCollection>? services = null) {
        var peer = CreatePeer((StoreTestHost)node.Owner, services);
        var joined = new JournalNode(StoreHostView.Of(peer), peer);
        if (start) await joined.StartAsync();
        return joined;
    }
}

public sealed class JournalSqliteFixture : SqliteStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        JournalSetup.Add(services);
    }

    public async Task<JournalNode> StartAsync(bool start = true, Action<IServiceCollection>? services = null) {
        var host = await CreateHostAsync(StoreHost.Sql, services);
        var node = new JournalNode(StoreHostView.Of(host), host);
        if (start) await node.StartAsync();
        return node;
    }

    /// <summary>Another node on the same database file, not started.</summary>
    public JournalNode Join(JournalNode node, Action<IServiceCollection>? services = null) {
        var peer = CreatePeer((SqliteStoreTestHost)node.Owner, services);
        return new JournalNode(StoreHostView.Of(peer), peer);
    }
}

/// <summary>A node with the test module's journals, whose workers a test starts and stops.</summary>
public sealed class JournalNode(StoreHostView host, IAsyncDisposable owner) : IAsyncDisposable {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private bool _started;

    public StoreHostView Host => host;
    public IAsyncDisposable Owner => owner;
    public JournalScript Script => host.Services.GetRequiredService<JournalScript>();
    public JournalsOptions Options => host.Services.GetRequiredService<IOptionsMonitor<JournalsOptions>>().CurrentValue;
    internal JournalWorker Worker => host.Services.GetRequiredService<JournalWorker>();
    private QueueWorker Queues => host.Services.GetRequiredService<QueueWorker>();

    public async Task StartAsync() {
        await Queues.StartAsync(Ct);
        await Worker.StartAsync(Ct);
        _started = true;
    }

    public async Task StopAsync() {
        if (!_started) return;

        _started = false;
        await Worker.StopAsync(CancellationToken.None);
        await Queues.StopAsync(CancellationToken.None);
    }

    public async Task AppendAsync(params OrderEntry[] entries) {
        await using var scope = host.CreateScope();
        if (entries.Length == 1) await scope.Get<IJournal<OrderEntry>>().AppendAsync(entries[0], Ct);
        else await scope.Get<IJournal<OrderEntry>>().AppendManyAsync(entries, Ct);
    }

    public static OrderEntry[] Paid(string order, int count, int first = 1) {
        return [.. Enumerable.Range(first, count).Select(number => new OrderPaid(order, number))];
    }

    /// <summary>The numbers a consumer got of a key, in the order of the calls.</summary>
    public IReadOnlyList<int> Got(string consumer, string? key = null) {
        return [
            .. Script.Calls.Where(call => call.Consumer == consumer)
                .SelectMany(call => call.Numbers.Where((_, index) => key is null || call.Keys[index] == key))
        ];
    }

    public async Task<JournalConsumerInfo> InfoAsync(string consumer) {
        await using var scope = host.CreateScope();
        return (await scope.Get<IJournalControl>().ListAsync(Ct)).Single(info => info.Name == consumer);
    }

    public async Task ControlAsync(Func<IJournalControl, ValueTask<bool>> act) {
        await using var scope = host.CreateScope();
        Assert.True(await act(scope.Get<IJournalControl>()));
    }

    /// <summary>Until the consumers read everything and their private queues hold nothing but dead entries.</summary>
    public Task DoneAsync(params string[] consumers) {
        return WaitAsync(async () => {
            // The inbox first: what waits there has no number, so no consumer is behind it.
            if (await ValueAsync<long>(new SqlStatement($"SELECT count(*) FROM elarion_journal_inbox")) > 0) return false;

            foreach (var consumer in consumers)
                if (await InfoAsync(consumer) is not { Behind: 0, Waiting: 0 }) return false;

            return true;
        });
    }

    /// <remarks>What was appended has no number until the worker looks, so a condition on the distance names the end too.</remarks>
    public async Task WaitAsync(Func<Task<bool>> condition) {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        while (!await condition()) {
            await Task.WhenAny(Task.Delay(20, limit.Token));
            if (limit.IsCancellationRequested) Assert.Fail($"Not reached in a minute. {await StateAsync()}");
        }
    }

    // What the store says, for a wait that did not end.
    private async Task<string> StateAsync() {
        await using var scope = host.CreateScope();
        var consumers = await scope.Get<IJournalControl>().ListAsync(CancellationToken.None);
        var slices = await scope.Session.QueryValueAsync<string>(
            $"""
             SELECT string_agg(consumer || '/' || slice || ' at ' || position || ' v' || version || ' of ' || coalesce(CAST(worker_id AS text), 'nobody')
                 || ' trying ' || coalesce(CAST(trying AS text), '-') || ' failed ' || CAST(has_failed AS text) || ' held ' || coalesce(CAST(held_until AS text), '-'), '; ')
             FROM elarion_journal_slices
             """, CancellationToken.None);
        var journals = await scope.Session.QueryValueAsync<string>(
            $"SELECT string_agg(name || ' ' || last_number, '; ') FROM elarion_journals", CancellationToken.None);
        var workers = await scope.Session.QueryValueAsync<string>(
            $"SELECT string_agg(CAST(id AS text) || ' until ' || CAST(lease_until AS text), '; ') FROM elarion_journal_workers", CancellationToken.None);
        var failures = await scope.Session.QueryValueAsync<string>(
            $"SELECT coalesce(string_agg(name || ' ' || state || ' ' || attempt || ' ' || coalesce(error, '-'), '; '), 'no failures') FROM elarion_queue_messages",
            CancellationToken.None);
        return string.Join(Environment.NewLine, [
            failures,
            $"polls {Worker.Polls}, slices {Worker.SliceCount}, calls {string.Join("; ", Script.Calls.TakeLast(12).Select(static call => $"{call.Consumer} {call.Keys[0]} {string.Join(',', call.Numbers)} #{call.Attempt}"))}",
            .. consumers.Select(static consumer => consumer.ToString()), journals, workers, slices
        ]);
    }

    public async Task<T> ValueAsync<T>(SqlStatement sql) {
        await using var scope = host.CreateScope();
        return await scope.Session.QueryValueAsync<T>(sql, Ct);
    }

    /// <summary>Writes a business row per entry of the call, on its session: <c>consumer:key:number</c>.</summary>
    public static async Task<Result> WriteAsync(JournalCall call) {
        var session = call.Services.GetRequiredService<ISqlSession>();
        for (var i = 0; i < call.Numbers.Count; i++)
            await session.ExecuteAsync(
                $"INSERT INTO store_demo_rows (id, tag) VALUES ({$"{call.Consumer}:{call.Keys[i]}:{call.Numbers[i]}"}, {call.Consumer})",
                CancellationToken.None);
        return Result.Success();
    }

    public async ValueTask DisposeAsync() {
        await StopAsync();
        await owner.DisposeAsync();
    }
}
