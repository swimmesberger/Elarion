using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Elarion.Abstractions;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Pipeline;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Tests.Journals;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.Journals;

/// <summary>
/// The journal (ADR-0275) with real workers on a PostgreSQL that syncs its commits: what is left after nodes die, what idle
/// nodes ask the database, the rate, and the time from a commit to the consumer (not BenchmarkDotNet; Testcontainers).
/// <code>
///   dotnet run --project tests/Elarion.Benchmarks -c Release -- journal-run crash [count] [kill every ms] [handler ms]
///   dotnet run --project tests/Elarion.Benchmarks -c Release -- journal-run idle [nodes] [seconds]
///   dotnet run --project tests/Elarion.Benchmarks -c Release -- journal-run load [count] [nodes] [paced appends]
/// </code>
/// </summary>
internal static class JournalLoadRunner {
    private const int Keys = 40;
    private static readonly string[] Consumers = ["order-paid", "order-state"];

    public static async Task<int> RunAsync(string[] args) {
        if (args is ["node", var connection, var target, var work]) return await RunNodeAsync(connection, Parse(target), Parse(work));

        var numbers = args.Skip(1).Select(Parse).ToArray();
        await using var container = new PostgreSqlBuilder("postgres:17-alpine")
            .WithCommand("-c", "max_connections=300", "-c", "fsync=on", "-c", "synchronous_commit=on",
                "-c", "shared_preload_libraries=pg_stat_statements")
            .Build();
        await container.StartAsync();
        var connectionString = container.GetConnectionString();
        await using (var node = Node(connectionString, false)) {
            await node.GetRequiredService<IMigrationRunner>().MigrateAsync();
            await ExecuteAsync(connectionString,
                $"""
                 CREATE EXTENSION pg_stat_statements;
                 CREATE TABLE counters (key text PRIMARY KEY, value integer NOT NULL);
                 INSERT INTO counters SELECT 'k' || n, 0 FROM generate_series(0, {Keys - 1}) n;
                 CREATE TABLE effects (seq bigint GENERATED ALWAYS AS IDENTITY, consumer text NOT NULL, key text NOT NULL, number integer NOT NULL)
                 """);
        }

        return args.FirstOrDefault() switch {
            "crash" => await CrashAsync(connectionString, At(numbers, 0, 4000), At(numbers, 1, 1500), At(numbers, 2, 5)),
            "idle" => await IdleAsync(connectionString, At(numbers, 0, 10), At(numbers, 1, 20)),
            _ => await LoadAsync(connectionString, At(numbers, 0, 20_000), At(numbers, 1, 1), At(numbers, 2, 300))
        };
    }

    private static int Parse(string arg) {
        return int.Parse(arg, CultureInfo.InvariantCulture);
    }

    private static int At(int[] numbers, int index, int fallback) {
        return index < numbers.Length ? numbers[index] : fallback;
    }

    // ---- Crashes ----------------------------------------------------------------------------------

