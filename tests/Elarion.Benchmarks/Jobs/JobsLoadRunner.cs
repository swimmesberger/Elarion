using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elarion.Abstractions;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Results;
using Elarion.Abstractions.Serialization;
using Elarion.Jobs;
using Elarion.Messaging.Outbox;
using Elarion.Migrations;
using Elarion.Pipeline;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.Jobs;

/// <summary>
/// The load of the job store with its real worker, and of the outbox beside it (spec 0068; not BenchmarkDotNet;
/// Testcontainers, requires a Docker-compatible runtime). Every node is a service provider of its own on one
/// PostgreSQL database, with the hosted <c>JobWorker</c> or <c>OutboxDeliveryService</c> and the packages' default
/// options.
/// <para>
/// Each run has two parts. The drain: a backlog is enqueued through <see cref="IJobs.EnqueueAsync{TCommand}(TCommand, CancellationToken)"/>
/// (or published through <see cref="IIntegrationEventBus"/>, one consumer) while no worker runs, then the workers start
/// and run it to the end; the rate is the backlog over the time from the first claim to the last completion. The start
/// delay: with the workers running and the queue empty, jobs are enqueued one after another at a fixed rate, through the
/// nodes in turn, and the time from the enqueue's return to the handler's first line is taken.
/// </para>
/// <para>
/// The claims are counted without a change to the packages: the job worker counts its claim transactions
/// (<c>JobWorker.Claims</c>), and the jobs of one claim share their worker and start time in <c>elarion_jobs</c>; the outbox's
/// store is wrapped at its seam (<c>IOutboxStore</c>). The transactional job runs through the transaction and
/// job-completion stages as a generated pipeline composes them. The arm <c>Outbox</c> delivers to the bare descriptor,
/// without inbox or transaction, which favours the outbox; the arm <c>Inbox</c> delivers to a consumer in the handler
/// form behind the inbox stage, which owns the consumer's transaction, on the PostgreSQL inbox: the guarantees of a
/// transactional job, so these two compare like for like (ADR-0232, open question 1).
/// </para>
/// <para>
/// The nodes share one process, its thread pool and its cores, and the database runs in the container runtime's
/// machine: the figures compare the arms on one machine and are no capacity of a deployment. Testcontainers starts
/// PostgreSQL with <c>fsync</c>, <c>full_page_writes</c> and <c>synchronous_commit</c> off; this mode turns them on
/// (<c>--durable off</c> keeps them off) and prints what the server reports.
/// </para>
/// <code>
///   dotnet run --project tests/Elarion.Benchmarks -c Release -- jobs-load
///   dotnet run --project tests/Elarion.Benchmarks -c Release -- jobs-load --repeat 3
///   dotnet run --project tests/Elarion.Benchmarks -c Release -- jobs-load --arms Jobs --nodes 1,3 --work 0 --count 10000
///       --paced 500 --rate 100 --durable off --timeout 600
///   dotnet run --project tests/Elarion.Benchmarks -c Release -- jobs-load --arms Transactional,Inbox --nodes 1 --work 0,1,2
///   dotnet run --project tests/Elarion.Benchmarks -c Release -- jobs-load --arms Jobs --weights 1,3,8
///   dotnet run --project tests/Elarion.Benchmarks -c Release -- jobs-load --arms Transactional --open-transaction
/// </code>
/// <para>
/// With <c>--weights</c> the job declares a queue per weight (spec 0093), the jobs are spread evenly over them, and each
/// run prints how the first quarter of the starts, in which every queue has work, was shared.
/// </para>
/// <para>
/// The arm <c>Events</c> publishes an event with one consumer, whose transaction ends its delivery (spec 0104);
/// <c>--events-per-node</c> sets how many a node delivers at once.
/// </para>
/// <para>
/// With <c>--open-transaction</c> another connection holds a transaction with a snapshot open while the jobs drain, as a
/// report or a forgotten session does: PostgreSQL then keeps the index entries of every job started since (ADR-0260).
/// </para>
/// </summary>
public static class JobsLoadRunner {
    private const int Enqueuers = 16;

