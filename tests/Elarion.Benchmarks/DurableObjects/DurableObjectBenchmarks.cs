using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using BenchmarkDotNet.Attributes;
using Elarion.Abstractions.DurableObjects;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Serialization;
using Elarion.Jobs;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Tests.DurableObjects;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.DurableObjects;

// Durable objects on real PostgreSQL (spec 0074; Testcontainers, requires a Docker-compatible runtime). The objects are
// the test objects of Elarion.Tests.Fixtures, whose interfaces, handles and descriptors the generator writes.
//
// - A turn: one call of Counter.AddAsync on its own (the runtime opens and commits the transaction) and inside a
//   command's unit of work (the runtime adds a savepoint and the lock timeout), each against the same change written by
//   hand: SELECT ... FOR UPDATE of a row with a JSON state, the count read and written with the same JSON metadata, and an
//   UPDATE, in a unit of work.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*DurableObjectTurn*" --job short
[MemoryDiagnoser]
public class DurableObjectTurnBenchmarks {
    private readonly DurableObjectDatabase _database = new();

    [GlobalSetup]
    public void Setup() {
        _database.Start();
        _database.Execute(
            """
            CREATE TABLE bench_counters (key text PRIMARY KEY, state json NOT NULL);
            INSERT INTO bench_counters (key, state) VALUES ('hand', '{"count":0,"note":null}');
            """);
    }

    [GlobalCleanup]
    public void Cleanup() {
        _database.Dispose();
    }

    [Benchmark(Baseline = true)]
    public async Task<int> HandWrittenTurn() {
        await using var scope = _database.Services.CreateAsyncScope();
        await using var unit = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
            .BeginAsync(new UnitOfWorkOptions(), CancellationToken.None);
        var count = await HandWritten.AddAsync(scope.ServiceProvider, _database.CounterJson, "hand", 1);
        await unit.CommitAsync(CancellationToken.None);
        return count;
    }

    [Benchmark]
    public async Task<int> TurnAlone() {
        await using var scope = _database.Services.CreateAsyncScope();
        var counter = scope.ServiceProvider.GetRequiredService<IDurableObjects>().Get<ICounter>("alone");
        return (await counter.AddAsync(1, CancellationToken.None)).Value;
    }

    [Benchmark]
    public async Task<int> TurnInsideACommand() {
        await using var scope = _database.Services.CreateAsyncScope();
        await using var unit = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
            .BeginAsync(new UnitOfWorkOptions(), CancellationToken.None);
        var counter = scope.ServiceProvider.GetRequiredService<IDurableObjects>().Get<ICounter>("inside");
        var count = (await counter.AddAsync(1, CancellationToken.None)).Value;
        await unit.CommitAsync(CancellationToken.None);
        return count;
    }
}

// One busy object: 200 callers, each on a scope of its own, call AddAsync on the same counter at once; the runtime runs
// them one at a time (the node's gate, then the row's lock). The same 200 changes written by hand on one row are the
// baseline. The pool holds a connection for each caller, so what is measured is the object, not a wait for the pool.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*DurableObjectBusy*" --job short
[MemoryDiagnoser]
public class DurableObjectBusyBenchmarks {
    private const int Callers = 200;

    private readonly DurableObjectDatabase _database = new();

    [GlobalSetup]
    public void Setup() {
        _database.Start(maximumPoolSize: Callers + 10);
        _database.Execute(
            """
            CREATE TABLE bench_counters (key text PRIMARY KEY, state json NOT NULL);
            INSERT INTO bench_counters (key, state) VALUES ('hand', '{"count":0,"note":null}');
            """);
    }

    [GlobalCleanup]
    public void Cleanup() {
        _database.Dispose();
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = Callers)]
    public Task HandWritten200Callers() {
        return Task.WhenAll(Enumerable.Range(0, Callers).Select(_ => Task.Run(async () => {
            await using var scope = _database.Services.CreateAsyncScope();
            await using var unit = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
                .BeginAsync(new UnitOfWorkOptions(), CancellationToken.None);
            await HandWritten.AddAsync(scope.ServiceProvider, _database.CounterJson, "hand", 1);
            await unit.CommitAsync(CancellationToken.None);
        })));
    }

    [Benchmark(OperationsPerInvoke = Callers)]
    public Task OneObject200Callers() {
        return Task.WhenAll(Enumerable.Range(0, Callers).Select(_ => Task.Run(async () => {
            await using var scope = _database.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IDurableObjects>().Get<ICounter>("busy")
                .AddAsync(1, CancellationToken.None);
        })));
    }
}

