using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// <see cref="UnitOfWorkEachInTransactionExtensions.RunEachInTransactionAsync{TItem}"/> on the SQL session (spec 0015):
/// every item commits or rolls back on its own, a failing one is logged and does not stop the run, a cancellation ends
/// it, and an open transaction is refused. The same scenarios run on PostgreSQL and on SQLite.
/// </summary>
public abstract class SqlRunEachInTransactionTests {
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    private protected abstract SqlSession NewSession();

    protected abstract void SkipIfUnavailable();

    protected static Task InsertAsync(ISqlSession session, Guid id, CancellationToken ct) {
        return session.InsertAsync(new SqlWidget { Id = id, Name = "item" }, ct);
    }

    /// <summary>Which of <paramref name="ids"/> are committed, read on a session of its own.</summary>
    protected async Task<List<Guid>> StoredAsync(params Guid[] ids) {
        await using var session = NewSession();
        List<Guid> stored = [];
        foreach (var id in ids)
            if (await session.QueryFirstOrDefaultAsync<SqlWidget>(
                    $"SELECT id, name FROM sql_widgets WHERE id = {id}", Ct) is not null)
                stored.Add(id);
        return stored;
    }

    protected static Guid[] NewIds(int count) {
        return [.. Enumerable.Range(0, count).Select(_ => Guid.CreateVersion7())];
    }

    [Fact]
    public async Task EachItem_CommitsOnItsOwn_AndAFailureOrSkipRollsBackOnlyThatItem() {
        SkipIfUnavailable();
        var ids = NewIds(4);
        var logger = new ErrorRecordingLogger();

        await using var session = NewSession();
        IUnitOfWork unitOfWork = session;
        var result = await unitOfWork.RunEachInTransactionAsync(ids, async (id, ct) => {
            await InsertAsync(session, id, ct);
            if (id == ids[1]) throw new InvalidOperationException("boom");
            return id != ids[2];
        }, logger, Ct);

        result.Should().Be(new EachInTransactionResult { Committed = 2, Skipped = 1, Failed = 1 });
        result.Total.Should().Be(4);
        unitOfWork.IsOpen.Should().BeFalse();
        logger.Errors.Should().ContainSingle()
            .Which.Should().Match<(string Message, Exception? Exception)>(e =>
                e.Message.Contains(ids[1].ToString()) && e.Exception is InvalidOperationException);
        (await StoredAsync(ids)).Should().Equal(ids[0], ids[3]);
    }

    [Fact]
    public async Task AStatementTheDatabaseRefuses_FailsItsItemOnly() {
        SkipIfUnavailable();
        var ids = NewIds(2);

        await using var session = NewSession();
        // The same primary key twice: on PostgreSQL the refused insert also aborts the item's transaction.
        var result = await ((IUnitOfWork)session).RunEachInTransactionAsync(
            [ids[0], ids[0], ids[1]],
            async (id, ct) => {
                await InsertAsync(session, id, ct);
                return true;
            },
            new ErrorRecordingLogger(), Ct);

        result.Should().Be(new EachInTransactionResult { Committed = 2, Skipped = 0, Failed = 1 });
        (await StoredAsync(ids)).Should().Equal(ids);
    }