    public static async Task<int> RunAsync(string[] args) {
        var count = Number(args, "--count", 50_000);
        var paced = Number(args, "--paced", 1_000);
        var rate = Number(args, "--rate", 100);
        var repeat = Number(args, "--repeat", 1);
        var timeout = TimeSpan.FromSeconds(Number(args, "--timeout", 1_800));
        var nodes = Option(args, "--nodes", "1,3,10").Split(',').Select(static n => int.Parse(n, CultureInfo.InvariantCulture))
            .ToArray();
        var work = Option(args, "--work", "0,5").Split(',').Select(static n => int.Parse(n, CultureInfo.InvariantCulture))
            .ToArray();
        // Jobs stands for both kinds of job.
        var arms = Option(args, "--arms", "Jobs,Outbox,Inbox").Split(',');
        var durable = Option(args, "--durable", "on") != "off";
        var weights = Option(args, "--weights", "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(static n => int.Parse(n, CultureInfo.InvariantCulture)).ToArray();

        var openTransaction = args.Contains("--open-transaction");
        var eventsPerNode = Number(args, "--events-per-node", 0);

        var scenarios = new List<Scenario>();
        foreach (var milliseconds in work) {
            if (arms.Contains("Jobs") || arms.Contains("Transactional"))
                scenarios.AddRange(nodes.Select(n => new Scenario(Arm.TransactionalJob, milliseconds, n)));
            if (arms.Contains("Jobs")) scenarios.AddRange(nodes.Select(n => new Scenario(Arm.NoTransactionJob, milliseconds, n)));
            if (arms.Contains("Events")) scenarios.AddRange(nodes.Select(n => new Scenario(Arm.Event, milliseconds, n)));
            if (arms.Contains("Outbox")) scenarios.AddRange(nodes.Select(n => new Scenario(Arm.Outbox, milliseconds, n)));
            if (arms.Contains("Inbox")) scenarios.AddRange(nodes.Select(n => new Scenario(Arm.OutboxAndInbox, milliseconds, n)));
        }

        var setting = durable ? "on" : "off";
        // The nodes of the largest run hold more connections between them than PostgreSQL's default of 100 allows. The
        // later switch wins over the ones Testcontainers passes.
        await using var container = new PostgreSqlBuilder("postgres:17-alpine")
            .WithCommand("-c", "max_connections=500", "-c", $"fsync={setting}", "-c", $"full_page_writes={setting}",
                "-c", $"synchronous_commit={setting}")
            .Build();
        await container.StartAsync();
        var connectionString = container.GetConnectionString();
        await MigrateAsync(connectionString);

        // Awaited first: an interpolated string that awaits is formatted with the current culture.
        var server = await ServerAsync(connectionString);
        var backToBack = await RoundTripAsync(connectionString, TimeSpan.Zero);
        var afterPause = await RoundTripAsync(connectionString, TimeSpan.FromMilliseconds(5));
        var wait = await WaitTakesAsync();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"jobs-load: {Environment.ProcessorCount} cores, server GC {System.Runtime.GCSettings.IsServerGC}, {server}"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"           one statement and its answer: {backToBack:N2} ms back to back, {afterPause:N2} ms after a 5 ms "
            + $"pause; a 5 ms wait takes {wait:N2} ms"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"           {count:N0} per drain, then {paced:N0} at {rate}/s for the start delay; {repeat} run(s) of each row"));
        var results = new List<Measurement>();
        for (var round = 1; round <= repeat; round++) {
            foreach (var scenario in scenarios) {
                var result = scenario.Arm is Arm.Outbox or Arm.OutboxAndInbox
                    ? await RunOutboxAsync(connectionString, scenario, count, paced, rate, timeout)
                    : await RunJobsAsync(connectionString, scenario, count, paced, rate, timeout, weights, openTransaction, eventsPerNode);
                results.Add(result);
                Console.WriteLine(result.ToRow(round));
                foreach (var line in result.Problems) Console.WriteLine("    ! " + line);
            }
        }