// The size of the state: a call reads, parses, writes and stores the whole state, so its cost grows with it. The counter
// keeps a note of 1, 50 or 500 kB beside its count; each call adds one to the count, and a [ReadsOnly] call reads it.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*DurableObjectState*" --job short
[MemoryDiagnoser]
public class DurableObjectStateBenchmarks {
    private readonly DurableObjectDatabase _database = new();

    [Params(1, 50, 500)]
    public int StateKb { get; set; }

    [GlobalSetup]
    public void Setup() {
        _database.Start();
        using var scope = _database.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IDurableObjects>().Get<ICounter>(Key)
            .NoteAsync(new string('n', StateKb * 1024), CancellationToken.None).AsTask().GetAwaiter().GetResult();
    }

    private string Key => $"state-{StateKb}";

    [GlobalCleanup]
    public void Cleanup() {
        _database.Dispose();
    }

    [Benchmark(Baseline = true)]
    public async Task<int> Change() {
        await using var scope = _database.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IDurableObjects>().Get<ICounter>(Key)
            .AddAsync(1, CancellationToken.None)).Value;
    }

    [Benchmark]
    public async Task<int> ReadsOnly() {
        await using var scope = _database.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IDurableObjects>().Get<ICounter>(Key)
            .CountAsync(CancellationToken.None)).Value;
    }
}

// The claim of the alarms' jobs while many alarms move: 10,000 pairings hold an alarm a day ahead, and with Moving a task
// keeps moving the alarms of random pairings (StartAsync again, which reschedules the alarm's job in the call's
// transaction) while the worker claims. Nothing is due, so each claim is the worker's lock, lease renewal, sweep and the
// search for due jobs among rows that keep changing; without Moving the same claim on still rows is the baseline.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*DurableObjectAlarm*" --job short
[MemoryDiagnoser]
public class DurableObjectAlarmBenchmarks {
    private const int Objects = 10_000;
    private const int Movers = 8;

    private readonly DurableObjectDatabase _database = new();
    private readonly string[] _known = [Pairing.Name + ".alarm"];
    private readonly HashSet<Guid> _owned = [];
    private readonly QueueRoom[] _rooms = [new("default", 10)];
    private readonly Guid[] _keys = new Guid[Objects];
    private JobStoreWorker _worker = null!;
    private JobCatalog _catalog = null!;
    private IElarionJsonSerialization _json = null!;
    private CancellationTokenSource? _moving;
    private Task _movers = Task.CompletedTask;

    [Params(false, true)]
    public bool Moving { get; set; }

    [GlobalSetup]
    public void Setup() {
        _database.Start();
        for (var i = 0; i < Objects; i++) _keys[i] = Guid.CreateVersion7();

        Parallel.ForEach(Partitioner(), new ParallelOptions { MaxDegreeOfParallelism = 16 }, range => {
            for (var i = range.Start; i < range.End; i++) MoveAsync(_keys[i]).GetAwaiter().GetResult();
        });
        _database.Execute("ANALYZE elarion_jobs; ANALYZE elarion_durable_objects;");

        _catalog = _database.Services.GetRequiredService<JobCatalog>();
        _json = _database.Services.GetRequiredService<IElarionJsonSerialization>();
        // The provider is read from the session: its type is internal to more than one package.
        using (var scope = _database.Services.CreateScope()) {
            var provider = JobStatements.ProviderOfAsync(scope.ServiceProvider.GetRequiredService<ISqlSession>(),
                CancellationToken.None).AsTask().GetAwaiter().GetResult();
            _worker = new JobStoreWorker("", _database.Services.GetRequiredService<IServiceScopeFactory>(), provider);
        }

        _worker.RegisterAsync(JobTimings.Default, CancellationToken.None).GetAwaiter().GetResult();
        if (!Moving) return;

        _moving = new CancellationTokenSource();
        var token = _moving.Token;
        _movers = Task.WhenAll(Enumerable.Range(0, Movers).Select(_ => Task.Run(async () => {
            while (!token.IsCancellationRequested)
                await MoveAsync(_keys[Random.Shared.Next(Objects)]);
        })));
    }

