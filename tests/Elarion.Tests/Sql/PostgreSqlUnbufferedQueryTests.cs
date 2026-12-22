using System.Diagnostics;
using System.Transactions;
using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Npgsql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// <c>QueryUnbufferedAsync</c> left before the end of its result against real PostgreSQL. Disposing an Npgsql reader
/// reads every row that is left, so an early exit cancels the command when no transaction is open: the server stops
/// producing rows and the connection is usable at once. Inside a transaction a cancelled statement would abort the
/// caller's transaction, so there the rest of the result is read instead. Each query draws one value of a sequence per
/// row it produces, which shows how many rows the server produced without timing the call.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlUnbufferedQueryTests(PostgreSqlSqlSessionFixture fixture)
    : IClassFixture<PostgreSqlSqlSessionFixture> {
    // Far more than the socket buffers between the two processes hold, and seconds of reading.
    private const long Total = 3_000_000;
    private const int Taken = 10;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(fixture.DataSource));
    }

    private async Task<string> NewCounterAsync() {
        var name = $"unbuffered_{Guid.CreateVersion7():N}";
        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand($"CREATE SEQUENCE {name}", connection);
        await command.ExecuteNonQueryAsync(Ct);
        return name;
    }

    // The rows the server produced so far: each drew one value of the counter.
    private async Task<long> ProducedAsync(string counter) {
        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            $"SELECT CASE WHEN is_called THEN last_value ELSE 0 END FROM {counter}", connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    // The set-returning function in a subquery's select list streams its values; in FROM it would be materialized
    // before the first row.
    private static IAsyncEnumerable<SqlStreamedNumber> Counting(ISqlSession db, string counter) {
        return db.QueryUnbufferedAsync<SqlStreamedNumber>(
            $"SELECT nextval({counter}::regclass) AS n FROM (SELECT generate_series(1, {Total}) AS g) AS s", Ct);
    }

    private static async Task<int> TakeAsync(ISqlSession db, string counter) {
        var read = 0;
        await foreach (var _ in Counting(db, counter))
            if (++read == Taken)
                break;

        return read;
    }

    private static async Task<long> SelectOneAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction = null) {
        await using var command = new NpgsqlCommand("SELECT 1::bigint", connection, transaction);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static void Report(string name, TimeSpan elapsed, long produced) {
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{name}: early exit after {Taken} of {Total:N0} rows took {elapsed.TotalMilliseconds:N0} ms; " +
            $"the server produced {produced:N0} rows");
    }

    [Fact]
    public async Task Break_OnAnOpenConnection_CancelsTheCommandAndLeavesTheConnectionUsable() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var counter = await NewCounterAsync();
        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(Ct);
        var db = connection.AsSqlSession();

        var watch = Stopwatch.StartNew();
        var read = await TakeAsync(db, counter);
        watch.Stop();

        var produced = await ProducedAsync(counter);
        Report(nameof(Break_OnAnOpenConnection_CancelsTheCommandAndLeavesTheConnectionUsable), watch.Elapsed, produced);
        read.Should().Be(Taken);
        produced.Should().BeLessThan(Total / 2, "the cancelled command stops the server before the end of the result");
        (await SelectOneAsync(connection)).Should().Be(1);
    }

    [Fact]
    public async Task Take_OnTheScopedSession_CancelsTheCommandAndLeavesTheSessionUsable() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var counter = await NewCounterAsync();
        await using var session = NewSession();

        var watch = Stopwatch.StartNew();
        var rows = await Counting(session, counter).Take(Taken).ToListAsync(Ct);
        watch.Stop();

        var produced = await ProducedAsync(counter);
        Report(nameof(Take_OnTheScopedSession_CancelsTheCommandAndLeavesTheSessionUsable), watch.Elapsed, produced);
        rows.Select(r => r.N).Should().Equal(Enumerable.Range(1, Taken).Select(i => (long)i));
        produced.Should().BeLessThan(Total / 2, "the cancelled command stops the server before the end of the result");
        var id = Guid.CreateVersion7();
        await session.InsertAsync(new SqlWidget { Id = id, Name = "after an early exit" }, Ct);
        (await session.QuerySingleOrDefaultAsync<SqlWidget>($"{SqlWidget.Select} WHERE id = {id}", Ct))!.Name
            .Should().Be("after an early exit");
    }

    [Fact]
    public async Task Break_OnAClosedConnection_ReturnsAUsableConnectionToThePool() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var counter = await NewCounterAsync();
        // One physical connection: the next open gets the one the early exit returned.
        var builder = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) {
            MaxPoolSize = 1, ApplicationName = counter
        };
        await using var connection = new NpgsqlConnection(builder.ConnectionString);

        var read = await TakeAsync(connection.AsSqlSession(), counter);

        read.Should().Be(Taken);
        connection.State.Should().Be(System.Data.ConnectionState.Closed, "the call closes what it opened");
        (await ProducedAsync(counter)).Should().BeLessThan(Total / 2);
        await connection.OpenAsync(Ct);
        (await SelectOneAsync(connection)).Should().Be(1);
    }

    [Fact]
    public async Task ExceptionInTheLoop_PropagatesAndCancelsTheCommand() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var counter = await NewCounterAsync();
        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(Ct);
        var db = connection.AsSqlSession();

        var act = async () => {
            await foreach (var row in Counting(db, counter))
                if (row.N == Taken)
                    throw new InvalidOperationException("the caller stopped");
        };

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("the caller stopped");
        (await ProducedAsync(counter)).Should().BeLessThan(Total / 2);
        (await SelectOneAsync(connection)).Should().Be(1);
    }

    [Fact]
    public async Task Break_InsideTheUnitOfWork_ReadsTheRestAndKeepsTheTransaction() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var counter = await NewCounterAsync();
        var before = Guid.CreateVersion7();
        var after = Guid.CreateVersion7();

        await using (var session = NewSession()) {
            IUnitOfWork uow = session;
            await using var scope = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await session.InsertAsync(new SqlWidget { Id = before, Name = "before" }, Ct);

            var watch = Stopwatch.StartNew();
            (await TakeAsync(session, counter)).Should().Be(Taken);
            watch.Stop();
            Report(nameof(Break_InsideTheUnitOfWork_ReadsTheRestAndKeepsTheTransaction), watch.Elapsed,
                await ProducedAsync(counter));

            await session.InsertAsync(new SqlWidget { Id = after, Name = "after" }, Ct);
            await scope.CommitAsync(Ct);
        }

        (await ProducedAsync(counter)).Should().Be(Total, "a cancel would abort the transaction, so the rest is read");
        await using var connection = fixture.CreateConnection();
        var check = connection.AsSqlSession();
        var stored = await check.QueryAsync<SqlWidget>(
            $"{SqlWidget.Select} WHERE id IN ({before}, {after}) ORDER BY name", Ct);
        stored.Select(w => w.Name).Should().Equal("after", "before");
    }

    [Fact]
    public async Task Break_InTheCallersTransaction_ReadsTheRestAndKeepsTheTransaction() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var counter = await NewCounterAsync();
        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var db = connection.AsSqlSession(transaction);

        (await TakeAsync(db, counter)).Should().Be(Taken);

        (await SelectOneAsync(connection, transaction)).Should().Be(1, "the transaction is not aborted");
        await transaction.CommitAsync(Ct);
        (await ProducedAsync(counter)).Should().Be(Total);
    }

    [Fact]
    public async Task Break_InAnAmbientTransactionScope_ReadsTheRestAndKeepsTheTransaction() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var counter = await NewCounterAsync();
        var id = Guid.CreateVersion7();

        using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)) {
            // Opened inside the scope, the connection enlists in it; the session knows of no transaction.
            await using var connection = fixture.CreateConnection();
            await connection.OpenAsync(Ct);
            var db = connection.AsSqlSession();

            (await TakeAsync(db, counter)).Should().Be(Taken);

            await db.InsertAsync(new SqlWidget { Id = id, Name = "in the scope" }, Ct);
            scope.Complete();
        }

        (await ProducedAsync(counter)).Should().Be(Total);
        await using var check = fixture.CreateConnection();
        (await check.AsSqlSession().QuerySingleOrDefaultAsync<SqlWidget>($"{SqlWidget.Select} WHERE id = {id}", Ct))!
            .Name.Should().Be("in the scope");
    }

    // Why the transaction is left alone: Npgsql cancels a statement by asking the server to, and PostgreSQL aborts the
    // transaction a cancelled statement ran in.
    [Fact]
    public async Task NpgsqlCancel_InsideATransaction_AbortsTheTransaction() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);

        await using (var command = new NpgsqlCommand(
                         $"SELECT generate_series(1, {Total})", connection, transaction)) {
            var reader = await command.ExecuteReaderAsync(Ct);
            for (var i = 0; i < Taken; i++) (await reader.ReadAsync(Ct)).Should().BeTrue();
            command.Cancel();
            await reader.DisposeAsync();
        }

        var probe = () => SelectOneAsync(connection, transaction);
        (await probe.Should().ThrowAsync<PostgresException>()).Which.SqlState
            .Should().Be(PostgresErrorCodes.InFailedSqlTransaction);
    }
}

/// <summary>One number of a streamed query.</summary>
[SqlRecord]
public sealed partial record SqlStreamedNumber(long N);
