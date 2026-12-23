using System.Text.Json;
using System.Text.Json.Serialization;
using BenchmarkDotNet.Attributes;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Serialization;
using Elarion.Jobs;
using Elarion.Migrations;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.Jobs;

// The job store on real PostgreSQL (spec 0068; Testcontainers, requires a Docker-compatible runtime):
//
// - Claim: one claim of the worker (lock, lease renewal, sweep, the claim of up to ten due jobs) with 100,000 jobs
//   waiting in the queue. The claimed jobs stay running under the live worker, so each invocation claims the next ten;
//   they go back to waiting before each iteration.
// - Enqueue: a command's unit of work that publishes an outbox event, with and without a job enqueued beside it, so the
//   difference is the enqueue's own cost on the request path.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*JobStore*" --job short
[MemoryDiagnoser]
public class JobStoreBenchmarks {
    private const int Waiting = 100_000;

    private PostgreSqlContainer _container = null!;
    private ServiceProvider _services = null!;
    private JobStoreWorker _worker = null!;
    private JobCatalog _catalog = null!;
    private IElarionJsonSerialization _json = null!;
    private readonly string[] _known = ["bench.job"];
    private readonly HashSet<Guid> _owned = [];
    private readonly QueueRoom[] _rooms = [new("default", 10)];
    private int _counter;

    [GlobalSetup]
    public void Setup() {
        _container = new PostgreSqlBuilder("postgres:17-alpine").Build();
        _container.StartAsync().GetAwaiter().GetResult();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(_container.GetConnectionString());
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.ConfigureElarionJson(options => options.TypeInfoResolvers.Add(JobBenchmarkJsonContext.Default));
        services.AddElarionOutbox(options => options.RunDeliveryWorker = false);
        services.AddSingleton(new EventSubscriptionDescriptor {
            ConsumerId = "bench-consumer",
            EventType = typeof(JobBenchmarkEvent),
            Plane = EventPlane.Integration,
            ServiceType = typeof(JobStoreBenchmarks),
            InvokeAsync = static (_, _, _, _) => ValueTask.CompletedTask
        });
        services.AddElarionJobs(configure: options => options.RunWorker = false);
        services.AddSingleton(new JobDescriptor {
            Name = "bench.job",
            Module = "Bench",
            HandlerType = typeof(JobStoreBenchmarks),
            CommandType = typeof(JobBenchmarkCommand),
            RunsInTransaction = true,
            Serialize = static (command, options) => JsonSerializer.Serialize((JobBenchmarkCommand)command,
                JobBenchmarkJsonContext.Default.JobBenchmarkCommand),
            Deserialize = static (json, _) => JsonSerializer.Deserialize(json, JobBenchmarkJsonContext.Default.JobBenchmarkCommand)!,
            DispatchAsync = static (_, _, _) => ValueTask.FromResult<AppError?>(null)
        });
        _services = services.BuildServiceProvider();
        _services.GetRequiredService<IMigrationRunner>().MigrateAsync().GetAwaiter().GetResult();
        _catalog = _services.GetRequiredService<JobCatalog>();
        _json = _services.GetRequiredService<IElarionJsonSerialization>();

        using (var connection = new NpgsqlConnection(_container.GetConnectionString())) {
            connection.Open();
            using var seed = new NpgsqlCommand(
                $"""
                 INSERT INTO elarion_jobs (id, name, queue, command, state, single_waiting, due_on_utc, attempt, failures,
                                           losses, cancel_requested, enqueued_on_utc)
                 SELECT gen_random_uuid(), 'bench.job', 'default', '{"{"}"value":1{"}"}', 'waiting', false,
                        now() - make_interval(secs => g), 0, 0, 0, false, now()
                 FROM generate_series(1, {Waiting}) g;
                 ANALYZE elarion_jobs;
                 """, connection) { CommandTimeout = 300 };
            seed.ExecuteNonQuery();
        }

        // The provider is read from the session: its type is internal to more than one package.
        var scope = _services.CreateAsyncScope();
        var provider = JobStatements.ProviderOfAsync(scope.ServiceProvider.GetRequiredService<ISqlSession>(), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        scope.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _worker = new JobStoreWorker("", _services.GetRequiredService<IServiceScopeFactory>(), provider);

        _worker.RegisterAsync(JobTimings.Default, CancellationToken.None).GetAwaiter().GetResult();
    }

    // The claimed jobs go back to waiting before each iteration: a node runs a handful of jobs at a time, not the
    // thousands an iteration claims, and the sweep reads the running ones.
    [IterationSetup(Target = nameof(ClaimTenOf100000Waiting))]
    public void ResetClaims() {
        using var connection = new NpgsqlConnection(_container.GetConnectionString());
        connection.Open();
        using var reset = new NpgsqlCommand(
            "UPDATE elarion_jobs SET state = 'waiting', worker_id = NULL WHERE state = 'running'", connection);
        reset.ExecuteNonQuery();
    }

    [GlobalCleanup]
    public void Cleanup() {
        _services.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _container.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [Benchmark]
    public async Task<int> ClaimTenOf100000Waiting() {
        var result = await _worker.ClaimAsync(_known, _owned, _catalog, () => new NodeRoom(_rooms, 10), static _ => null, TimeProvider.System,
            Random.Shared.NextDouble, _json.Options, JobTimings.Default, null, CancellationToken.None);
        return result.Claimed.Count;
    }

    [Benchmark(Baseline = true)]
    public async Task OutboxPublishInACommand() {
        await using var scope = _services.CreateAsyncScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await using var unit = await unitOfWork.BeginAsync(new UnitOfWorkOptions(), CancellationToken.None);
        await scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>()
            .PublishAsync(new JobBenchmarkEvent(++_counter));
        await unit.CommitAsync(CancellationToken.None);
    }

    [Benchmark]
    public async Task OutboxPublishAndEnqueueInACommand() {
        await using var scope = _services.CreateAsyncScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await using var unit = await unitOfWork.BeginAsync(new UnitOfWorkOptions(), CancellationToken.None);
        await scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>()
            .PublishAsync(new JobBenchmarkEvent(++_counter));
        // Due in a day, so the claim benchmark's queue head stays the seeded rows.
        await scope.ServiceProvider.GetRequiredService<IJobs>()
            .EnqueueAsync(new JobBenchmarkCommand(_counter), new JobOptions { Delay = TimeSpan.FromDays(1) }, CancellationToken.None);
        await unit.CommitAsync(CancellationToken.None);
    }
}

public sealed record JobBenchmarkCommand(int Value) : ICommand;

public sealed record JobBenchmarkEvent(int Id) : IIntegrationEvent;

[JsonSerializable(typeof(JobBenchmarkCommand))]
[JsonSerializable(typeof(JobBenchmarkEvent))]
internal sealed partial class JobBenchmarkJsonContext : JsonSerializerContext;
