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
/// How the job store reads SQLite's errors: a unique violation, a busy or a locked database, a missing table, from the
/// exceptions Microsoft.Data.Sqlite raises, whose <c>DbException.ErrorCode</c> is the generic <c>E_FAIL</c> and not
/// SQLite's code; and a worker that keeps going, quietly, while another transaction holds the write lock for longer than
/// the driver waits for it (spec 0068, FR-036).
/// </summary>
public sealed class SqliteJobStoreErrorTests(SqliteJobStoreFixture fixture)
    : JobStoreTestBase(fixture), IClassFixture<SqliteJobStoreFixture> {
    private JobTestHost? _host;
    private string? _connectionString;

    [Theory]
    [InlineData("INSERT INTO t (id, k) VALUES (2, 'a')", 2067)] // SQLITE_CONSTRAINT_UNIQUE
    [InlineData("INSERT INTO t (id, k) VALUES (1, 'b')", 1555)] // SQLITE_CONSTRAINT_PRIMARYKEY
    [InlineData("INSERT INTO t (id, k) VALUES (3, 'eX'); INSERT INTO t (id, k) VALUES (4, 'ex')", 2067)] // over an expression
    public async Task AUniqueViolation_IsOne(string sql, int extended) {
        var error = await ErrorOfAsync(sql);

        error.SqliteExtendedErrorCode.Should().Be(extended);
        JobStatements.IsUniqueViolation(error).Should().BeTrue(error.Message);
        IsBusy(error).Should().BeFalse();
    }

    [Fact]
    public async Task AnotherConstraintError_IsNoUniqueViolation() {
        var error = await ErrorOfAsync("INSERT INTO t (id, k) VALUES (5, NULL)");

        error.SqliteErrorCode.Should().Be(19, "NOT NULL is a constraint error too");
        JobStatements.IsUniqueViolation(error).Should().BeFalse();
    }

    [Fact]
    public async Task ABusyDatabase_IsBusy() {
        await using var holder = await OpenAsync();
        await RunAsync(holder, "BEGIN IMMEDIATE");
        await using var other = await OpenAsync(busyTimeoutSeconds: 1);

        var error = await ErrorOfAsync(other, "INSERT INTO t (id, k) VALUES (6, 'z')");

        error.SqliteErrorCode.Should().Be(5);
        IsBusy(error).Should().BeTrue(error.Message);
        JobStatements.IsUniqueViolation(error).Should().BeFalse();
    }

    [Fact]
    public async Task ALockedTable_IsBusy() {
        // SQLITE_LOCKED (6): the same connection drops a table a reader of its own still reads.
        await using var connection = await OpenAsync(busyTimeoutSeconds: 1);
        await using var read = connection.CreateCommand();
        read.CommandText = "SELECT id FROM t";
        await using var reader = await read.ExecuteReaderAsync(Ct);
        (await reader.ReadAsync(Ct)).Should().BeTrue();

        var error = await ErrorOfAsync(connection, "DROP TABLE t");

        error.SqliteErrorCode.Should().Be(6);
        IsBusy(error).Should().BeTrue(error.Message);
    }

    [Fact]
    public async Task AMissingTable_IsOne() {
        var error = await ErrorOfAsync("SELECT * FROM missing");

        JobStatements.IsMissingTableOrColumn(error).Should().BeTrue();
        JobStatements.IsUniqueViolation(error).Should().BeFalse();
        IsBusy(error).Should().BeFalse();
    }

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

        await HoldWriteLockAsync(node, TestTimings.Short.LeaseDuration * 3);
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
            await Task.Delay(TestTimings.Short.LeaseDuration * 3, call.Token);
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
    public async Task Spec0068_FR036_APurgeThatMeetsABusyDatabase_IsWaitedOut_WithoutAWarningOrAnError() {
        // A purge in every round of the loop, so one falls inside the window in which another transaction holds the write
        // lock longer than the driver waits for it: a round lasts three seconds at most (a claim and a purge that wait
        // a second each, and the polling interval), the window six.
        await using var node = await NodeWithBusyTimeoutAsync(static services =>
            services.AddSingleton(TestTimings.Short with { PurgeInterval = TimeSpan.FromMilliseconds(10) }));

        await HoldWriteLockAsync(node, TimeSpan.FromSeconds(6));

        node.Logs.Has(LogLevel.Debug, "The job purge waited for a busy database.").Should()
            .BeTrue("a purge met the busy database: " + Logs(node, LogLevel.Debug));
        node.Logs.Entries.Should().NotContain(static entry => entry.Level >= LogLevel.Warning, Logs(node));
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

    // A database file with a table that has a unique index, one over an expression, and a NOT NULL column.
    private async Task<SqliteConnection> OpenAsync(int? busyTimeoutSeconds = null) {
        if (_connectionString is null) {
            _host = await HostAsync();
            _connectionString = ((SqliteStoreTestHost)_host.Inner).ConnectionString;
            await using var setup = new SqliteConnection(_connectionString);
            await setup.OpenAsync(Ct);
            await RunAsync(setup, """
                                  CREATE TABLE t (id INTEGER PRIMARY KEY, k TEXT NOT NULL);
                                  CREATE UNIQUE INDEX ux_t_k ON t (k);
                                  CREATE UNIQUE INDEX ux_t_lower ON t (lower(k)) WHERE k LIKE 'e%';
                                  INSERT INTO t (id, k) VALUES (1, 'a');
                                  """);
        }

        var builder = new SqliteConnectionStringBuilder(_connectionString);
        if (busyTimeoutSeconds is { } seconds) builder.DefaultTimeout = seconds;
        var connection = new SqliteConnection(builder.ConnectionString);
        await connection.OpenAsync(Ct);
        return connection;
    }

    // The job store's reading of a busy database, with the classifiers a SQLite host registers, as its worker asks it.
    private bool IsBusy(Exception error) {
        return JobStatements.IsSqliteBusy(error, [.. _host!.Services.GetServices<IConcurrencyFailureClassifier>()]);
    }

    private async Task<SqliteException> ErrorOfAsync(string sql) {
        await using var connection = await OpenAsync();
        return await ErrorOfAsync(connection, sql);
    }

    private static async Task<SqliteException> ErrorOfAsync(SqliteConnection connection, string sql) {
        var run = () => RunAsync(connection, sql);
        return (await run.Should().ThrowAsync<SqliteException>()).Which;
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
