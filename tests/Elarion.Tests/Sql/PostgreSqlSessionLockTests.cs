using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Pipeline;
using Elarion.Pipeline;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// Spec 0024 on PostgreSQL: the shared scenarios, and the ones that need PostgreSQL's own locks — a held row or key
/// makes another transaction wait, a wait past the lock timeout answers <c>concurrency.locked</c>, the mode's clause is
/// the one sent, and the advisory key is the documented hash.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlSessionLockTests(PostgreSqlKeyStatementsFixture fixture)
    : SqlSessionLockTests, IClassFixture<PostgreSqlKeyStatementsFixture> {
    protected override bool IsAvailable => fixture.IsAvailable;

    protected override string SkipReason => fixture.SkipReason;

    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(fixture.DataSource));
    }

    protected override void AddDatabase(IServiceCollection services) {
        // A data source of the host's own: the container disposes the one it is given.
        services.AddElarionPostgreSql(fixture.ConnectionString);
    }

    // A session in a unit of work that gives up on a conflicting lock after 200 ms instead of waiting.
    private async Task<(SqlSession Session, IUnitOfWorkScope Scope)> BeginImpatientAsync() {
        var session = NewSession();
        IUnitOfWork unitOfWork = session;
        var scope = await unitOfWork.BeginAsync(
            new UnitOfWorkOptions { LockTimeout = TimeSpan.FromMilliseconds(200) }, Ct);
        return (session, scope);
    }

    [Fact]
    public async Task FindLocked_RowHeldByAnotherTransaction_AWaitPastTheLockTimeoutAnswersLocked() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync();
        await using var holder = NewSession();
        IUnitOfWork holding = holder;
        await using var held = await holding.BeginAsync(UnitOfWorkOptions.Default, Ct);
        (await holder.FindAsync(KeyOrder.ByKey(order.Id), RowLockMode.NoKeyUpdate, Ct)).Should().Be(order);

        await using var contender = NewSession();
        var command = new TransactionDecorator<LockOrder, Result<KeyOrder>>(
            new LockOrderHandler(contender), contender, [], []);
        var result = await command.HandleAsync(new LockOrder(order.Id), Ct);

        result.Error.Kind.Should().Be(ErrorKind.Conflict);
        result.Error.Code.Should().Be(ErrorCodes.ConcurrencyLocked);

        await held.CommitAsync(Ct);
        (await command.HandleAsync(new LockOrder(order.Id), Ct)).Value.Should().Be(order);
    }

    [Fact]
    public async Task FindLocked_ShareMode_LetsAnotherShareProceedAndMakesAWriterWait() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync();
        await using var holder = NewSession();
        IUnitOfWork holding = holder;
        await using var held = await holding.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await holder.FindAsync(KeyOrder.ByKey(order.Id), RowLockMode.Share, Ct);

        var (contender, scope) = await BeginImpatientAsync();
        await using (contender)
        await using (scope) {
            (await contender.FindAsync(KeyOrder.ByKey(order.Id), RowLockMode.Share, Ct)).Should().Be(order);
            var writer = async () => await contender.FindAsync(KeyOrder.ByKey(order.Id), RowLockMode.NoKeyUpdate, Ct);
            (await writer.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("55P03");
        }
    }

    [Fact]
    public async Task AdvisoryLock_HoldsTheDocumentedKeyUntilTheTransactionEnds() {
        SkipUnlessAvailable();
        var key = Guid.CreateVersion7().ToString();
        await using var holder = NewSession();
        IUnitOfWork holding = holder;
        var held = await holding.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await holder.AdvisoryLockAsync("billing-account", key, Ct);

        var (contender, scope) = await BeginImpatientAsync();
        await using (contender)
        await using (scope) {
            (await contender.TryAdvisoryLockAsync("billing-account", key, Ct)).Should().BeFalse();
            (await TryRawAsync("billing-account:" + key)).Should().BeFalse("the key is hashtextextended('scope:key', 0)");
            var waiting = async () => await contender.AdvisoryLockAsync("billing-account", key, Ct);
            (await waiting.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("55P03");
        }

        await held.CommitAsync(Ct);
        await held.DisposeAsync();
        var acquired = await CommitAsync(async (session, ct) =>
            await session.TryAdvisoryLockAsync("billing-account", key, ct), Ct);
        acquired.Should().BeTrue();
    }

    [Fact]
    public async Task AdvisoryLockAll_HoldsEveryKeyOfTheSet() {
        SkipUnlessAvailable();
        var first = Guid.CreateVersion7().ToString();
        var second = Guid.CreateVersion7().ToString();
        await using var holder = NewSession();
        IUnitOfWork holding = holder;
        await using var held = await holding.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await holder.AdvisoryLockAllAsync("invoice-family", [second, first, second], Ct);

        (await TryRawAsync("invoice-family:" + first)).Should().BeFalse();
        (await TryRawAsync("invoice-family:" + second)).Should().BeFalse();
    }

    // Tries the advisory lock on the hash of the text from a transaction of its own, outside the framework.
    private async Task<bool> TryRawAsync(string text) {
        await using var connection = await fixture.DataSource.OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await using var command = new NpgsqlCommand(
            "SELECT pg_try_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = text });
        return (bool)(await command.ExecuteScalarAsync(Ct))!;
    }

    private sealed record LockOrder(Guid Id) : ICommand;

    private sealed class LockOrderHandler(ISqlSession sql) : IHandler<LockOrder, Result<KeyOrder>> {
        public async ValueTask<Result<KeyOrder>> HandleAsync(LockOrder request, CancellationToken ct) {
            // The host's lock timeout, which the unit of work sets on PostgreSQL.
            await sql.ExecuteAsync($"SET LOCAL lock_timeout = 200", ct);
            var order = await sql.FindAsync(KeyOrder.ByKey(request.Id), RowLockMode.NoKeyUpdate, ct);
            return order is null ? AppError.NotFound("No such order.") : order;
        }
    }
}
