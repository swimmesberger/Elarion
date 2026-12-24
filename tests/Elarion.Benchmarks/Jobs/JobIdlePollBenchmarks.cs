using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Serialization;
using Elarion.Jobs;
using Elarion.Migrations;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.Jobs;

// One poll of an idle worker on real PostgreSQL (spec 0068; Testcontainers, requires a Docker-compatible runtime), with
// 100,000 ended jobs in the table and nothing due: the read an idle poll makes, against the claim transaction (lock,
// renewal, sweep, claim) every poll opened before.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*JobIdlePoll*" --job short
[MemoryDiagnoser]
public class JobIdlePollBenchmarks {
    private const int Ended = 100_000;

    private PostgreSqlContainer _container = null!;
    private ServiceProvider _services = null!;
    private JobStoreWorker _worker = null!;
    private JobCatalog _catalog = null!;
    private IElarionJsonSerialization _json = null!;
    private readonly string[] _known = ["bench.job"];
    private readonly HashSet<Guid> _owned = [];
    private readonly string[] _queues = ["default"];
    private readonly QueueRoom[] _rooms = [new("default", 10)];

    [GlobalSetup]
    public void Setup() {
        _container = new PostgreSqlBuilder("postgres:17-alpine").Build();
        _container.StartAsync().GetAwaiter().GetResult();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(_container.GetConnectionString());
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.ConfigureElarionJson(options => options.TypeInfoResolvers.Add(JobBenchmarkJsonContext.Default));
        services.AddElarionJobs(configure: options => options.RunWorker = false);
        services.AddSingleton(new JobDescriptor {
            Name = "bench.job",
            Module = "Bench",
            HandlerType = typeof(JobIdlePollBenchmarks),
            CommandType = typeof(JobBenchmarkCommand),
            Serialize = static (command, _) => JsonSerializer.Serialize((JobBenchmarkCommand)command,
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
                                           losses, cancel_requested, enqueued_on_utc, started_on_utc, ended_on_utc)
                 SELECT gen_random_uuid(), 'bench.job', 'default', '{"{"}"value":1{"}"}', 'succeeded', false,
                        now() - make_interval(secs => g), 1, 0, 0, false, now(), now(), now()
                 FROM generate_series(1, {Ended}) g;
                 ANALYZE elarion_jobs;
                 """, connection) { CommandTimeout = 300 };
            seed.ExecuteNonQuery();
        }

        var scope = _services.CreateAsyncScope();
        var provider = JobStatements.ProviderOfAsync(scope.ServiceProvider.GetRequiredService<ISqlSession>(), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        scope.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _worker = new JobStoreWorker("", _services.GetRequiredService<IServiceScopeFactory>(), provider);
        _worker.RegisterAsync(JobTimings.Default, CancellationToken.None).GetAwaiter().GetResult();
    }

    [GlobalCleanup]
    public void Cleanup() {
        _services.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _container.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [Benchmark(Baseline = true)]
    public async Task<bool> IdlePollRead() {
        return (await _worker.HasWorkAsync(_known, _queues, _owned, DateTimeOffset.UtcNow, CancellationToken.None)).Reasons
               != ClaimReasons.None;
    }

    [Benchmark]
    public async Task<int> ClaimTransactionOnAnIdleTable() {
        var result = await _worker.ClaimAsync(_known, _owned, _catalog, () => new NodeRoom(_rooms, 10), static _ => null, TimeProvider.System,
            Random.Shared.NextDouble, _json.Options, JobTimings.Default, null, CancellationToken.None);
        return result.Claimed.Count;
    }
}