    // Two nodes, each a process of its own that appends and consumes, and is started again when it is killed. A counter row
    // per key is raised in the transaction of each append, so the counters say what committed, and in which order.
    private static async Task<int> CrashAsync(string connectionString, int count, int killEvery, int work) {
        var kills = 0;
        var begin = Stopwatch.GetTimestamp();
        var nodes = new[] { StartNode(connectionString, count, work), StartNode(connectionString, count, work) };
        var lastKill = Stopwatch.GetTimestamp();
        var lastReport = Stopwatch.GetTimestamp();
        var finished = false;
        while (!finished && Stopwatch.GetElapsedTime(begin) < TimeSpan.FromMinutes(4)) {
            await Task.Delay(100);
            for (var index = 0; index < nodes.Length; index++)
                if (nodes[index].HasExited) {
                    nodes[index].Dispose();
                    nodes[index] = StartNode(connectionString, count, work);
                }

            if (killEvery > 0 && Stopwatch.GetElapsedTime(lastKill).TotalMilliseconds > killEvery) {
                nodes[kills++ % 2].Kill();
                lastKill = Stopwatch.GetTimestamp();
            }

            if (Stopwatch.GetElapsedTime(lastReport) > TimeSpan.FromSeconds(10)) {
                lastReport = Stopwatch.GetTimestamp();
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {Stopwatch.GetElapsedTime(begin).TotalSeconds,4:N0} s, {kills} kills: ")
                                  + string.Join(", ", (await ScalarsAsync(connectionString,
                                      """
                                      SELECT sum(value)::bigint FROM counters
                                      UNION ALL SELECT count(DISTINCT (consumer, key, number)) FROM effects
                                      UNION ALL SELECT count(*) FROM elarion_journal_inbox
                                      UNION ALL SELECT count(*) FROM elarion_queue_messages
                                      """)).Zip(["committed", "handled", "without a number", "in private queues"], static (value, what) => $"{value} {what}")));
            }

            finished = await ScalarAsync(connectionString,
                $"""
                 SELECT CASE WHEN (SELECT sum(value) FROM counters) >= {count}
                     AND (SELECT count(DISTINCT (consumer, key, number)) FROM effects) >= (SELECT sum(value) FROM counters) * {Consumers.Length}
                     THEN 1::bigint ELSE 0::bigint END
                 """) == 1;
        }

        foreach (var node in nodes) {
            if (!node.HasExited) node.Kill();
            await node.WaitForExitAsync();
        }