    private static IEnumerable<(int Start, int End)> Partitioner() {
        for (var start = 0; start < Objects; start += 500) yield return (start, Math.Min(start + 500, Objects));
    }

    // Sets the pairing's alarm a day ahead, a little later each time: the alarm's job moves with it.
    private async Task MoveAsync(Guid key) {
        await using var scope = _database.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IDurableObjects>().Get<IPairing>(key)
            .StartAsync("000000", TimeSpan.FromDays(1) + TimeSpan.FromMilliseconds(Random.Shared.Next(60_000)),
                CancellationToken.None);
    }

    [GlobalCleanup]
    public void Cleanup() {
        _moving?.Cancel();
        _movers.GetAwaiter().GetResult();
        _moving?.Dispose();
        _database.Dispose();
    }

    [Benchmark]
    public async Task<int> ClaimAmong10000Alarms() {
        var result = await _worker.ClaimAsync(_known, _owned, _catalog, () => new NodeRoom(_rooms, 10), static _ => null, TimeProvider.System,
            Random.Shared.NextDouble, _json.Options, JobTimings.Default, null, CancellationToken.None);
        return result.Claimed.Count;
    }
}

/// <summary>A PostgreSQL container and a host's services with the runtime and the test objects, the worker left out.</summary>
internal sealed class DurableObjectDatabase : IDisposable {
    private PostgreSqlContainer? _container;
    private string _connectionString = "";

    public ServiceProvider Services { get; private set; } = null!;

    public JsonTypeInfo<CounterState> CounterJson { get; private set; } = null!;

    public void Start(int? maximumPoolSize = null) {
        _container = new PostgreSqlBuilder("postgres:17-alpine").Build();
        _container.StartAsync().GetAwaiter().GetResult();
        var builder = new NpgsqlConnectionStringBuilder(_container.GetConnectionString());
        if (maximumPoolSize is { } size) builder.MaxPoolSize = size;
        _connectionString = builder.ConnectionString;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(_connectionString);
        services.AddElarionMigrations(static options => options.ApplyOnStartup = false);
        services.AddElarionAfterCommit();
        services.AddElarionJobs(configure: static options => options.RunWorker = false);
        services.AddElarionDurableObjects();
        // The module's generated registration: the objects' descriptors and their states' JSON metadata.
        DurableObjectTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        services.AddSingleton<AlarmProbe>();
        Services = services.BuildServiceProvider();
        Services.GetRequiredService<IMigrationRunner>().MigrateAsync().GetAwaiter().GetResult();
        CounterJson = (JsonTypeInfo<CounterState>)Services.GetRequiredService<IElarionJsonSerialization>().Options
            .GetTypeInfo(typeof(CounterState));
    }

    public void Execute(string sql) {
        using var connection = new NpgsqlConnection(_connectionString);
        connection.Open();
        using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 300 };
        command.ExecuteNonQuery();
    }

    public void Dispose() {
        Services?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _container?.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

/// <summary>
/// The change of a counter written by hand, as an application without durable objects writes it: lock the row, read the
/// JSON state, change it, write it back, in the caller's unit of work.
/// </summary>
internal static class HandWritten {
    public static async Task<int> AddAsync(IServiceProvider services, JsonTypeInfo<CounterState> json, string key, int by) {
        var session = services.GetRequiredService<ISqlSession>();
        var connection = await session.GetConnectionAsync(CancellationToken.None);
        string text;
        await using (var select = Command(connection, session.CurrentTransaction,
                         "SELECT state::text FROM bench_counters WHERE key = $1 FOR UPDATE", key)) {
            text = (string)(await select.ExecuteScalarAsync(CancellationToken.None))!;
        }

        var state = JsonSerializer.Deserialize(text, json)!;
        var changed = state with { Count = state.Count + by };
        await using (var update = Command(connection, session.CurrentTransaction,
                         "UPDATE bench_counters SET state = $2::json WHERE key = $1", key,
                         JsonSerializer.Serialize(changed, json))) {
            await update.ExecuteNonQueryAsync(CancellationToken.None);
        }

        return changed.Count;
    }

    private static DbCommand Command(DbConnection connection, DbTransaction? transaction, string sql,
        params object[] values) {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        return command;
    }
}