    [Fact]
    public async Task Cancellation_RollsTheCurrentItemBack_AndIsRethrownNotLogged() {
        SkipIfUnavailable();
        var ids = NewIds(3);
        var logger = new ErrorRecordingLogger();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        await using var session = NewSession();
        IUnitOfWork unitOfWork = session;
        List<Guid> reached = [];
        var run = () => unitOfWork.RunEachInTransactionAsync(ids, async (id, ct) => {
            reached.Add(id);
            await InsertAsync(session, id, ct);
            if (id == ids[1]) {
                await cts.CancelAsync();
                ct.ThrowIfCancellationRequested();
            }

            return true;
        }, logger, cts.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        reached.Should().Equal(ids[0], ids[1]);
        logger.Errors.Should().BeEmpty();
        unitOfWork.IsOpen.Should().BeFalse();
        (await StoredAsync(ids)).Should().Equal(ids[0]);
    }

    [Fact]
    public async Task ACancellationThatIsNotTheRuns_IsAFailureOfItsItem() {
        SkipIfUnavailable();
        var ids = NewIds(2);

        await using var session = NewSession();
        var result = await ((IUnitOfWork)session).RunEachInTransactionAsync(ids, async (id, ct) => {
            await InsertAsync(session, id, ct);
            // What a timeout of the work's own looks like.
            return id == ids[0] ? throw new OperationCanceledException("the call timed out") : true;
        }, new ErrorRecordingLogger(), Ct);

        result.Should().Be(new EachInTransactionResult { Committed = 1, Skipped = 0, Failed = 1 });
        (await StoredAsync(ids)).Should().Equal(ids[1]);
    }

    [Fact]
    public async Task AnOpenUnitOfWork_IsRefused_BeforeAnyItemRuns() {
        SkipIfUnavailable();

        await using var session = NewSession();
        IUnitOfWork unitOfWork = session;
        await using var open = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        var reached = 0;
        var run = () => unitOfWork.RunEachInTransactionAsync(NewIds(1), (_, _) => {
            reached++;
            return ValueTask.FromResult(true);
        }, new ErrorRecordingLogger(), Ct);

        (await run.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*already has one*");
        reached.Should().Be(0);
        unitOfWork.IsOpen.Should().BeTrue("the caller's transaction is left as it was");
    }

    [Fact]
    public async Task ACommitThatFails_CountsAsFailed_AndTheRunContinues() {
        var logger = new ErrorRecordingLogger();
        var unitOfWork = new FailingCommitUnitOfWork();

        var result = await unitOfWork.RunEachInTransactionAsync(
            [1, 2, 3], (_, _) => ValueTask.FromResult(true), logger, Ct);

        result.Should().Be(new EachInTransactionResult { Committed = 2, Skipped = 0, Failed = 1 });
        logger.Errors.Should().ContainSingle().Which.Message.Should().Contain("item 1");
        unitOfWork.Resets.Should().Be(4, "what the scope holds is discarded before the first item and after every one");
    }

    [Fact]
    public async Task Spec0152_FR005_AParticipantWithUnwrittenWork_IsRefusedByName_BeforeAnyItemRuns() {
        SkipIfUnavailable();
        var participant = new HoldingParticipant { PendingChanges = "ShopContext" };

        await using var session = NewSession();
        session.Enlist(participant);
        var reached = 0;
        var run = () => ((IUnitOfWork)session).RunEachInTransactionAsync(NewIds(1), (_, _) => {
            reached++;
            return ValueTask.FromResult(true);
        }, new ErrorRecordingLogger(), Ct);

        (await run.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*ShopContext has unsaved changes*");
        reached.Should().Be(0);
        participant.Log.Should().BeEmpty("nothing was written and nothing was discarded");
    }

    [Fact]
    public async Task Spec0152_FR005_AParticipant_IsResetBeforeTheFirstItemBegins() {
        SkipIfUnavailable();
        var participant = new HoldingParticipant();

        await using var session = NewSession();
        session.Enlist(participant);
        await ((IUnitOfWork)session).RunEachInTransactionAsync(
            NewIds(2), (_, _) => ValueTask.FromResult(true), new ErrorRecordingLogger(), Ct);

        participant.Log.Should().Equal("reset", "join", "flush", "leave", "reset", "join", "flush", "leave", "reset");
    }

    /// <summary>A participant that records what the session asks of it.</summary>
    private sealed class HoldingParticipant : ISqlSessionParticipant {
        public List<string> Log { get; } = [];

        public string? PendingChanges { get; init; }

        public void Join(DbTransaction transaction) {
            Log.Add("join");
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken) {
            Log.Add("flush");
            return ValueTask.CompletedTask;
        }

        public ValueTask LeaveAsync(bool committed, CancellationToken cancellationToken) {
            Log.Add("leave");
            return ValueTask.CompletedTask;
        }

        public ValueTask SavepointAsync(SqlSavepointAction action, string name, CancellationToken cancellationToken) {
            Log.Add("savepoint");
            return ValueTask.CompletedTask;
        }

        public ValueTask ResetAsync(CancellationToken cancellationToken) {
            Log.Add("reset");
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A unit of work whose first commit fails, as a deferred constraint does at <c>COMMIT</c>.</summary>
    private sealed class FailingCommitUnitOfWork : IUnitOfWork {
        private int _commits;

        public int Resets { get; private set; }

        public ValueTask<IUnitOfWorkScope> BeginAsync(UnitOfWorkOptions options, CancellationToken ct) {
            return ValueTask.FromResult<IUnitOfWorkScope>(new Scope(this));
        }

        public ValueTask ResetAsync(CancellationToken ct) {
            Resets++;
            return ValueTask.CompletedTask;
        }

        private sealed class Scope(FailingCommitUnitOfWork owner) : IUnitOfWorkScope {
            public ValueTask CommitAsync(CancellationToken ct) {
                return ++owner._commits == 1
                    ? throw new InvalidOperationException("deferred constraint")
                    : ValueTask.CompletedTask;
            }

            public ValueTask RollbackAsync(CancellationToken ct) {
                return ValueTask.CompletedTask;
            }

            public ValueTask CreateSavepointAsync(string name, CancellationToken ct) {
                return ValueTask.CompletedTask;
            }

            public ValueTask RollbackToSavepointAsync(string name, CancellationToken ct) {
                return ValueTask.CompletedTask;
            }

            public ValueTask DisposeAsync() {
                return ValueTask.CompletedTask;
            }
        }
    }
}

/// <summary>The scenarios on PostgreSQL (Testcontainers), and what a lost connection does to a run.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlRunEachInTransactionTests(PostgreSqlSqlSessionFixture fixture)
    : SqlRunEachInTransactionTests, IClassFixture<PostgreSqlSqlSessionFixture> {
    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(fixture.DataSource));
    }

    protected override void SkipIfUnavailable() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
    }

    [Fact]
    public async Task ALostConnection_FailsItsItemOnly_BecauseTheSessionOpensItAgain() {
        SkipIfUnavailable();
        var ids = NewIds(3);
        var logger = new ErrorRecordingLogger();

        await using var session = NewSession();
        var result = await ((IUnitOfWork)session).RunEachInTransactionAsync(ids, async (id, ct) => {
            await InsertAsync(session, id, ct);
            if (id == ids[1]) await session.ExecuteAsync($"SELECT pg_terminate_backend(pg_backend_pid())", ct);
            return true;
        }, logger, Ct);

        result.Should().Be(new EachInTransactionResult { Committed = 2, Skipped = 0, Failed = 1 });
        logger.Errors.Should().ContainSingle();
        (await StoredAsync(ids)).Should().Equal(ids[0], ids[2]);
    }
}

/// <summary>The scenarios on SQLite, on a database file per test.</summary>
public sealed class SqliteRunEachInTransactionTests : SqlRunEachInTransactionTests, IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_each_" + Guid.CreateVersion7().ToString("N") + ".db");

    private string ConnectionString =>
        new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ConnectionString;

    public SqliteRunEachInTransactionTests() {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE sql_widgets (id TEXT PRIMARY KEY, name TEXT NOT NULL);";
        command.ExecuteNonQuery();
    }

    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(new SqliteDataSource(ConnectionString)));
    }

    protected override void SkipIfUnavailable() {
    }

    public void Dispose() {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _path, _path + "-journal", _path + "-wal", _path + "-shm" })
            if (File.Exists(file))
                File.Delete(file);
    }
}
