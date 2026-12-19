using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Jobs;
using Elarion.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.Jobs;

// SC-002 of spec 0073: the delay between the commit of an enqueue on a node that runs no jobs and the start of the job on
// one of ten worker nodes, on an idle PostgreSQL (Testcontainers, requires a Docker-compatible runtime). Each node is a
// service provider of its own with its own pool, as a process would be; the workers poll at the default interval of one
// second. Measured twice: with the wake-up (the default) and without it (WakeOtherNodes = false), where a job waits for
// the next poll of some worker. The jobs are enqueued one at a time, each after the previous one started and a pause, so
// the store is idle as the criterion says. Not BenchmarkDotNet: the figure is a distribution over real time.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- jobs-wake-up [--jobs 200] [--nodes 10]
internal static class JobWakeUpLatencyRunner {
    public static async Task<int> RunAsync(string[] args) {
        var jobs = Option(args, "--jobs", 200);
        var nodes = Option(args, "--nodes", 10);
        await using var container = await StartContainerAsync();
        Console.WriteLine($"Enqueue on a node without a worker, start on one of {nodes} worker nodes; {jobs} jobs per arm.");
        Console.WriteLine();
        Console.WriteLine("| Arm | p50 (ms) | p90 (ms) | p99 (ms) | max (ms) | within 50 ms |");
        Console.WriteLine("|---|---|---|---|---|---|");
        foreach (var wakeUp in new[] { true, false }) {
            var database = await CreateDatabaseAsync(container, wakeUp ? "wake_up" : "polling");
            var delays = await MeasureAsync(database, nodes, jobs, wakeUp);
            delays.Sort();
            var within = delays.Count(static delay => delay <= 50) * 100.0 / delays.Count;
            Console.WriteLine(
                $"| {(wakeUp ? "wake-up" : "polling only")} | {Percentile(delays, 0.50):0.0} | {Percentile(delays, 0.90):0.0} | "
                + $"{Percentile(delays, 0.99):0.0} | {delays[^1]:0.0} | {within:0}% |");
        }

        return 0;
    }

    private static async Task<List<double>> MeasureAsync(string connectionString, int nodeCount, int jobs, bool wakeUp) {
        var started = new ConcurrentDictionary<int, TaskCompletionSource<long>>();
        var web = Node(connectionString, wakeUp, runWorker: false, started);
        await web.GetRequiredService<IMigrationRunner>().MigrateAsync();
        var workers = Enumerable.Range(0, nodeCount).Select(_ => Node(connectionString, wakeUp, runWorker: true, started))
            .ToList();
        try {
            foreach (var worker in workers) await worker.GetRequiredService<JobWorker>().StartAsync(CancellationToken.None);
            if (wakeUp) {
                var deadline = Stopwatch.StartNew();
                while (workers.Any(static w => w.GetRequiredService<JobWorker>().Listenings == 0)
                       && deadline.Elapsed < TimeSpan.FromSeconds(30))
                    await Task.Delay(50);
            }

            await Task.Delay(TimeSpan.FromSeconds(1));
            var delays = new List<double>(jobs);
            for (var index = 0; index < jobs; index++) {
                var start = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                started[index] = start;
                await using (var scope = web.CreateAsyncScope())
                    await scope.ServiceProvider.GetRequiredService<IJobs>().EnqueueAsync(new JobBenchmarkCommand(index));
                // The enqueue outside a unit of work committed when the call returned.
                var committed = Stopwatch.GetTimestamp();
                var at = await start.Task.WaitAsync(TimeSpan.FromSeconds(10));
                delays.Add(Stopwatch.GetElapsedTime(committed, at).TotalMilliseconds);
                // An idle store between the jobs, at a time that does not follow the polling interval.
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(100, 400)));
            }

            return delays;
        }
        finally {
            foreach (var worker in workers) await worker.GetRequiredService<JobWorker>().StopAsync(CancellationToken.None);
            foreach (var worker in workers) await worker.DisposeAsync();
            await web.DisposeAsync();
        }
    }

    private static ServiceProvider Node(string connectionString, bool wakeUp, bool runWorker,
        ConcurrentDictionary<int, TaskCompletionSource<long>> started) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(connectionString);
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.ConfigureElarionJson(options => options.TypeInfoResolvers.Add(JobBenchmarkJsonContext.Default));
        services.AddElarionJobs(configure: options => {
            options.RunWorker = runWorker;
            options.WakeOtherNodes = wakeUp;
        });
        services.AddSingleton(new JobDescriptor {
            Name = "bench.wake-up",
            Module = "Bench",
            HandlerType = typeof(JobWakeUpLatencyRunner),
            CommandType = typeof(JobBenchmarkCommand),
            Serialize = static (command, _) => JsonSerializer.Serialize((JobBenchmarkCommand)command,
                JobBenchmarkJsonContext.Default.JobBenchmarkCommand),
            Deserialize = static (json, _) => JsonSerializer.Deserialize(json, JobBenchmarkJsonContext.Default.JobBenchmarkCommand)!,
            DispatchAsync = (_, command, _) => {
                var at = Stopwatch.GetTimestamp();
                if (started.TryGetValue(((JobBenchmarkCommand)command).Value, out var start)) start.TrySetResult(at);
                return ValueTask.FromResult<AppError?>(null);
            }
        });
        return services.BuildServiceProvider();
    }

    // A container runtime under load fails a readiness probe now and then; a failed start is removed and tried again.
    private static async Task<PostgreSqlContainer> StartContainerAsync() {
        const int attempts = 3;
        for (var attempt = 1;; attempt++) {
            var container = new PostgreSqlBuilder("postgres:17-alpine").Build();
            try {
                await container.StartAsync();
                return container;
            }
            catch (Exception ex) when (attempt < attempts) {
                await container.DisposeAsync();
                Console.Error.WriteLine($"The container did not start ({ex.GetType().Name}); attempt {attempt + 1} of {attempts}.");
            }
            catch {
                await container.DisposeAsync();
                throw;
            }
        }
    }

    private static async Task<string> CreateDatabaseAsync(PostgreSqlContainer container, string name) {
        await using (var connection = new NpgsqlConnection(container.GetConnectionString())) {
            await connection.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", connection);
            await create.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(container.GetConnectionString()) { Database = name }.ConnectionString;
    }

    private static double Percentile(List<double> sorted, double fraction) {
        return sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(fraction * sorted.Count) - 1)];
    }

    private static int Option(string[] args, string name, int fallback) {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length
            ? int.Parse(args[index + 1], CultureInfo.InvariantCulture)
            : fallback;
    }
}