        var committed = await ScalarAsync(connectionString, "SELECT sum(value)::bigint FROM counters");
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"journal-crash: {committed:N0} committed entries, {kills} kills, {Stopwatch.GetElapsedTime(begin).TotalSeconds:N1} s{(finished ? "" : ", NOT FINISHED")}"));
        var wrong = finished ? 0L : 1L;
        foreach (var (what, sql, expected) in new (string, string, long)[] {
                     ("entries handled exactly once, all consumers",
                         "SELECT count(*) FROM (SELECT 1 FROM effects GROUP BY consumer, key, number HAVING count(*) = 1) once", committed * Consumers.Length),
                     ("entries handled twice or more",
                         "SELECT count(*) FROM (SELECT 1 FROM effects GROUP BY consumer, key, number HAVING count(*) > 1) twice", 0),
                     ("handled entries that never committed",
                         "SELECT count(*) FROM effects JOIN counters USING (key) WHERE number > value", 0),
                     ("entries handled before an earlier one of their key",
                         "SELECT count(*) FROM (SELECT number, lag(number) OVER (PARTITION BY consumer, key ORDER BY seq) AS before FROM effects) o WHERE before > number", 0),
                     ("dead entries", "SELECT count(*) FROM elarion_queue_messages WHERE state = 'dead'", 0)
                 }) {
            var found = await ScalarAsync(connectionString, sql);
            if (found != expected) wrong++;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {found,7:N0} {what}{(found == expected ? "" : $"  WRONG, expected {expected:N0}")}"));
        }

        return wrong == 0 ? 0 : 1;
    }

    private static Process StartNode(string connectionString, int target, int work) {
        return Process.Start(new ProcessStartInfo(Environment.ProcessPath!, [
            "journal-run", "node", connectionString, target.ToString(CultureInfo.InvariantCulture), work.ToString(CultureInfo.InvariantCulture)
        ]))!;
    }

    private static async Task<int> RunNodeAsync(string connectionString, int target, int work) {
        await using var services = Node(connectionString, true, true);
        services.GetRequiredService<JournalScript>().Behavior = async call => {
            await WriteAsync(call);
            await Task.Delay(work);
            // Some first attempts fail after their writes, so entries also pass through the private queue.
            return call.Attempt == 1 && Random.Shared.Next(100) == 0 ? throw new TimeoutException("by chance") : Result.Success();
        };
        foreach (var service in services.GetServices<IHostedService>()) await service.StartAsync(default);
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => AppendUntilAsync(services, connectionString, target)));
        await Task.Delay(Timeout.Infinite);
        return 0;
    }

    private static async Task AppendUntilAsync(IServiceProvider services, string connectionString, int target) {
        while (await ScalarAsync(connectionString, "SELECT sum(value)::bigint FROM counters") < target) {
            var key = $"k{Random.Shared.Next(Keys)}";
            await using var scope = services.CreateAsyncScope();
            var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            await using var unit = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, default);
            if (Random.Shared.Next(5) == 0) {
                // An append that a savepoint takes back; the transaction goes on.
                await session.ExecuteAsync($"SAVEPOINT attempt", default);
                await AppendNextAsync(scope.ServiceProvider, session, key);
                await session.ExecuteAsync($"ROLLBACK TO SAVEPOINT attempt", default);
            }

            await AppendNextAsync(scope.ServiceProvider, session, key);
            if (Random.Shared.Next(3) == 0) await AppendNextAsync(scope.ServiceProvider, session, key);
            await Task.Delay(Random.Shared.Next(4));
            // Disposed without a commit, it rolls back.
            if (Random.Shared.Next(10) != 0) await unit.CommitAsync(default);
        }
    }

    private static async Task AppendNextAsync(IServiceProvider services, ISqlSession session, string key) {
        var number = await session.QueryValueAsync<int>($"UPDATE counters SET value = value + 1 WHERE key = {key} RETURNING value", default);
        await services.GetRequiredService<IJournal<OrderEntry>>().AppendAsync(new OrderPaid(key, number), default);
    }

    // ---- Idle nodes -------------------------------------------------------------------------------

    private static async Task<int> IdleAsync(string connectionString, int nodes, int seconds) {
        var workers = await StartAsync(connectionString, nodes, WriteAsync);
        await Task.Delay(TimeSpan.FromSeconds(20));
        await ExecuteAsync(connectionString, "SELECT pg_stat_statements_reset()");
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        Console.WriteLine($"journal-idle: {nodes} nodes, {seconds} s, polling every second");
        await using (var connection = new NpgsqlConnection(connectionString)) {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                SELECT calls, total_exec_time, rows, left(regexp_replace(query, '\s+', ' ', 'g'), 110)
                FROM pg_stat_statements WHERE query NOT LIKE '%pg_stat_statements%' ORDER BY calls DESC LIMIT 14
                """, connection);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  {reader.GetInt64(0) / (double)seconds / nodes,6:N2} per node and second, {reader.GetDouble(1) / reader.GetInt64(0),7:N3} ms, {reader.GetInt64(2) / (double)reader.GetInt64(0),5:N1} rows  {reader.GetString(3)}"));
        }

        var shares = await ScalarsAsync(connectionString,
            "SELECT count(*) FROM elarion_journal_slices WHERE worker_id IS NOT NULL GROUP BY worker_id ORDER BY 1");
        Console.WriteLine($"  slices per node: {string.Join(", ", shares)}");
        await StopAsync(workers);
        return 0;
    }

    // ---- Load and latency -------------------------------------------------------------------------

    private static async Task<int> LoadAsync(string connectionString, int count, int nodes, int paced) {
        var handled = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivals = new ConcurrentDictionary<int, long>();
        var workers = await StartAsync(connectionString, nodes, async call => {
            await WriteAsync(call);
            if (call.Consumer == "order-paid") foreach (var number in call.Numbers) arrivals.TryAdd(number, Stopwatch.GetTimestamp());
            if (Interlocked.Add(ref handled, call.Numbers.Count) >= count * Consumers.Length) done.TrySetResult();
            return Result.Success();
        });
        await using var sender = Node(connectionString, false);
        await Task.Delay(3000);

        // Paced first, on a quiet journal.
        var delays = new List<double>();
        for (var i = 1; i <= paced; i++) {
            await AppendAsync(sender, -i);
            var committed = Stopwatch.GetTimestamp();
            while (!arrivals.ContainsKey(-i)) await Task.Delay(1);
            delays.Add(Math.Max(0, Stopwatch.GetElapsedTime(committed, arrivals[-i]).TotalMilliseconds));
            await Task.Delay(10);
        }

        delays.Sort();
        if (paced > 0)
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"journal-load: commit to consumer, median {delays[paced / 2]:N1} ms, p95 {delays[paced * 95 / 100]:N1} ms, max {delays[^1]:N1} ms ({paced} appends, {nodes} node(s))"));

        while (Volatile.Read(ref handled) < paced * Consumers.Length) await Task.Delay(10);
        Interlocked.Exchange(ref handled, 0);
        var begin = Stopwatch.GetTimestamp();
        await Parallel.ForAsync(0, count, new ParallelOptions { MaxDegreeOfParallelism = 16 }, (number, _) => new ValueTask(AppendAsync(sender, number)));
        var appended = Stopwatch.GetElapsedTime(begin).TotalSeconds;
        await done.Task.WaitAsync(TimeSpan.FromMinutes(3));
        var drained = Stopwatch.GetElapsedTime(begin).TotalSeconds;
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"  {count:N0} single appends at {count / appended:N0}/s; two consumers done after {drained:N1} s, {count / drained:N0} entries/s each"));
        await StopAsync(workers);
        return 0;
    }

    private static async Task AppendAsync(IServiceProvider services, int number) {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IJournal<OrderEntry>>().AppendAsync(new OrderPaid($"k{Math.Abs(number) % 1000}", number), default);
    }

    // ---- Shared -----------------------------------------------------------------------------------

    private static async Task<Result> WriteAsync(JournalCall call) {
        await call.Services.GetRequiredService<ISqlSession>().ExecuteAsync(
            $"INSERT INTO effects (consumer, key, number) SELECT {call.Consumer}, e.key, e.number FROM unnest({SqlArray.Of(call.Keys)}, {SqlArray.Of(call.Numbers)}) WITH ORDINALITY e(key, number, ord) ORDER BY e.ord",
            CancellationToken.None);
        return Result.Success();
    }

    private static async Task<ServiceProvider[]> StartAsync(string connectionString, int nodes, Func<JournalCall, Task<Result>> behavior) {
        var workers = Enumerable.Range(0, nodes).Select(_ => Node(connectionString, true)).ToArray();
        foreach (var worker in workers) worker.GetRequiredService<JournalScript>().Behavior = behavior;
        await Task.WhenAll(workers.SelectMany(static worker => worker.GetServices<IHostedService>()).Select(static service => service.StartAsync(default)));
        return workers;
    }

    private static async Task StopAsync(ServiceProvider[] workers) {
        foreach (var worker in workers) {
            foreach (var service in worker.GetServices<IHostedService>()) await service.StopAsync(default);
            await worker.DisposeAsync();
        }
    }

    private static ServiceProvider Node(string connectionString, bool runWorker, bool shortLease = false) {
        var services = new ServiceCollection();
        services.AddLogging(static logging => logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Critical));
        services.AddElarionPostgreSql(connectionString);
        services.AddElarionMigrations(static options => options.ApplyOnStartup = false);
        services.AddSingleton<JournalScript>();
        JournalTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        services.AddElarionQueues(configure: options => {
            options.RunWorker = runWorker;
            if (shortLease) options.LeaseDuration = TimeSpan.FromSeconds(2);
            options.RetryDelay = static _ => TimeSpan.FromMilliseconds(100);
        });
        services.AddElarionJournals(configure: options => {
            options.RunWorker = runWorker;
            if (shortLease) options.LeaseDuration = TimeSpan.FromSeconds(2);
            options.RetryDelay = static _ => TimeSpan.FromMilliseconds(100);
        });
        return services.BuildServiceProvider();
    }

    private static async Task ExecuteAsync(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(string connectionString, string sql) {
        return (await ScalarsAsync(connectionString, sql))[0];
    }

    private static async Task<List<long>> ScalarsAsync(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<long>();
        while (await reader.ReadAsync()) values.Add(reader.GetInt64(0));
        return values;
    }
}
