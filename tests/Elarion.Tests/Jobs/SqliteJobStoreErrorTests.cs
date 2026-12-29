using System.Data;
using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Jobs;
using Elarion.Queues;
using Elarion.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// A worker on SQLite keeps going, quietly, while another transaction holds the write lock for longer than the driver waits
/// for it (spec 0068, FR-036).
/// </summary>
public sealed class SqliteJobStoreErrorTests(SqliteJobStoreFixture fixture)
    : JobStoreTestBase(fixture), IClassFixture<SqliteJobStoreFixture> {
    [Fact]
    public async Task Spec0068_FR036_AnotherTransactionLongerThanTheBusyTimeout_NeitherLogsAnErrorNorTakesARunningJob() {
        // The driver gives up waiting for the write lock after a second here (thirty by default), well inside the lease:
        // the renewal and the claim then fail with SQLITE_BUSY, which the worker waits out as it waits out the lock.
        var host = await HostAsync();
        await using var node = await ImpatientNodeAsync(host);
        var tag = Tag();
        Script.On(tag, async call => {
            await Script.GateAsync(tag, call.Token);
            return Result.Success();
        });
        var running = await host.EnqueueAsync(new NoTransactionJob(tag));
        await host.WaitForStateAsync(running.Id, JobState.Running);
        // Due while the lock is held, so a claim meets it too.
        var due = await host.EnqueueAsync(new PlainJob(Tag()), new JobOptions { Delay = TimeSpan.FromSeconds(1) });

        await HoldWriteLockAsync(host, TimeSpan.FromSeconds(6));
        await host.WaitForStateAsync(due.Id, JobState.Succeeded);
        Script.Release(tag);

        var done = await host.WaitForAsync(running.Id, static job => job.State is not (JobState.Running or JobState.Waiting));
        done.State.Should().Be(JobState.Succeeded, Logs(node));
        done.Attempts.Should().Be(1, Logs(node));
        (await LossesAsync(host, running.Id)).Should().Be(0, Logs(node));
        node.Logs.Entries.Should().NotContain(static entry => entry.Level >= LogLevel.Error, Logs(node));
        node.Logs.Has(LogLevel.Debug, "busy database").Should().BeTrue("the busy database was met and waited out");
    }

    [Fact]
    public async Task Spec0068_FR036_AJobsTransactionLongerThanTheBusyTimeout_FinishesInItsFirstAttempt() {
        // The job's own transaction holds the write lock; its worker's renewal fails with SQLITE_BUSY meanwhile, which is
        // no reason to cancel the run that holds the lock.
        var host = await HostAsync();
        await using var node = await ImpatientNodeAsync(host);
        var tag = Tag();
        Script.On(tag, async call => {
            await call.WriteRowAsync();
            await Task.Delay(TimeSpan.FromSeconds(6), call.Token);
            return Result.Success();
        });

        var job = await host.EnqueueAsync(new PlainJob(tag));

        var done = await host.WaitForAsync(job.Id, static job => job.State is not (JobState.Running or JobState.Waiting));
        done.State.Should().Be(JobState.Succeeded, Logs(node));
        done.Attempts.Should().Be(1, Logs(node));
        (await LossesAsync(host, job.Id)).Should().Be(0, Logs(node));
        Script.CallsOf(tag).Should().HaveCount(1, Logs(node));
        (await host.CountBusinessRowsAsync(tag)).Should().Be(1);
        node.Logs.Has(LogLevel.Debug, "busy database").Should().BeTrue("the busy database was met and waited out");
    }

    [Fact]
    public async Task Spec0068_FR036_TheEndOfAJobThatMeetsABusyDatabase_IsWrittenAgain_WithoutAWarning() {
        var host = await HostAsync();
        await using var node = await ImpatientNodeAsync(host);
        var tag = Tag();
        Script.On(tag, async call => {
            await Script.GateAsync(tag, call.Token);
            return Result.Success();
        });
        var job = await host.EnqueueAsync(new NoTransactionJob(tag));
        await host.WaitForStateAsync(job.Id, JobState.Running);

        // The handler returns while another transaction holds the write lock: the end waits a second, meets the busy
        // database, and is written again while the lease holds, until the lock is let go.
        await using (var holder = await BeginWriteLockAsync(host)) {
            Script.Release(tag);
            await Wait.UntilAsync(() => node.Logs.Has(LogLevel.Debug, "waited for a busy database; trying again"),
                TimeSpan.FromSeconds(30), () => Logs(node, LogLevel.Debug));
            await RunAsync(holder, "COMMIT");
        }

        var done = await host.WaitForAsync(job.Id, static job => job.State is not (JobState.Running or JobState.Waiting));
        done.State.Should().Be(JobState.Succeeded, Logs(node));
        done.Attempts.Should().Be(1, Logs(node));
        node.Logs.Entries.Should().NotContain(static entry => entry.Level >= LogLevel.Warning, Logs(node));
    }

    [Fact]
    public async Task Spec0068_FR036_JobsThatHoldTheFileOneAfterTheOther_KeepTheLeaseOfTheirWorker() {
        // Ten runs at a time wait for the one writer's place, and so does the renewal of their worker's lease, in no order: it
        // may wait for many leases, while the worker ends one job after the other.
        var host = await HostAsync();
        Script.Default = static async call => {
            await call.WriteRowAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(150), call.Token);
            return Result.Success();
        };
        List<Guid> ids = [];
        for (var number = 0; number < 60; number++) ids.Add((await host.EnqueueAsync(new PlainJob(Tag()))).Id);
        await host.StartWorkerAsync();
        await Wait.UntilAsync(async () =>
            await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE state = {"open"}") == 0, TimeSpan.FromSeconds(90));

        foreach (var id in ids) {
            var done = await host.GetAsync(id);
            done.State.Should().Be(JobState.Succeeded, Logs(host));
            done.Attempts.Should().Be(1, Logs(host));
        }

        host.Logs.Entries.Should().NotContain(static entry => entry.Level >= LogLevel.Warning, Logs(host));
    }

    [Fact]
    public async Task TheEndsOfJobsThatEndTogether_AskForTheFileOneAfterTheOther() {
        // The driver asks for a busy file every 150 milliseconds. Ends that ask at the same time keep each other from it, although
        // each needs it for a millisecond only.
        const int jobs = 12;
        CountedConnections? connections = null;
        var host = await HostAsync(configure: services => {
            // Nothing but the ends writes: the worker renews its lease every fifth of it.
            services.Configure<QueuesOptions>(static options => (options.MaxConcurrency, options.LeaseDuration) = (jobs, TimeSpan.FromHours(3)));
            var sqlite = services.Last(static service => service.ServiceType == typeof(DbDataSource));
            services.AddSingleton<DbDataSource>(provider => connections = new CountedConnections((DbDataSource)sqlite.ImplementationFactory!(provider)));
        });
        var held = 0;
        Script.Default = async call => {
            Interlocked.Increment(ref held);
            await Script.GateAsync("all", call.Token);
            return Result.Success();
        };
        for (var number = 0; number < jobs; number++) await host.EnqueueAsync(new NoTransactionJob(Tag()));
        await host.Worker.PollOnceAsync(Ct);
        await Wait.UntilAsync(() => Volatile.Read(ref held) == jobs, describe: Diagnostics);

        await using (var holder = await BeginWriteLockAsync(host)) {
            connections!.StartCounting();
            Script.Release("all");
            await Wait.UntilAsync(() => connections.Most > 0, describe: Diagnostics);
            // Time for the others to ask as well.
            await Task.Delay(TimeSpan.FromMilliseconds(500), Ct);
            await RunAsync(holder, "COMMIT");
        }

        await Wait.UntilAsync(() => host.Worker.RunningCount == 0, describe: Diagnostics);
        connections.Most.Should().BeLessThan(3, "one end asks at a time, and the upkeep may read beside it");
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE state = {"succeeded"}")).Should().Be(jobs, Logs(host));
    }

    private static async Task RunAsync(SqliteConnection connection, string sql) {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }

    // Another node of the host, its worker started, whose connections wait one second for SQLite's write lock, its debug logs
    // kept. Only the worker is to meet the busy database: a test writes, reads and holds the lock through the host, whose
    // connections wait as long as an application's.
    private async Task<JobTestHost> ImpatientNodeAsync(JobTestHost host) {
        var builder = new SqliteConnectionStringBuilder(((SqliteStoreTestHost)host.Inner).ConnectionString) {
            DefaultTimeout = 1
        };
        var node = new JobTestHost(Fixture, new SqliteStoreTestHost(StoreHost.Sql, builder.ConnectionString,
            services => {
                JobStoreRegistration.Add(services, StoreHost.Sql, Script);
                // The worker says at debug level that it waited out a busy database.
                services.AddLogging(static logging => logging.SetMinimumLevel(LogLevel.Debug));
            }), Script);
        await node.StartWorkerAsync();
        return node;
    }

    // Another process's transaction that writes and holds SQLite's write lock for duration.
    private static async Task HoldWriteLockAsync(JobTestHost host, TimeSpan duration) {
        await using var connection = new SqliteConnection(((SqliteStoreTestHost)host.Inner).ConnectionString);
        await connection.OpenAsync(Ct);
        await RunAsync(connection, "BEGIN IMMEDIATE");
        await RunAsync(connection, $"INSERT INTO store_demo_rows (id, tag) VALUES ('{Guid.NewGuid():N}', 'busy')");
        await Task.Delay(duration, Ct);
        await RunAsync(connection, "COMMIT");
    }

    // Another process's transaction that has written and holds SQLite's write lock until the caller commits it.
    private static async Task<SqliteConnection> BeginWriteLockAsync(JobTestHost host) {
        var connection = new SqliteConnection(((SqliteStoreTestHost)host.Inner).ConnectionString);
        await connection.OpenAsync(Ct);
        await RunAsync(connection, "BEGIN IMMEDIATE");
        await RunAsync(connection, $"INSERT INTO store_demo_rows (id, tag) VALUES ('{Guid.NewGuid():N}', 'busy')");
        return connection;
    }

    private static string Logs(JobTestHost node, LogLevel from = LogLevel.Information) {
        return string.Join(Environment.NewLine,
            node.Logs.Entries.Where(entry => entry.Level >= from)
                .Select(static entry => $"{entry.Level}: {entry.Message}"));
    }

    /// <summary>The host's connections, and how many of them were open at once since the test asked.</summary>
    private sealed class CountedConnections(DbDataSource inner) : DbDataSource {
        private readonly Lock _gate = new();
        private int _open;
        private int _before;
        private int _most;

        public override string ConnectionString => inner.ConnectionString;

        public int Most {
            get {
                lock (_gate) return _most - _before;
            }
        }

        public void StartCounting() {
            lock (_gate) _before = _most = _open;
        }

        protected override DbConnection CreateDbConnection() {
            var connection = inner.CreateConnection();
            connection.StateChange += (_, change) => {
                lock (_gate) {
                    if (change.CurrentState == ConnectionState.Open) _most = Math.Max(_most, ++_open);
                    else if (change.OriginalState == ConnectionState.Open) _open--;
                }
            };
            return connection;
        }
    }
}
