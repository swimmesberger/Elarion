using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Jobs;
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
        await using var node = await NodeWithBusyTimeoutAsync();
        var tag = Tag();
        Script.On(tag, async call => {
            await Script.GateAsync(tag, call.Token);
            return Result.Success();
        });
        var running = await node.EnqueueAsync(new NoTransactionJob(tag));
        await node.WaitForStateAsync(running.Id, JobState.Running);
        // Due while the lock is held, so a claim meets it too.
        var due = await node.EnqueueAsync(new PlainJob(Tag()), new JobOptions { Delay = TimeSpan.FromSeconds(1) });

        await HoldWriteLockAsync(node, TimeSpan.FromSeconds(6));
        await node.WaitForStateAsync(due.Id, JobState.Succeeded);
        Script.Release(tag);

        var done = await node.WaitForAsync(running.Id, static job => job.State is not (JobState.Running or JobState.Waiting));
        done.State.Should().Be(JobState.Succeeded, Logs(node));
        done.Attempts.Should().Be(1, Logs(node));
        (await LossesAsync(node, running.Id)).Should().Be(0, Logs(node));
        node.Logs.Entries.Should().NotContain(static entry => entry.Level >= LogLevel.Error, Logs(node));
        node.Logs.Has(LogLevel.Debug, "busy database").Should().BeTrue("the busy database was met and waited out");
    }

    [Fact]
    public async Task Spec0068_FR036_AJobsTransactionLongerThanTheBusyTimeout_FinishesInItsFirstAttempt() {
        // The job's own transaction holds the write lock; its worker's renewal fails with SQLITE_BUSY meanwhile, which is
        // no reason to cancel the run that holds the lock.
        await using var node = await NodeWithBusyTimeoutAsync();
        var tag = Tag();
        Script.On(tag, async call => {
            await call.WriteRowAsync();
            await Task.Delay(TimeSpan.FromSeconds(6), call.Token);
            return Result.Success();
        });

        var job = await node.EnqueueAsync(new PlainJob(tag));

        var done = await node.WaitForAsync(job.Id, static job => job.State is not (JobState.Running or JobState.Waiting));
        done.State.Should().Be(JobState.Succeeded, Logs(node));
        done.Attempts.Should().Be(1, Logs(node));
        (await LossesAsync(node, job.Id)).Should().Be(0, Logs(node));
        Script.CallsOf(tag).Should().HaveCount(1, Logs(node));
        (await node.CountBusinessRowsAsync(tag)).Should().Be(1);
        node.Logs.Has(LogLevel.Debug, "busy database").Should().BeTrue("the busy database was met and waited out");
    }

    [Fact]
    public async Task Spec0068_FR036_TheEndOfAJobThatMeetsABusyDatabase_IsWrittenAgain_WithoutAWarning() {
        await using var node = await NodeWithBusyTimeoutAsync();
        var tag = Tag();
        Script.On(tag, async call => {
            await Script.GateAsync(tag, call.Token);
            return Result.Success();
        });
        var job = await node.EnqueueAsync(new NoTransactionJob(tag));
        await node.WaitForStateAsync(job.Id, JobState.Running);

        // The handler returns while another transaction holds the write lock: the end waits a second, meets the busy
        // database, and is written again while the lease holds, until the lock is let go.
        await using (var holder = await BeginWriteLockAsync(node)) {
            Script.Release(tag);
            await Wait.UntilAsync(() => node.Logs.Has(LogLevel.Debug, "waited for a busy database; trying again"),
                TimeSpan.FromSeconds(30), () => Logs(node, LogLevel.Debug));
            await RunAsync(holder, "COMMIT");
        }

        var done = await node.WaitForAsync(job.Id, static job => job.State is not (JobState.Running or JobState.Waiting));
        done.State.Should().Be(JobState.Succeeded, Logs(node));
        done.Attempts.Should().Be(1, Logs(node));
        node.Logs.Entries.Should().NotContain(static entry => entry.Level >= LogLevel.Warning, Logs(node));
    }

    private static async Task RunAsync(SqliteConnection connection, string sql) {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }

    // A node on a fresh database whose connections wait one second for SQLite's write lock, its debug logs kept.
    private async Task<JobTestHost> NodeWithBusyTimeoutAsync(Action<IServiceCollection>? configure = null) {
        var first = await HostAsync();
        var builder = new SqliteConnectionStringBuilder(((SqliteStoreTestHost)first.Inner).ConnectionString) {
            DefaultTimeout = 1
        };
        var node = new JobTestHost(Fixture, new SqliteStoreTestHost(StoreHost.Sql, builder.ConnectionString,
            services => {
                JobStoreRegistration.Add(services, StoreHost.Sql, Script);
                // The worker says at debug level that it waited out a busy database.
                services.AddLogging(static logging => logging.SetMinimumLevel(LogLevel.Debug));
                configure?.Invoke(services);
            }), Script);
        await node.StartWorkerAsync();
        return node;
    }

    // Another process's transaction that writes and holds SQLite's write lock for duration.
    private static async Task HoldWriteLockAsync(JobTestHost node, TimeSpan duration) {
        await using var connection = new SqliteConnection(((SqliteStoreTestHost)node.Inner).ConnectionString);
        await connection.OpenAsync(Ct);
        await RunAsync(connection, "BEGIN IMMEDIATE");
        await RunAsync(connection, $"INSERT INTO store_demo_rows (id, tag) VALUES ('{Guid.NewGuid():N}', 'busy')");
        await Task.Delay(duration, Ct);
        await RunAsync(connection, "COMMIT");
    }

    // Another process's transaction that has written and holds SQLite's write lock until the caller commits it.
    private static async Task<SqliteConnection> BeginWriteLockAsync(JobTestHost node) {
        var connection = new SqliteConnection(((SqliteStoreTestHost)node.Inner).ConnectionString);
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
}
