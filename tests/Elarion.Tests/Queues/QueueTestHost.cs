using Elarion.Abstractions.Queues;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Elarion.Tests.Queues;

public sealed class QueueFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        Add(services);
    }

    /// <summary>The test module's queues on whatever database the host has.</summary>
    public static void Add(IServiceCollection services) {
        services.AddSingleton<QueueScript>();
        QueueTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        MiniJobs.Add(services);
        services.AddElarionQueues(configure: options => {
            options.PollingInterval = TimeSpan.FromMilliseconds(50);
            options.LeaseDuration = TimeSpan.FromSeconds(10);
            options.RetryDelay = static _ => TimeSpan.Zero;
            options.ShutdownGrace = TimeSpan.FromMilliseconds(200);
        });
    }

    public async Task<QueueTestHost> StartAsync(StoreHost kind = StoreHost.Sql, bool start = true, Action<QueuesOptions>? configure = null,
        Action<IServiceCollection>? services = null) {
        var host = await CreateHostAsync(kind, services);
        configure?.Invoke(host.Services.GetRequiredService<IOptionsMonitor<QueuesOptions>>().CurrentValue);
        await using (var scope = host.CreateScope()) await scope.Session.ExecuteAsync(SqlStatement.Verbatim(MiniJobs.CreateTable), TestContext.Current.CancellationToken);
        var running = new QueueTestHost(host);
        if (start) await running.StartWorkerAsync();
        return running;
    }
}

/// <summary>A host with the test module's queues, whose worker a test starts and stops.</summary>
public sealed class QueueTestHost(StoreTestHost host) : IAsyncDisposable {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private bool _started;

    public StoreTestHost Host => host;
    public QueueScript Script => host.Services.GetRequiredService<QueueScript>();
    private QueueWorker Worker => host.Services.GetRequiredService<QueueWorker>();

    public IReadOnlyCollection<Guid> WorkerIds => [.. Worker.WorkerIds.Values];

    public async Task StartWorkerAsync() {
        await Worker.StartAsync(Ct);
        _started = true;
    }

    public async Task StopWorkerAsync() {
        if (_started) await Worker.StopAsync(CancellationToken.None);
        _started = false;
    }

    public IEnumerable<int> Numbers(string tag) {
        return Script.Calls.Where(call => call.Tag == tag).SelectMany(static call => call.Numbers);
    }

    public async Task SendBatchAsync(string tag, int count) {
        await using var scope = host.CreateScope();
        await scope.Get<IQueue<BatchMessage>>().EnqueueManyAsync(
            [.. Enumerable.Range(0, count).Select(number => new BatchMessage(tag, number))], Ct);
    }

    public async Task<Guid> JobAsync(object command, DateTimeOffset? dueAt = null) {
        await using var scope = host.CreateScope();
        return await scope.Get<MiniJobs>().EnqueueAsync(command, dueAt, Ct);
    }

    public async Task<string?> JobStateAsync(Guid id) {
        await using var scope = host.CreateScope();
        return await scope.Get<MiniJobs>().StateAsync(id, Ct);
    }

    public Task<long> CountAsync(params string[] states) {
        return host.ScalarAsync<long>("SELECT count(*) FROM elarion_queue_messages WHERE state = ANY($1)", (object)states);
    }

    public Task EmptyAsync() {
        return WaitAsync(async () => await CountAsync("waiting", "running", "dead") == 0);
    }

    public async Task WaitAsync(Func<Task<bool>> condition) {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        while (!await condition()) await Task.Delay(20, limit.Token);
    }

    public async ValueTask DisposeAsync() {
        await StopWorkerAsync();
        await host.DisposeAsync();
    }

    /// <summary>Writes a business row per message of the call, on its session.</summary>
    public static async Task WriteAsync(QueueCall call, string? tag = null) {
        var session = call.Services.GetRequiredService<ISqlSession>();
        foreach (var _ in call.Numbers)
            await session.ExecuteAsync(
                $"INSERT INTO store_demo_rows (id, tag) VALUES ({Guid.NewGuid().ToString("N")}, {tag ?? call.Tag})", CancellationToken.None);
    }

    public async Task<EnqueuedMessage> SendAsync<T>(T message, DateTimeOffset? dueAt = null) where T : class {
        await using var scope = host.CreateScope();
        return await scope.Get<IQueue<T>>().EnqueueAsync(message, new EnqueueOptions { DueAt = dueAt }, Ct);
    }
}
