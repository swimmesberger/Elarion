using BenchmarkDotNet.Attributes;
using Elarion.Migrations;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Queues;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.Queues;

// The statements a queue worker sends again and again, on real PostgreSQL (Testcontainers, requires a Docker-compatible
// runtime), with 100,000 messages in the table:
//
// - ClaimTen: ten due messages of a queue that holds them all. They stay running under the live worker, so each
//   invocation claims the next ten; they go back to waiting before each iteration.
// - IdlePollRead: what a poll reads when every message is due later.
// - CountWaiting: the count behind the metric elarion.queues.waiting. Its time sets the refresh interval, as every node
//   makes it while a listener records the instrument.
// - PollPastHeldKey and ClaimPastHeldKey: what a poll reads, and ten messages, where 50,000 messages of a key that is held are
//   due before them (ADR-0314).
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*QueueStore*" --job short
[MemoryDiagnoser]
public class QueueStoreBenchmarks {
    private const int Messages = 100_000;

    private PostgreSqlContainer _container = null!;
    private ServiceProvider _services = null!;
    private QueueStoreWorker _worker = null!;
    private QueueCatalog.Consumed _queue = null!;
    private QueueCatalog.Consumed _keyed = null!;
    private string[] _queues = [];

    [GlobalSetup(Targets = [nameof(ClaimTen), nameof(IdlePollRead), nameof(CountWaiting)])]
    public void Setup() => SetupAsync().GetAwaiter().GetResult();

    [GlobalSetup(Targets = [nameof(PollPastHeldKey), nameof(ClaimPastHeldKey)])]
    public void SetupKeys() {
        Setup();
        var catalog = _services.GetRequiredService<QueueCatalog>();
        // Half of them of one key that is held, and all of those due before the others, which have a key each.
        _keyed = catalog.Queue(catalog.QueueOf(catalog.For(typeof(KeyedMessage)).Name, null))!;
        Execute(
            $"""
             INSERT INTO elarion_queue_messages (id, name, queue, body, state, due_on_utc, attempt, losses, enqueued_on_utc, key, order_continues, one_waiting)
             SELECT gen_random_uuid(), '{_keyed.Name}', '{_keyed.Name}', '{"{}"}', 'waiting',
                    now() - make_interval(secs => g), 0, 0, now(), CASE WHEN g > {Messages / 2} THEN 'held' ELSE 'k' || g END, false, false
             FROM generate_series(1, {Messages}) g;
             INSERT INTO elarion_queue_keys (queue, key, held_until) VALUES ('{_keyed.Name}', 'held', now() + interval '1 day');
             """);
        Execute("VACUUM ANALYZE elarion_queue_messages");
    }

    [GlobalCleanup]
    public void Cleanup() => CleanupAsync().GetAwaiter().GetResult();

    [IterationSetup(Target = nameof(ClaimTen))]
    public void AllDue() => Execute("UPDATE elarion_queue_messages SET state = 'waiting', worker_id = NULL, due_on_utc = now() - interval '1 hour' "
                                    + "WHERE state = 'running' OR due_on_utc > now()");

    [IterationSetup(Targets = [nameof(IdlePollRead), nameof(CountWaiting)])]
    public void NoneDue() => Execute("UPDATE elarion_queue_messages SET state = 'waiting', worker_id = NULL, due_on_utc = now() + interval '1 day' "
                                     + "WHERE state = 'running' OR due_on_utc <= now()");

    [Benchmark]
    public async Task<int> ClaimTen() {
        return (await _worker.ClaimAsync(_queue, Losses.None, 10, 1, [], CancellationToken.None)).Messages.Count;
    }

    [Benchmark(Baseline = true)]
    public async Task<int> IdlePollRead() {
        return (await _worker.DueAsync(_queues, [], CancellationToken.None)).Count;
    }

    [Benchmark]
    public async Task<int> CountWaiting() {
        return (await _worker.CountWaitingAsync(CancellationToken.None)).Count;
    }

    [IterationSetup(Targets = [nameof(PollPastHeldKey), nameof(ClaimPastHeldKey)])]
    public void KeyedDue() => Execute("UPDATE elarion_queue_messages SET state = 'waiting', worker_id = NULL WHERE state = 'running'");

    [Benchmark]
    public async Task<int> PollPastHeldKey() {
        return (await _worker.DueAsync([_keyed.Name], [], CancellationToken.None)).Count;
    }

    [Benchmark]
    public async Task<int> ClaimPastHeldKey() {
        return (await _worker.ClaimAsync(_keyed, Losses.None, 10, 1, [], CancellationToken.None)).Messages.Count;
    }

    private async Task SetupAsync() {
        _container = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await _container.StartAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(_container.GetConnectionString());
        services.AddElarionMigrations(static options => options.ApplyOnStartup = false);
        services.AddSingleton<QueueScript>();
        QueueTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        services.AddElarionQueues(configure: static options => options.RunWorker = false);
        _services = services.BuildServiceProvider();
        await _services.GetRequiredService<IMigrationRunner>().MigrateAsync();

        var catalog = _services.GetRequiredService<QueueCatalog>();
        var handler = catalog.For(typeof(SingleMessage));
        _queue = catalog.Queue(catalog.QueueOf(handler.Name, null))!;
        _queues = [_queue.Name];
        Execute(
            $"""
             INSERT INTO elarion_queue_messages (id, name, queue, body, state, due_on_utc, attempt, losses, enqueued_on_utc, order_continues, one_waiting)
             SELECT gen_random_uuid(), '{handler.Name}', '{_queue.Name}', '{"{"}"tag":"bench","number":1{"}"}', 'waiting',
                    now() - make_interval(secs => g), 0, 0, now(), false, false
             FROM generate_series(1, {Messages}) g
             """);
        Execute("VACUUM ANALYZE elarion_queue_messages");

        var scopes = _services.GetRequiredService<IServiceScopeFactory>();
        await using var scope = scopes.CreateAsyncScope();
        var dialect = await _services.GetRequiredService<QueueDatabase>()
            .DialectAsync(scope.ServiceProvider.GetRequiredService<ISqlSession>(), CancellationToken.None);
        _worker = new QueueStoreWorker("", scopes, dialect, QueueTables.Default, catalog,
            _services.GetRequiredService<IOptionsMonitor<QueuesOptions>>(), TimeProvider.System, _services.GetRequiredService<QueueHints>(),
            NullLogger.Instance, []);
        await _worker.RegisterAsync(CancellationToken.None);
    }

    private async Task CleanupAsync() {
        await _worker.UnregisterAsync();
        await _services.DisposeAsync();
        await _container.DisposeAsync();
    }

    private void Execute(string sql) {
        using var connection = new NpgsqlConnection(_container.GetConnectionString());
        connection.Open();
        using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 300 };
        command.ExecuteNonQuery();
    }
}
