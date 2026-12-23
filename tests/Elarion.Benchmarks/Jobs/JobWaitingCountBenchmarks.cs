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

// The count of waiting jobs behind the metric elarion.jobs.waiting (spec 0068, FR-048) on real PostgreSQL
// (Testcontainers, requires a Docker-compatible runtime), with 100,000 jobs that wait, due in the future, beside 100,000
// ended ones: the read a worker makes at every refresh while a listener records the instrument. Its time sets the
// refresh interval, as every node makes it.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*JobWaitingCount*" --job short
[MemoryDiagnoser]
public class JobWaitingCountBenchmarks {
    private const int Waiting = 100_000;
    private const int Ended = 100_000;

    private PostgreSqlContainer _container = null!;
    private ServiceProvider _services = null!;
    private JobStoreWorker _worker = null!;
    private readonly string[] _known = ["bench.job"];
    private readonly HashSet<Guid> _owned = [];
    private readonly string[] _queues = ["default"];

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
            HandlerType = typeof(JobWaitingCountBenchmarks),
            CommandType = typeof(JobBenchmarkCommand),
            Serialize = static (command, _) => JsonSerializer.Serialize((JobBenchmarkCommand)command,
                JobBenchmarkJsonContext.Default.JobBenchmarkCommand),
            Deserialize = static (json, _) => JsonSerializer.Deserialize(json, JobBenchmarkJsonContext.Default.JobBenchmarkCommand)!,
            DispatchAsync = static (_, _, _) => ValueTask.FromResult<AppError?>(null)
        });
        _services = services.BuildServiceProvider();
        _services.GetRequiredService<IMigrationRunner>().MigrateAsync().GetAwaiter().GetResult();

        using (var connection = new NpgsqlConnection(_container.GetConnectionString())) {
            connection.Open();
            using var seed = new NpgsqlCommand(
                $"""
                 INSERT INTO elarion_jobs (id, name, queue, command, state, single_waiting, due_on_utc, attempt, failures,
                                           losses, cancel_requested, enqueued_on_utc, started_on_utc, ended_on_utc)
                 SELECT gen_random_uuid(), 'bench.job', 'default', '{"{"}"value":1{"}"}', 'succeeded', false,
                        now() - make_interval(secs => g), 1, 0, 0, false, now(), now(), now()
                 FROM generate_series(1, {Ended}) g;
                 INSERT INTO elarion_jobs (id, name, queue, command, state, single_waiting, due_on_utc, attempt, failures,
                                           losses, cancel_requested, enqueued_on_utc)
                 SELECT gen_random_uuid(), CASE WHEN g % 10 = 0 THEN 'bench.other' ELSE 'bench.job' END, 'default',
                        '{"{"}"value":1{"}"}', 'waiting', false, now() + make_interval(secs => g), 0, 0, 0, false, now()
                 FROM generate_series(1, {Waiting}) g;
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

    [Benchmark]
    public async Task<int> CountWaiting() {
        return (await _worker.CountWaitingAsync(CancellationToken.None)).Count;
    }

    [Benchmark(Baseline = true)]
    public async Task<bool> IdlePollRead() {
        return (await _worker.HasWorkAsync(_known, _queues, _owned, DateTimeOffset.UtcNow, CancellationToken.None)).Reasons
               != ClaimReasons.None;
    }
}