        Console.WriteLine();
        Console.WriteLine(Table(scenarios, results));
        return 0;
    }

    private static async Task<Measurement> RunJobsAsync(
        string connectionString, Scenario scenario, int count, int paced, int rate, TimeSpan timeout, int[] weights,
        bool openTransaction, int eventsPerNode) {
        await ExecuteAsync(connectionString, "TRUNCATE elarion_jobs, elarion_job_workers CASCADE");
        var recorder = new LoadRecorder(count + paced);
        var problems = new ProblemLog();
        await using var enqueuer = JobNode(connectionString, scenario, recorder, problems, runWorker: false, weights, eventsPerNode);
        var nodes = Enumerable.Range(0, scenario.Nodes)
            .Select(_ => JobNode(connectionString, scenario, recorder, problems, runWorker: true, weights, eventsPerNode)).ToArray();
        try {
            var enqueueStarted = Stopwatch.GetTimestamp();
            await Parallel.ForAsync(0, count, new ParallelOptions { MaxDegreeOfParallelism = Enqueuers }, async (sequence, ct) => {
                if (scenario.Arm == Arm.Event) {
                    await PublishAsync(enqueuer, sequence);
                    return;
                }

                await using var scope = enqueuer.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IJobs>().EnqueueAsync(new JobsLoadCommand(sequence),
                    new JobOptions { Queue = weights.Length == 0 ? null : QueueOf(sequence % weights.Length) }, ct);
            });
            var enqueueRate = count / Stopwatch.GetElapsedTime(enqueueStarted).TotalSeconds;
            // The planner's statistics of a table that holds a backlog, as autovacuum gives them to one that has it for long.
            await ExecuteAsync(connectionString, "ANALYZE elarion_jobs");

            await using var beside = new NpgsqlConnection(connectionString);
            if (openTransaction) {
                await beside.OpenAsync();
                await using var open = new NpgsqlCommand(
                    "BEGIN ISOLATION LEVEL REPEATABLE READ; SELECT count(*) FROM elarion_job_workers", beside);
                await open.ExecuteNonQueryAsync();
            }

            var workers = nodes.Select(static node => node.GetRequiredService<JobWorker>()).ToArray();
            await Task.WhenAll(workers.Select(static worker => worker.StartAsync(CancellationToken.None)));
            await WaitAsync(() => recorder.Ran >= count, timeout, () => $"{recorder.Ran:N0} of {count:N0} jobs ran");
            // A handler that returned has not ended its job yet: the commit, or the worker's write of the end, follows.
            await WaitAsync(
                async () => await ScalarAsync<long>(connectionString,
                    "SELECT count(*) FROM elarion_jobs WHERE state <> 'succeeded'") == 0,
                timeout, () => "jobs that ran did not all end as succeeded");
            var claims = workers.Sum(static worker => (long)worker.Claims);
            var drain = await DrainOfJobsAsync(connectionString);
            await beside.CloseAsync();
            for (var index = 0; index < weights.Length; index++) {
                var starts = await ScalarAsync<long>(connectionString,
                    $"SELECT count(*) FROM (SELECT queue FROM elarion_jobs ORDER BY started_on_utc LIMIT {count / 4}) s "
                    + $"WHERE queue = '{QueueOf(index)}'");
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"    weight {weights[index]}: {starts:N0} of the first {count / 4:N0} starts ({100d * starts / (count / 4):N1} %)"));
            }

            var delays = await StartDelaysAsync(recorder, count, paced, rate, timeout, async sequence => {
                if (scenario.Arm == Arm.Event) {
                    await PublishAsync(nodes[sequence % nodes.Length], sequence);
                    return;
                }

                await using var scope = nodes[sequence % nodes.Length].CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IJobs>().EnqueueAsync(new JobsLoadCommand(sequence));
            });

            await Task.WhenAll(workers.Select(static worker => worker.StopAsync(CancellationToken.None)));
            if (drain.Reruns > 0) problems.Add($"{drain.Reruns:N0} job(s) ran more than once");
            return new Measurement(
                scenario, count, drain.Elapsed, enqueueRate, claims, drain.WorkingClaims, drain.ClaimsOfOne,
                drain.LargestClaim, Percentile(delays, 0.50), Percentile(delays, 0.99), problems.Lines());
        }
        finally {
            foreach (var node in nodes) await node.DisposeAsync();
        }
    }

    private static async Task<Measurement> RunOutboxAsync(
        string connectionString, Scenario scenario, int count, int paced, int rate, TimeSpan timeout) {
        await ExecuteAsync(connectionString, "TRUNCATE elarion_outbox_messages, elarion_idempotency_keys");
        var recorder = new LoadRecorder(count + paced);
        var problems = new ProblemLog();
        var claims = new OutboxClaims();
        await using var publisher = OutboxNode(connectionString, scenario, recorder, problems, claims, runWorker: false);
        var nodes = Enumerable.Range(0, scenario.Nodes)
            .Select(_ => OutboxNode(connectionString, scenario, recorder, problems, claims, runWorker: true)).ToArray();
        try {
            var publishStarted = Stopwatch.GetTimestamp();
            await Parallel.ForAsync(0, count, new ParallelOptions { MaxDegreeOfParallelism = Enqueuers },
                async (sequence, _) => await PublishAsync(publisher, sequence));
            var publishRate = count / Stopwatch.GetElapsedTime(publishStarted).TotalSeconds;
            await ExecuteAsync(connectionString, "ANALYZE elarion_outbox_messages");

            var workers = nodes
                .Select(static node => node.GetServices<IHostedService>().OfType<OutboxDeliveryService>().Single()).ToArray();
            await Task.WhenAll(workers.Select(static worker => worker.StartAsync(CancellationToken.None)));
            await WaitAsync(() => claims.Processed >= count, timeout,
                () => $"{claims.Processed:N0} of {count:N0} events were marked processed");
            var drain = claims.Snapshot();
            if (scenario.Arm == Arm.OutboxAndInbox) {
                var completed = await ScalarAsync<long>(connectionString,
                    "SELECT count(*) FROM elarion_idempotency_keys WHERE completed");
                if (completed != count) problems.Add($"{completed:N0} of {count:N0} deliveries have a completed inbox row");
            }

            var delays = await StartDelaysAsync(recorder, count, paced, rate, timeout,
                sequence => PublishAsync(nodes[sequence % nodes.Length], sequence));

            await Task.WhenAll(workers.Select(static worker => worker.StopAsync(CancellationToken.None)));
            return new Measurement(
                scenario, count, drain.Elapsed, publishRate, drain.Claims, drain.WorkingClaims,
                drain.ClaimsOfOne, drain.LargestClaim, Percentile(delays, 0.50), Percentile(delays, 0.99), problems.Lines());
        }
        finally {
            foreach (var node in nodes) await node.DisposeAsync();
        }
    }

    // A command's unit of work that publishes one event, as a handler's transaction stage commits it.
    private static async Task PublishAsync(ServiceProvider node, int sequence) {
        await using var scope = node.CreateAsyncScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await using var unit = await unitOfWork.BeginAsync(new UnitOfWorkOptions(), CancellationToken.None);
        await scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>().PublishAsync(new JobsLoadEvent(sequence));
        await unit.CommitAsync(CancellationToken.None);
    }

    // One after another at a fixed rate, so the queue stays empty and a delay is the store's own, not a backlog's.
    private static async Task<double[]> StartDelaysAsync(
        LoadRecorder recorder, int first, int paced, int rate, TimeSpan timeout, Func<int, Task> enqueueAsync) {
        var interval = Stopwatch.Frequency / (double)rate;
        var begin = Stopwatch.GetTimestamp();
        for (var index = 0; index < paced; index++) {
            var wait = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), begin + (long)(index * interval));
            if (wait >= TimeSpan.FromMilliseconds(1)) await Task.Delay(wait);

            await enqueueAsync(first + index);
            recorder.Enqueued(first + index);
        }

        await WaitAsync(() => recorder.Ran >= first + paced, timeout,
            () => $"{recorder.Ran - first:N0} of {paced:N0} paced runs started");
        var delays = new double[paced];
        for (var index = 0; index < paced; index++) delays[index] = recorder.StartDelay(first + index).TotalMilliseconds;
        Array.Sort(delays);
        return delays;
    }

    private static ServiceProvider JobNode(
        string connectionString, Scenario scenario, LoadRecorder recorder, ProblemLog problems, bool runWorker,
        int[] weights, int eventsPerNode) {
        var transactional = scenario.Arm == Arm.TransactionalJob;
        var work = TimeSpan.FromMilliseconds(scenario.WorkMilliseconds);
        var services = Node(connectionString, problems);
        // The default options, but for the node that only enqueues the backlog.
        services.AddElarionJobs(configure: options => {
            options.RunWorker = runWorker;
            for (var index = 0; index < weights.Length; index++)
                options.Queues[QueueOf(index)] = new JobQueueOptions { Weight = weights[index] };
            if (eventsPerNode > 0) options.Queues["events"] = new JobQueueOptions { PerNode = eventsPerNode };
        });
        if (scenario.Arm == Arm.Event) {
            AddEventConsumer(services, recorder, work);
            return services.BuildServiceProvider();
        }

        services.AddSingleton(new JobDescriptor {
            Name = "bench.load",
            Module = "Bench",
            HandlerType = typeof(JobsLoadHandler),
            CommandType = typeof(JobsLoadCommand),
            RunsInTransaction = transactional,
            Queue = QueueOf(0),
            OtherQueues = [.. weights.Skip(1).Select(static (_, index) => QueueOf(index + 1))],
            Serialize = static (command, _) => JsonSerializer.Serialize((JobsLoadCommand)command,
                JobsLoadJsonContext.Default.JobsLoadCommand),
            Deserialize = static (json, _) => JsonSerializer.Deserialize(json, JobsLoadJsonContext.Default.JobsLoadCommand)!,
            // What the generator emits for a job (HandlerRegistrationGenerator.Jobs).
            DispatchAsync = static async (services, command, ct) => {
                var result = await services.GetRequiredService<IHandler<JobsLoadCommand, Result>>()
                    .HandleAsync((JobsLoadCommand)command, ct);
                return ResultInspection.TryGetError(result, out var error) ? error : null;
            }
        });
        services.AddScoped<IHandler<JobsLoadCommand, Result>>(sp => {
            var handler = new JobsLoadHandler(recorder, work);
            if (!transactional) return handler;

            // The two stages that make a job transactional, in the generated pipeline's order: the job is marked done
            // in the transaction the stage around it commits.
            return new TransactionDecorator<JobsLoadCommand, Result>(
                new JobCompletionDecorator<JobsLoadCommand, Result>(handler, sp.GetService<IJobContext>()),
                sp.GetRequiredService<IUnitOfWork>(),
                sp.GetServices<IUnitOfWorkFailureTranslator>(),
                sp.GetServices<IConcurrencyFailureClassifier>(),
                loggerFactory: sp.GetService<ILoggerFactory>());
        });
        return services.BuildServiceProvider();
    }

    // A consumer in the handler form as the build registers it: its pipeline runs it in the transaction that ends the
    // delivery's job.
    private static void AddEventConsumer(ServiceCollection services, LoadRecorder recorder, TimeSpan work) {
        services.AddSingleton(new EventSubscriptionDescriptor {
            ConsumerId = "bench-load-consumer",
            Name = "bench.loadConsumer",
            RunsInTransaction = true,
            EventType = typeof(JobsLoadEvent),
            Plane = EventPlane.Integration,
            ServiceType = typeof(JobsLoadConsumer),
            InvokeAsync = static async (services, @event, _, ct) => {
                var result = await services.GetRequiredService<IHandler<JobsLoadEvent, Result<Unit>>>()
                    .HandleAsync((JobsLoadEvent)@event, ct);
                if (ResultInspection.TryGetError(result, out var error)) throw new EventConsumerFailedException(error);
            }
        });
        services.AddScoped<IHandler<JobsLoadEvent, Result<Unit>>>(sp => new TransactionDecorator<JobsLoadEvent, Result<Unit>>(
            new JobCompletionDecorator<JobsLoadEvent, Result<Unit>>(new JobsLoadConsumer(recorder, work), sp.GetService<IJobContext>()),
            sp.GetRequiredService<IUnitOfWork>(),
            sp.GetServices<IUnitOfWorkFailureTranslator>(),
            sp.GetServices<IConcurrencyFailureClassifier>(),
            loggerFactory: sp.GetService<ILoggerFactory>()));
    }

    // The first is the default queue, so a run without weights is the run it always was.
    private static string QueueOf(int index) {
        return index == 0 ? "default" : $"tier-{index}";
    }

    private static ServiceProvider OutboxNode(
        string connectionString, Scenario scenario, LoadRecorder recorder, ProblemLog problems, OutboxClaims claims,
        bool runWorker) {
        var work = TimeSpan.FromMilliseconds(scenario.WorkMilliseconds);
        var services = Node(connectionString, problems);
        // The store's seam, wrapped to count its claims; registered first, so the outbox keeps it.
        services.AddScoped<IOutboxStore>(sp => new CountingOutboxStore(
            new OutboxStore(sp.GetRequiredService<ISqlSession>(), sp.GetRequiredService<OutboxOptions>(),
                sp.GetRequiredService<TimeProvider>()),
            claims));
        services.AddElarionOutbox(options => options.RunDeliveryWorker = runWorker);
        services.AddSingleton(new EventSubscriptionDescriptor {
            ConsumerId = "bench-load-consumer",
            EventType = typeof(JobsLoadEvent),
            Plane = EventPlane.Integration,
            ServiceType = typeof(JobsLoadConsumer),
            InvokeAsync = scenario.Arm == Arm.Outbox
                ? async (_, @event, _, ct) => {
                    recorder.Started(((JobsLoadEvent)@event).Sequence);
                    if (work > TimeSpan.Zero) await Task.Delay(work, ct);
                }
                // What the generator emits for a consumer in the handler form: a failed one throws, so it is delivered again.
                : static async (services, @event, _, ct) => {
                    var result = await services.GetRequiredService<IHandler<JobsLoadEvent, Result<Unit>>>()
                        .HandleAsync((JobsLoadEvent)@event, ct);
                    if (ResultInspection.TryGetError(result, out var error)) throw new EventConsumerFailedException(error);
                }
        });
        if (scenario.Arm == Arm.OutboxAndInbox) {
            services.AddElarionPostgreSqlIdempotency();
            // The inbox stage as the generated pipeline of a consumer composes it: it owns the consumer's transaction, so
            // the inbox row and what the consumer writes commit together.
            services.AddScoped<IHandler<JobsLoadEvent, Result<Unit>>>(sp => new IdempotencyDecorator<JobsLoadEvent, Result<Unit>>(
                new JobsLoadConsumer(recorder, work),
                sp.GetRequiredService<IUnitOfWork>(),
                sp.GetRequiredService<IIdempotencyStore>(),
                sp.GetRequiredService<IIdempotencyKeyAccessor>(),
                new JobsLoadInboxPolicy(),
                null,
                sp.GetRequiredService<IElarionJsonSerialization>().Options,
                sp.GetServices<IUnitOfWorkFailureTranslator>(),
                sp.GetServices<IConcurrencyFailureClassifier>(),
                loggerFactory: sp.GetService<ILoggerFactory>()));
        }

        return services.BuildServiceProvider();
    }

    private static ServiceCollection Node(string connectionString, ProblemLog problems) {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(problems).SetMinimumLevel(LogLevel.Warning));
        services.AddElarionPostgreSql(connectionString);
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.ConfigureElarionJson(options => options.TypeInfoResolvers.Add(JobsLoadJsonContext.Default));
        return services;
    }

    private static async Task MigrateAsync(string connectionString) {
        var services = Node(connectionString, new ProblemLog());
        services.AddElarionOutbox(static options => options.RunDeliveryWorker = false);
        services.AddElarionPostgreSqlIdempotency();
        services.AddElarionJobs(configure: static options => options.RunWorker = false);
        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IMigrationRunner>().MigrateAsync();
    }

    // The claim's clock is each claimed job's start time, taken once per claim under the claim lock, so the jobs of one
    // start time are one claim; a job's end time is its completion.
    private static async Task<JobDrain> DrainOfJobsAsync(string connectionString) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT (SELECT min(started_on_utc) FROM elarion_jobs), (SELECT max(ended_on_utc) FROM elarion_jobs),
                   (SELECT count(*) FROM elarion_jobs WHERE attempt > 1),
                   count(*), count(*) FILTER (WHERE jobs = 1), coalesce(max(jobs), 0)
            FROM (SELECT count(*) AS jobs FROM elarion_jobs GROUP BY worker_id, started_on_utc) claims
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return new JobDrain(
            reader.GetDateTime(1) - reader.GetDateTime(0), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4),
            reader.GetInt64(5));
    }

    private static async Task<string> ServerAsync(string connectionString) {
        var version = await ScalarAsync<string>(connectionString, "SHOW server_version");
        var settings = await ScalarAsync<string>(connectionString,
            """
            SELECT string_agg(name || ' ' || setting, ', ' ORDER BY name) FROM pg_settings
            WHERE name IN ('fsync', 'full_page_writes', 'synchronous_commit', 'max_connections', 'shared_buffers')
            """);
        return $"PostgreSQL {version} ({settings})";
    }

    // The median time of SELECT 1 on one open connection: every statement of a claim, an end or a delivery pays it. After
    // a pause it is what a worker pays that had nothing to send meanwhile.
    private static async Task<double> RoundTripAsync(string connectionString, TimeSpan pause) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT 1", connection);
        var samples = new double[200];
        for (var index = -20; index < samples.Length; index++) {
            if (pause > TimeSpan.Zero) await Task.Delay(pause);

            var before = Stopwatch.GetTimestamp();
            await command.ExecuteScalarAsync();
            if (index >= 0) samples[index] = Stopwatch.GetElapsedTime(before).TotalMilliseconds;
        }

        Array.Sort(samples);
        return Percentile(samples, 0.50);
    }

    // What the handler's wait of 5 ms takes on this machine's timer.
    private static async Task<double> WaitTakesAsync() {
        var before = Stopwatch.GetTimestamp();
        for (var index = 0; index < 100; index++) await Task.Delay(TimeSpan.FromMilliseconds(5));

        return Stopwatch.GetElapsedTime(before).TotalMilliseconds / 100;
    }

    private static async Task ExecuteAsync(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 300 };
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 300 };
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static Task WaitAsync(Func<bool> reached, TimeSpan timeout, Func<string> state) =>
        WaitAsync(() => Task.FromResult(reached()), timeout, state);

    private static async Task WaitAsync(Func<Task<bool>> reached, TimeSpan timeout, Func<string> state) {
        var started = Stopwatch.GetTimestamp();
        while (!await reached()) {
            if (Stopwatch.GetElapsedTime(started) > timeout)
                throw new TimeoutException($"The run did not end within {timeout.TotalSeconds:N0} s: {state()}.");

            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }
    }

    private static double Percentile(double[] sorted, double percentile) =>
        sorted.Length == 0 ? double.NaN : sorted[Math.Max(0, (int)Math.Ceiling(sorted.Length * percentile) - 1)];

    private static string Option(string[] args, string name, string fallback) {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
    }

    private static int Number(string[] args, string name, int fallback) =>
        int.Parse(Option(args, name, fallback.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);

    // One line per row, with the lowest and the highest of its runs.
    private static string Table(List<Scenario> scenarios, List<Measurement> results) {
        var text = new StringBuilder();
        text.AppendLine("| Arm | Work | Nodes | Per second | Claims | Per claim | Claims of one | Empty claims | "
                        + "Largest claim | Start p50 ms | Start p99 ms |");
        text.AppendLine("| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
        foreach (var scenario in scenarios) {
            var runs = results.Where(r => r.Scenario == scenario).ToList();
            text.AppendLine(CultureInfo.InvariantCulture,
                $"| {scenario.ArmName} | {scenario.WorkName} | {scenario.Nodes} | {Range(runs, static r => r.PerSecond, "N0")} | "
                + $"{Range(runs, static r => r.Claims, "N0")} | {Range(runs, static r => r.PerClaim, "N1")} | "
                + $"{Range(runs, static r => r.ShareOfOne, "P0")} | {Range(runs, static r => r.EmptyClaims, "N0")} | "
                + $"{Range(runs, static r => r.LargestClaim, "N0")} | {Range(runs, static r => r.StartP50, "N1")} | "
                + $"{Range(runs, static r => r.StartP99, "N1")} |");
        }

        return text.ToString();
    }

    private static string Range(List<Measurement> runs, Func<Measurement, double> value, string format) {
        var low = runs.Min(value).ToString(format, CultureInfo.InvariantCulture);
        var high = runs.Max(value).ToString(format, CultureInfo.InvariantCulture);
        return low == high ? low : $"{low} to {high}";
    }

    private enum Arm {
        TransactionalJob,
        NoTransactionJob,
        Event,
        Outbox,
        OutboxAndInbox
    }

    private sealed record Scenario(Arm Arm, int WorkMilliseconds, int Nodes) {
        public string ArmName => Arm switch {
            Arm.TransactionalJob => "Job, transactional",
            Arm.NoTransactionJob => "Job, [NoTransaction]",
            Arm.Event => "Event, transactional",
            Arm.Outbox => "Outbox, one consumer",
            _ => "Outbox, inbox, transaction"
        };

        public string WorkName => WorkMilliseconds == 0 ? "none" : $"{WorkMilliseconds} ms";
    }

    private sealed record JobDrain(TimeSpan Elapsed, long Reruns, long WorkingClaims, long ClaimsOfOne, long LargestClaim);

    // Claims counts every claim, WorkingClaims those that took at least one job or event; the average per claim is over
    // every claim.
    private sealed record Measurement(
        Scenario Scenario, int Count, TimeSpan Elapsed, double EnqueuedPerSecond, long Claims, long WorkingClaims,
        long ClaimsOfOne, long LargestClaim, double StartP50, double StartP99, IReadOnlyList<string> Problems) {
        public double PerSecond => Count / Elapsed.TotalSeconds;

        public double PerClaim => Claims == 0 ? 0 : Count / (double)Claims;

        public double ShareOfOne => WorkingClaims == 0 ? 0 : ClaimsOfOne / (double)WorkingClaims;

        public double EmptyClaims => Math.Max(0, Claims - WorkingClaims);

        public string ToRow(int round) => string.Create(CultureInfo.InvariantCulture,
            $"{round}  {Scenario.ArmName,-26} {Scenario.WorkName,-5} {Scenario.Nodes,2} node(s)  {PerSecond,8:N0}/s  "
            + $"{Claims,7:N0} claims  {PerClaim,6:N1} per claim  {ShareOfOne,4:P0} of one  largest {LargestClaim,3}  "
            + $"start p50 {StartP50,7:N1} ms  p99 {StartP99,7:N1} ms  (enqueued at {EnqueuedPerSecond:N0}/s)");
    }
}

/// <summary>When each job or event was enqueued and when its handler started, by its sequence number.</summary>
internal sealed class LoadRecorder(int capacity) {
    private readonly long[] _enqueued = new long[capacity];
    private readonly long[] _started = new long[capacity];
    private int _ran;

    /// <summary>How many handlers started.</summary>
    public int Ran => Volatile.Read(ref _ran);

    public void Enqueued(int sequence) {
        Volatile.Write(ref _enqueued[sequence], Stopwatch.GetTimestamp());
    }

    public void Started(int sequence) {
        Volatile.Write(ref _started[sequence], Stopwatch.GetTimestamp());
        Interlocked.Increment(ref _ran);
    }

    /// <summary>From the enqueue's return to the handler's start; zero for a handler that started before the return.</summary>
    public TimeSpan StartDelay(int sequence) {
        var enqueued = Volatile.Read(ref _enqueued[sequence]);
        var started = Volatile.Read(ref _started[sequence]);
        return started > enqueued ? Stopwatch.GetElapsedTime(enqueued, started) : TimeSpan.Zero;
    }
}

/// <summary>The outbox's claims and processed marks of one run, across its nodes.</summary>
internal sealed class OutboxClaims {
    private long _claims;
    private long _workingClaims;
    private long _claimsOfOne;
    private long _largestClaim;
    private long _processed;
    private long _firstClaim;
    private long _lastProcessed;

    public long Processed => Interlocked.Read(ref _processed);

    public void Claimed(long before, int groups) {
        Interlocked.Increment(ref _claims);
        if (groups == 0) return;

        Interlocked.CompareExchange(ref _firstClaim, before, 0);
        Interlocked.Increment(ref _workingClaims);
        if (groups == 1) Interlocked.Increment(ref _claimsOfOne);
        InterlockedMax(ref _largestClaim, groups);
    }

    public void MarkedProcessed() {
        InterlockedMax(ref _lastProcessed, Stopwatch.GetTimestamp());
        Interlocked.Increment(ref _processed);
    }

    public OutboxDrain Snapshot() => new(
        Stopwatch.GetElapsedTime(Interlocked.Read(ref _firstClaim), Interlocked.Read(ref _lastProcessed)),
        Interlocked.Read(ref _claims), Interlocked.Read(ref _workingClaims), Interlocked.Read(ref _claimsOfOne),
        Interlocked.Read(ref _largestClaim));

    private static void InterlockedMax(ref long target, long value) {
        long seen;
        do {
            seen = Interlocked.Read(ref target);
        } while (value > seen && Interlocked.CompareExchange(ref target, value, seen) != seen);
    }
}

internal sealed record OutboxDrain(TimeSpan Elapsed, long Claims, long WorkingClaims, long ClaimsOfOne, long LargestClaim);

/// <summary>The outbox's store with its claims counted; every call goes to the store unchanged.</summary>
internal sealed class CountingOutboxStore(IOutboxStore inner, OutboxClaims claims) : IOutboxStore {
    public ValueTask AppendAsync(OutboxMessage message, CancellationToken ct) => inner.AppendAsync(message, ct);

    public async ValueTask<IReadOnlyList<OutboxMessage>> ClaimPendingAsync(
        Guid lockId, DateTimeOffset leaseUntil, int batchSize, IReadOnlyCollection<string> heldRoles, CancellationToken ct) {
        var before = Stopwatch.GetTimestamp();
        var claimed = await inner.ClaimPendingAsync(lockId, leaseUntil, batchSize, heldRoles, ct);
        claims.Claimed(before, claimed.Count);
        return claimed;
    }

    public ValueTask<bool> ReleaseClaimAsync(Guid groupId, Guid lockId, CancellationToken ct) =>
        inner.ReleaseClaimAsync(groupId, lockId, ct);

    public async ValueTask<bool> MarkProcessedAsync(Guid groupId, Guid lockId, DateTimeOffset processedOnUtc, CancellationToken ct) {
        var marked = await inner.MarkProcessedAsync(groupId, lockId, processedOnUtc, ct);
        claims.MarkedProcessed();
        return marked;
    }

    public ValueTask<bool> MarkFailedAsync(
        Guid groupId, Guid lockId, string error, DateTimeOffset retryVisibleAfterUtc, CancellationToken ct) =>
        inner.MarkFailedAsync(groupId, lockId, error, retryVisibleAfterUtc, ct);

    public ValueTask<bool> MarkPermanentlyFailedAsync(Guid groupId, Guid lockId, string error, CancellationToken ct) =>
        inner.MarkPermanentlyFailedAsync(groupId, lockId, error, ct);

    public ValueTask<int> PurgeProcessedAsync(DateTimeOffset olderThanUtc, CancellationToken ct) =>
        inner.PurgeProcessedAsync(olderThanUtc, ct);
}

/// <summary>The warnings and errors the nodes of one run logged: a run that logged any is not a clean measurement.</summary>
internal sealed class ProblemLog : ILoggerProvider {
    private readonly Lock _gate = new();
    private readonly List<string> _first = [];
    private int _count;

    public void Add(string line) {
        lock (_gate) {
            _count++;
            if (_first.Count < 3) _first.Add(line);
        }
    }

    public IReadOnlyList<string> Lines() {
        lock (_gate) {
            return _count <= _first.Count
                ? [.. _first]
                : [.. _first, $"and {_count - _first.Count:N0} more warning(s) or error(s)"];
        }
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this);

    public void Dispose() {
        // Nothing to release.
    }

    private sealed class Logger(ProblemLog log) : ILogger {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) {
            if (!IsEnabled(logLevel)) return;

            var message = formatter(state, exception);
            log.Add(exception is null ? $"{logLevel}: {message}" : $"{logLevel}: {message} ({exception.GetType().Name}: {exception.Message})");
        }
    }
}

