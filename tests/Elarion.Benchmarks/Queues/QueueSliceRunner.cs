using System.Diagnostics;
using System.Globalization;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Queues;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Tests.Queues;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.Queues;

/// <summary>
/// The slice of the queue (ADR-0268) with real workers on a PostgreSQL that syncs its commits: its rate beside the job
/// store's with the same generated handler, and what is left after nodes die (not BenchmarkDotNet; Testcontainers).
/// <code>
///   dotnet run --project tests/Elarion.Benchmarks -c Release -- queue-slice load [count] [repeats] [nodes]
///   dotnet run --project tests/Elarion.Benchmarks -c Release -- queue-slice crash [count] [poison] [kill every ms, 0 for never] [handler ms]
/// </code>
/// </summary>
internal static class QueueSliceRunner {
    private enum Arm { JobStore, JobOnQueue, Queue, Batch }

    public static async Task<int> RunAsync(string[] args) {
        if (args is ["node", var connection, var work]) return await RunNodeAsync(connection, int.Parse(work, CultureInfo.InvariantCulture));

        var numbers = args.Skip(1).Select(static arg => int.Parse(arg, CultureInfo.InvariantCulture)).ToArray();
        await using var container = new PostgreSqlBuilder("postgres:17-alpine")
            .WithCommand("-c", "max_connections=300", "-c", "fsync=on", "-c", "full_page_writes=on", "-c", "synchronous_commit=on")
            .Build();
        await container.StartAsync();
        var connectionString = container.GetConnectionString();
        await using (var node = Node(connectionString, false, false)) {
            await node.GetRequiredService<IMigrationRunner>().MigrateAsync();
            await ExecuteAsync(connectionString, MiniJobs.CreateTable + "; CREATE TABLE effects (number integer NOT NULL)");
        }

        return args[0] == "crash"
            ? await CrashAsync(connectionString, numbers.ElementAtOrDefault(0, 5000), numbers.ElementAtOrDefault(1, 3), numbers.ElementAtOrDefault(2, 0),
                numbers.ElementAtOrDefault(3, 20))
            : await LoadAsync(connectionString, numbers.ElementAtOrDefault(0, 10_000), numbers.ElementAtOrDefault(1, 3), numbers.ElementAtOrDefault(2, 1));
    }

    private static int ElementAtOrDefault(this int[] numbers, int index, int fallback) {
        return index < numbers.Length ? numbers[index] : fallback;
    }

    // ---- Load -------------------------------------------------------------------------------------

