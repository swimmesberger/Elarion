using System.Data;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Pipeline;
using Elarion.Pipeline;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// Spec 0024 on SQLite (a database file per test): the shared scenarios, and what a lock means there — the command's
/// write transaction holds it, so another writer waits until the transaction ends and answers <c>concurrency.locked</c>
/// after the driver's wait, and a transaction that is not a write transaction is refused.
/// </summary>
public sealed class SqliteSessionLockTests : SqlSessionLockTests, IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_locks_" + Guid.CreateVersion7().ToString("N") + ".db");

    public SqliteSessionLockTests() {
        SqliteKeyStatementsTests.CreateSchema(ConnectionString(30));
    }

    protected override bool IsAvailable => true;

    protected override string SkipReason => "";

    private protected override SqlSession NewSession() {
        return NewSession(30);
    }

    protected override void AddDatabase(IServiceCollection services) {
        services.AddElarionSqlite(ConnectionString(30));
    }

    [Fact]
    public async Task FindLocked_OnSqlite_KeepsEveryOtherWriterOutUntilTheTransactionEnds() {
        var order = await StoreOrderAsync();
        await using var holder = NewSession();
        IUnitOfWork holding = holder;
        var held = await holding.BeginAsync(UnitOfWorkOptions.Default, Ct);
        (await holder.FindAsync(KeyOrder.ByKey(order.Id), RowLockMode.NoKeyUpdate, Ct)).Should().Be(order);

        // One second is the shortest wait Microsoft.Data.Sqlite allows before it reports a busy database.
        await using var contender = NewSession(1);
        var command = new TransactionDecorator<RenameOrder, Result<KeyOrder>>(
            new RenameOrderHandler(contender), contender, [], [new SqliteConcurrencyFailureClassifier()]);
        var result = await command.HandleAsync(new RenameOrder(order.Id, "Contender"), Ct);

        result.Error.Kind.Should().Be(ErrorKind.Conflict);
        result.Error.Code.Should().Be(ErrorCodes.ConcurrencyLocked);

        await held.CommitAsync(Ct);
        await held.DisposeAsync();
        (await command.HandleAsync(new RenameOrder(order.Id, "Contender"), Ct)).Value.Customer.Should().Be("Contender");
    }

    [Fact]
    public async Task Locks_OnSqliteAtReadUncommitted_AreRefused() {
        var order = await StoreOrderAsync();
        await using var session = NewSession();
        IUnitOfWork unitOfWork = session;
        await using var scope = await unitOfWork.BeginAsync(
            new UnitOfWorkOptions { IsolationLevel = IsolationLevel.ReadUncommitted }, Ct);

        var row = async () => await session.FindAsync(KeyOrder.ByKey(order.Id), RowLockMode.NoKeyUpdate, Ct);
        var advisory = async () => await session.AdvisoryLockAsync("billing-account", "1", Ct);

        await row.Should().ThrowAsync<InvalidOperationException>().WithMessage("*write transaction*");
        await advisory.Should().ThrowAsync<InvalidOperationException>().WithMessage("*write transaction*");

        // Why: the deferred transaction holds no write lock, so another writer gets in at once.
        await using var other = NewSession(1);
        IUnitOfWork otherUnit = other;
        await using var otherScope = await otherUnit.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await otherScope.CommitAsync(Ct);
    }

    public void Dispose() {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
            if (File.Exists(_path + suffix))
                File.Delete(_path + suffix);
    }

    private string ConnectionString(int timeoutSeconds) {
        return new SqliteConnectionStringBuilder {
            DataSource = _path, Pooling = false, DefaultTimeout = timeoutSeconds
        }.ConnectionString;
    }

    private SqlSession NewSession(int timeoutSeconds) {
        return new SqlSession(new DataSourceSqlDatabase(new SqliteDataSource(ConnectionString(timeoutSeconds))));
    }

    private sealed record RenameOrder(Guid Id, string Customer) : ICommand;

    private sealed class RenameOrderHandler(ISqlSession sql) : IHandler<RenameOrder, Result<KeyOrder>> {
        public async ValueTask<Result<KeyOrder>> HandleAsync(RenameOrder request, CancellationToken ct) {
            var order = await sql.FindAsync(KeyOrder.ByKey(request.Id), RowLockMode.NoKeyUpdate, ct);
            if (order is null) return AppError.NotFound("No such order.");

            return await sql.UpdateAsync(order with { Customer = request.Customer }, ct);
        }
    }
}