/// <summary>The job's handler: it notes its start and waits for the run's work time.</summary>
internal sealed class JobsLoadHandler(LoadRecorder recorder, TimeSpan work) : IHandler<JobsLoadCommand, Result> {
    public async ValueTask<Result> HandleAsync(JobsLoadCommand request, CancellationToken ct) {
        recorder.Started(request.Sequence);
        if (work > TimeSpan.Zero) await Task.Delay(work, ct);

        return Result.Success();
    }
}

/// <summary>The consumer in the handler form: it does what the job's handler does.</summary>
internal sealed class JobsLoadConsumer(LoadRecorder recorder, TimeSpan work) : IHandler<JobsLoadEvent, Result<Unit>> {
    public async ValueTask<Result<Unit>> HandleAsync(JobsLoadEvent request, CancellationToken ct) {
        recorder.Started(request.Sequence);
        if (work > TimeSpan.Zero) await Task.Delay(work, ct);

        return Result<Unit>.Success(Unit.Value);
    }
}

/// <summary>The inbox policy the generator emits for a consumer (HandlerRegistrationGenerator.Idempotency, ADR-0022).</summary>
internal sealed class JobsLoadInboxPolicy : IIdempotencyPayloadPolicy<JobsLoadEvent, Result<Unit>> {
    public IdempotencyScope Scope => IdempotencyScope.Consumer;

    public bool KeyRequired => false;

    public bool Fingerprint => false;

    public IdempotencyConflictBehavior ConflictBehavior => IdempotencyConflictBehavior.WaitThenReplay;

    public IdempotencyFailureStorage StoreFailures => IdempotencyFailureStorage.None;

    public TimeSpan Retention => TimeSpan.FromHours(24);

    public string Owner => "bench-load-consumer";

    public string Serialize(Result<Unit> response, JsonSerializerOptions options) {
        return JsonSerializer.Serialize(new StoredResult { Ok = response.IsSuccess },
            ElarionFrameworkJsonContext.Default.StoredResult);
    }

    // Reached by a delivery of a message whose inbox row is complete only; no failure is stored.
    public Result<Unit> Deserialize(string payload, JsonSerializerOptions options) {
        return Result<Unit>.Success(Unit.Value);
    }
}

public sealed record JobsLoadCommand(int Sequence) : ICommand;

public sealed record JobsLoadEvent(int Sequence) : IIntegrationEvent;

[JsonSerializable(typeof(JobsLoadCommand))]
[JsonSerializable(typeof(JobsLoadEvent))]
internal sealed partial class JobsLoadJsonContext : JsonSerializerContext;