    private static async Task<int> LoadAsync(string connectionString, int count, int repeats, int nodes) {
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"queue-load: {count:N0} messages, {nodes} node(s), each handler writes one row per message; load average {LoadAverage()}"));
        var rates = Enum.GetValues<Arm>().ToDictionary(static arm => arm, static _ => new List<double>());
        for (var round = 0; round <= repeats; round++) {
            // Round 0 warms up. The order turns, so no arm always follows the same one.
            var arms = Enum.GetValues<Arm>();
            for (var index = 0; index < arms.Length; index++) {
                var arm = arms[(index + round) % arms.Length];
                var (sent, drained) = await DrainAsync(connectionString, arm, round == 0 ? count / 5 : count, nodes);
                if (round == 0) continue;

                rates[arm].Add(drained);
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {round} {arm,-10} sent {sent,7:N0}/s  drained {drained,7:N0}/s"));
            }
        }

        var store = Median(rates[Arm.JobStore]);
        foreach (var (arm, values) in rates)
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{arm,-10} median {Median(values),7:N0}/s  ({values.Min():N0} to {values.Max():N0})  {Median(values) / store:P0} of the job store"));
        Console.WriteLine($"load average at the end {LoadAverage()}");
        return 0;
    }

    private static async Task<(double Sent, double Drained)> DrainAsync(string connectionString, Arm arm, int count, int nodes) {
        await ExecuteAsync(connectionString,
            "TRUNCATE elarion_jobs CASCADE; TRUNCATE elarion_queue_messages; TRUNCATE mini_jobs; TRUNCATE effects; CHECKPOINT");
        var jobStore = arm == Arm.JobStore;
        var begin = Stopwatch.GetTimestamp();
        await using (var sender = Node(connectionString, jobStore, false)) {
            if (arm == Arm.Batch) {
                foreach (var chunk in Enumerable.Range(0, count).Chunk(1000)) {
                    await using var scope = sender.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<IQueue<BatchMessage>>()
                        .EnqueueManyAsync([.. chunk.Select(static number => new BatchMessage("load", number))]);
                }
            }
            else {
                await Parallel.ForAsync(0, count, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (number, ct) => {
                    await using var scope = sender.CreateAsyncScope();
                    var services = scope.ServiceProvider;
                    if (arm == Arm.JobStore)
                        await services.GetRequiredService<IJobs>().EnqueueAsync(new SettleInvoice.Command("load", number), ct);
                    else if (arm == Arm.JobOnQueue)
                        await services.GetRequiredService<MiniJobs>().EnqueueAsync(new SettleInvoice.Command("load", number), null, ct);
                    else await services.GetRequiredService<IQueue<SingleMessage>>().EnqueueAsync(new SingleMessage("load", number), ct);
                });
            }
        }

        var sent = count / Stopwatch.GetElapsedTime(begin).TotalSeconds;
        await ExecuteAsync(connectionString, "ANALYZE");
        var handled = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = Enumerable.Range(0, nodes).Select(_ => Node(connectionString, jobStore, true)).ToArray();
        foreach (var worker in workers)
            worker.GetRequiredService<QueueScript>().Behavior = async call => {
                await WriteAsync(call);
                if (Interlocked.Add(ref handled, call.Numbers.Count) >= count) done.TrySetResult();
                return Result.Success();
            };
        begin = Stopwatch.GetTimestamp();
        await Task.WhenAll(workers.SelectMany(static worker => worker.GetServices<IHostedService>()).Select(static s => s.StartAsync(default)));
        await done.Task.WaitAsync(TimeSpan.FromMinutes(2));
        var drained = count / Stopwatch.GetElapsedTime(begin).TotalSeconds;
        foreach (var worker in workers) {
            foreach (var service in worker.GetServices<IHostedService>()) await service.StopAsync(default);
            await worker.DisposeAsync();
        }

        var effects = await ScalarAsync(connectionString, "SELECT count(*) FROM effects");
        var once = await ScalarAsync(connectionString, "SELECT count(DISTINCT number) FROM effects");
        if (effects != count || once != count) throw new InvalidOperationException($"{arm}: {effects} effects of {once} messages, not {count}.");
        return (sent, drained);
    }

    // ---- Crashes ----------------------------------------------------------------------------------

    // Two nodes, each a process of its own that is started again when it dies. A poisoned message kills the process that
    // handles it, after the handler's writes; the driver kills a node now and then as well.
    private static async Task<int> CrashAsync(string connectionString, int count, int poison, int killEvery, int work) {
        await ExecuteAsync(connectionString, "CREATE TABLE poisoned (number integer PRIMARY KEY)");
        await ExecuteAsync(connectionString,
            string.Create(CultureInfo.InvariantCulture, $"INSERT INTO poisoned SELECT (n * {count} / {poison + 1}) FROM generate_series(1, {poison}) n"));
        await using (var sender = Node(connectionString, false, false))
        await using (var scope = sender.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IQueue<BatchMessage>>()
                .EnqueueManyAsync([.. Enumerable.Range(0, count).Select(static number => new BatchMessage("crash", number))]);

        var deaths = 0;
        var kills = 0;
        var begin = Stopwatch.GetTimestamp();
        var nodes = new[] { StartNode(connectionString, work), StartNode(connectionString, work) };
        var lastKill = Stopwatch.GetTimestamp();
        while (await ScalarAsync(connectionString, "SELECT count(*) FROM elarion_queue_messages WHERE state <> 'dead'") > 0) {
            if (Stopwatch.GetElapsedTime(begin) > TimeSpan.FromMinutes(4)) {
                Console.WriteLine("Not finished after four minutes.");
                break;
            }

            for (var index = 0; index < nodes.Length; index++)
                if (nodes[index].HasExited) {
                    deaths++;
                    nodes[index].Dispose();
                    nodes[index] = StartNode(connectionString, work);
                }

            if (killEvery > 0 && Stopwatch.GetElapsedTime(lastKill).TotalMilliseconds > killEvery) {
                nodes[kills++ % 2].Kill();
                lastKill = Stopwatch.GetTimestamp();
            }

            await Task.Delay(100);
        }

        foreach (var node in nodes) {
            if (!node.HasExited) node.Kill();
            await node.WaitForExitAsync();
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"queue-crash: {count:N0} messages, {poison} poisoned, {kills} kills, ")
                          + string.Create(CultureInfo.InvariantCulture, $"{deaths} deaths in all, {Stopwatch.GetElapsedTime(begin).TotalSeconds:N1} s"));
        foreach (var (what, sql) in new[] {
                     ("messages handled exactly once", "SELECT count(*) FROM (SELECT number FROM effects GROUP BY number HAVING count(*) = 1) once"),
                     ("messages handled twice or more", "SELECT count(*) FROM (SELECT number FROM effects GROUP BY number HAVING count(*) > 1) twice"),
                     ("effects of a poisoned message", "SELECT count(*) FROM effects JOIN poisoned USING (number)"),
                     ("poisoned messages that are dead", "SELECT count(*) FROM elarion_queue_messages JOIN poisoned ON number = (body::json->>'number')::int WHERE state = 'dead'"),
                     ("other messages that are dead", "SELECT count(*) FROM elarion_queue_messages WHERE state = 'dead' AND (body::json->>'number')::int NOT IN (SELECT number FROM poisoned)"),
                     ("messages neither done nor dead", "SELECT count(*) FROM elarion_queue_messages WHERE state <> 'dead'"),
                     ("other messages that lost an attempt with a node", "SELECT count(DISTINCT number) FROM attempts WHERE attempt = 2 AND number NOT IN (SELECT number FROM poisoned)"),
                     ("other messages that lost two or more", "SELECT count(DISTINCT number) FROM attempts WHERE attempt > 2 AND number NOT IN (SELECT number FROM poisoned)")
                 })
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {await ScalarAsync(connectionString, sql),6:N0} {what}"));
        return 0;
    }

    private static Process StartNode(string connectionString, int work) {
        return Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["queue-slice", "node", connectionString, work.ToString(CultureInfo.InvariantCulture)]) {
            RedirectStandardError = false
        })!;
    }

    private static async Task<int> RunNodeAsync(string connectionString, int work) {
        await using var services = Node(connectionString, false, true);
        var poisoned = new HashSet<int>();
        await using (var connection = new NpgsqlConnection(connectionString)) {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("CREATE TABLE IF NOT EXISTS attempts (number integer, attempt integer)", connection);
            try {
                await command.ExecuteNonQueryAsync();
            }
            catch (PostgresException) {
                // The other node made it at the same moment.
            }

            command.CommandText = "SELECT number FROM poisoned";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) poisoned.Add(reader.GetInt32(0));
        }

        services.GetRequiredService<QueueScript>().Behavior = async call => {
            // Outside the handler's transaction, so an attempt that dies is counted.
            await using (var connection = new NpgsqlConnection(connectionString)) {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("INSERT INTO attempts SELECT unnest($1), $2", connection);
                command.Parameters.Add(new NpgsqlParameter { Value = call.Numbers.ToArray() });
                command.Parameters.Add(new NpgsqlParameter { Value = call.Attempt });
                await command.ExecuteNonQueryAsync();
            }

            await WriteAsync(call);
            await Task.Delay(work);
            if (call.Numbers.Any(poisoned.Contains)) Process.GetCurrentProcess().Kill();
            return Result.Success();
        };
        foreach (var service in services.GetServices<IHostedService>()) await service.StartAsync(default);
        await Task.Delay(Timeout.Infinite);
        return 0;
    }

    // ---- Shared -----------------------------------------------------------------------------------

    private static Task WriteAsync(QueueCall call) {
        var session = call.Services.GetRequiredService<ISqlSession>();
        return call.Numbers.Count == 1
            ? session.ExecuteAsync($"INSERT INTO effects (number) VALUES ({call.Numbers[0]})", CancellationToken.None)
            : session.ExecuteAsync($"INSERT INTO effects (number) SELECT unnest({SqlArray.Of(call.Numbers)})", CancellationToken.None);
    }

    // The job store and the queue in one database, but only the one that is measured in a node.
    private static ServiceProvider Node(string connectionString, bool jobStore, bool runWorker) {
        var services = new ServiceCollection();
        services.AddLogging(static logging => logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Error));
        services.AddElarionPostgreSql(connectionString);
        services.AddElarionMigrations(static options => options.ApplyOnStartup = false);
        services.AddSingleton<QueueScript>();
        QueueTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        if (jobStore || !runWorker) services.AddElarionJobs(configure: options => options.RunWorker = runWorker);
        if (!jobStore || !runWorker) {
            MiniJobs.Add(services);
            services.AddElarionQueues(configure: options => {
                options.RunWorker = runWorker;
                options.LeaseDuration = TimeSpan.FromSeconds(2);
                options.RetryDelay = static _ => TimeSpan.FromMilliseconds(100);
            });
        }

        return services.BuildServiceProvider();
    }

    private static double Median(List<double> values) {
        var sorted = values.Order().ToArray();
        return sorted[sorted.Length / 2];
    }

    private static string LoadAverage() {
        using var process = Process.Start(new ProcessStartInfo("uptime") { RedirectStandardOutput = true })!;
        return process.StandardOutput.ReadToEnd().Trim().Split("averages: ").Last();
    }

    private static async Task ExecuteAsync(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        // CHECKPOINT runs in no transaction, so the statements are sent one by one.
        foreach (var statement in sql.Split(';')) {
            command.CommandText = statement;
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task<long> ScalarAsync(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
