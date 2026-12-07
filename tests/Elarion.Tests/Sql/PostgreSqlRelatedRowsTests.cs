using AwesomeAssertions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Npgsql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// Spec 0030 on PostgreSQL: the shared scenarios, and the ones that need PostgreSQL itself — one statement text whatever
/// the number of keys, and every row of a locked set held until the transaction ends.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlRelatedRowsTests(PostgreSqlKeyStatementsFixture fixture)
    : SqlRelatedRowsTests, IClassFixture<PostgreSqlKeyStatementsFixture> {
    protected override bool IsAvailable => fixture.IsAvailable;

    protected override string SkipReason => fixture.SkipReason;

    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(fixture.DataSource));
    }

    [Fact]
    public async Task FindManyLocked_HoldsEveryRowOfTheSetUntilTheTransactionEnds() {
        SkipUnlessAvailable();
        var orders = await StoreOrdersAsync(3);
        await using var holder = NewSession();
        IUnitOfWork holding = holder;
        var held = await holding.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await holder.FindManyAsync(KeyOrder.ByKeys(orders.Select(static order => order.Id)), RowLockMode.NoKeyUpdate, Ct);

        foreach (var order in orders) {
            await using var contender = NewSession();
            IUnitOfWork contending = contender;
            await using var scope = await contending.BeginAsync(
                new UnitOfWorkOptions { LockTimeout = TimeSpan.FromMilliseconds(200) }, Ct);
            var find = async () => await contender.FindAsync(KeyOrder.ByKey(order.Id), RowLockMode.NoKeyUpdate, Ct);
            (await find.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("55P03");
        }

        await held.CommitAsync(Ct);
        await held.DisposeAsync();
        var found = await CommitAsync(async (session, ct) =>
            await session.FindManyAsync(KeyOrder.ByKeys(orders.Select(static order => order.Id)), RowLockMode.NoKeyUpdate, ct), Ct);
        found.Should().HaveCount(3);
    }

    [Fact]
    public async Task FindMany_SendsOneTextWithOneArrayPerKeyColumn_WhateverTheNumberOfKeys() {
        SkipUnlessAvailable();
        var orders = await StoreOrdersAsync(2);
        var keys = KeyOrder.ByKeys([.. Enumerable.Range(0, 500).Select(_ => Guid.CreateVersion7()), orders[1].Id]);
        await using var session = NewSession();
        var connection = await session.GetConnectionAsync(Ct);
        await using var command = connection.CreateCommand();

        KeyOrderSqlMapper.KeysStatement.BindArrays(command, keys);
        command.CommandText = KeyOrderSqlMapper.KeysStatement.ArrayCommandText;

        command.CommandText.Should().Be(
            "SELECT id, customer, status, shipped_at, version FROM key_orders WHERE id = ANY(@id) ORDER BY id");
        command.Parameters.Count.Should().Be(1);
        command.Parameters[0].Value.Should().BeOfType<Guid[]>().Which.Should().HaveCount(501);
        (await session.FindManyAsync(keys, Ct)).Should().Equal(orders[1]);
    }
}
