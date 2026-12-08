using AwesomeAssertions;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// Column tokens and <see cref="SqlOrderBy"/> (spec 0032): a token splices as its column's name, an order is made of
/// tokens only and splices as <c>ORDER BY</c>, next to a <see cref="SqlWhere"/> and bound values; the last test runs one
/// on SQLite.
/// </summary>
public sealed class SqlOrderByTests : IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_order_" + Guid.CreateVersion7().ToString("N") + ".db");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void GeneratedColumnTokens_NameTheRecordsTableAndColumns() {
        KeyOrderLine.SqlColumns.OrderId.Should().BeEquivalentTo(new { Table = "key_order_lines", Name = "order_id", Text = "order_id" });
        KeyOrder.SqlColumns.ShippedAt.Name.Should().Be("shipped_at");
        KeyOrder.SqlColumns.ShippedAt.Qualified.Text.Should().Be("key_orders.shipped_at");
        KeyOrder.SqlColumns.ShippedAt.Qualified.Name.Should().Be("shipped_at");
        KeyOrder.SqlColumns.ShippedAt.ToString().Should().Be("shipped_at");
    }

    [Fact]
    public void ColumnToken_SplicesAsTheColumnsName_NotAsAParameter() {
        var customer = "Ada";

        var sql = new SqlStatement(
            $"SELECT {KeyOrder.SqlColumns.Id.Qualified} FROM key_orders WHERE {KeyOrder.SqlColumns.Customer} = {customer}");

        sql.Text.Should().Be("SELECT key_orders.id FROM key_orders WHERE customer = @p0");
        sql.ParameterValues.Should().Equal("Ada");
    }

    [Fact]
    public void OrderBy_RendersItsTermsInOrder_AndIsImmutable() {
        var byQuantity = SqlOrderBy.Descending(KeyOrderLine.SqlColumns.Quantity);

        var stable = byQuantity.ThenAscending(KeyOrderLine.SqlColumns.Line);

        byQuantity.ToString().Should().Be("ORDER BY quantity DESC");
        stable.ToString().Should().Be("ORDER BY quantity DESC, line ASC");
        stable.Terms.Should().Equal(new SqlOrderTerm("quantity", true), new SqlOrderTerm("line", false));
        SqlOrderBy.By(KeyOrder.SqlColumns.Customer.Qualified, descending: false)
            .ThenBy(KeyOrder.SqlColumns.Id, descending: true)
            .ThenDescending(KeyOrderLine.SqlColumns.Sku)
            .ToSql().Text.Should().Be("ORDER BY key_orders.customer ASC, id DESC, sku DESC");
    }

    [Fact]
    public void OrderBy_RendersAnExplicitNullOrder_AndLeavesTheDefaultUnsaid() {
        var order = SqlOrderBy.Descending(KeyOrder.SqlColumns.ShippedAt, SqlNullOrder.Last)
            .ThenAscending(KeyOrder.SqlColumns.Customer, SqlNullOrder.First)
            .ThenBy(KeyOrder.SqlColumns.Id, descending: false, SqlNullOrder.Default);

        order.ToString().Should().Be("ORDER BY shipped_at DESC NULLS LAST, customer ASC NULLS FIRST, id ASC");
        order.Terms.Should().Equal(
            new SqlOrderTerm("shipped_at", true, SqlNullOrder.Last),
            new SqlOrderTerm("customer", false, SqlNullOrder.First),
            new SqlOrderTerm("id", false));
        SqlOrderBy.Ascending(KeyOrder.SqlColumns.ShippedAt, SqlNullOrder.Last).ToString()
            .Should().Be("ORDER BY shipped_at ASC NULLS LAST");
        SqlOrderBy.By(KeyOrder.SqlColumns.ShippedAt, descending: true, SqlNullOrder.First)
            .ThenDescending(KeyOrder.SqlColumns.Id, SqlNullOrder.Last).ToString()
            .Should().Be("ORDER BY shipped_at DESC NULLS FIRST, id DESC NULLS LAST");
    }

    [Fact]
    public void OrderBy_Reversed_FlipsEveryDirectionAndExplicitNullOrder_AndLeavesTheOriginal() {
        var order = SqlOrderBy.Descending(KeyOrder.SqlColumns.ShippedAt, SqlNullOrder.Last)
            .ThenAscending(KeyOrder.SqlColumns.Customer)
            .ThenAscending(KeyOrder.SqlColumns.Id, SqlNullOrder.First);

        var reversed = order.Reversed();

        reversed.ToString().Should().Be("ORDER BY shipped_at ASC NULLS FIRST, customer DESC, id DESC NULLS LAST");
        reversed.Reversed().ToString().Should().Be(order.ToString());
        order.ToString().Should().Be("ORDER BY shipped_at DESC NULLS LAST, customer ASC, id ASC NULLS FIRST");
    }

    [Fact]
    public void OrderBy_RefusesAnUndefinedNullOrder() {
        var act = () => SqlOrderBy.Ascending(KeyOrder.SqlColumns.ShippedAt, (SqlNullOrder)7);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void OrderBy_ComposesWithAWhereAndBoundValues() {
        var where = new SqlWhere();
        var sku = "pen";
        where.And($"sku = {sku}");
        var orderBy = SqlOrderBy.Ascending(KeyOrderLine.SqlColumns.Line);
        var limit = 10;

        var sql = new SqlStatement($"SELECT * FROM key_order_lines {where} {orderBy} LIMIT {limit}");

        sql.Text.Should().Be("SELECT * FROM key_order_lines WHERE (sku = @p0) ORDER BY line ASC LIMIT @p1");
        sql.ParameterValues.Should().Equal("pen", 10);
    }

    [Fact]
    public void OrderBy_Null_SplicesNothing() {
        SqlOrderBy? orderBy = null;

        var sql = new SqlStatement($"SELECT * FROM key_order_lines {orderBy}");

        sql.Text.Should().Be("SELECT * FROM key_order_lines ");
    }

    [Fact]
    public void ColumnToken_RefusesAnEmptyName() {
        var act = () => new SqlColumn<KeyOrder>("key_orders", " ");

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("quantity", new[] { 3, 1, 2 })]
    [InlineData("-quantity", new[] { 2, 3, 1 })]
    public async Task OrderBy_SortsTheRowsOfAQuery(string sort, int[] expectedLines) {
        SqliteKeyStatementsTests.CreateSchema(ConnectionString);
        var orderId = Guid.CreateVersion7();
        await using var session = new SqlSession(new DataSourceSqlDatabase(new SqliteDataSource(ConnectionString)));
        await session.InsertAsync(new KeyOrderLine { OrderId = orderId, Line = 1, Sku = "pen", Quantity = 5 }, Ct);
        await session.InsertAsync(new KeyOrderLine { OrderId = orderId, Line = 2, Sku = "ink", Quantity = 9 }, Ct);
        await session.InsertAsync(new KeyOrderLine { OrderId = orderId, Line = 3, Sku = "pad", Quantity = 5 }, Ct);
        await session.InsertAsync(new KeyOrderLine { OrderId = Guid.CreateVersion7(), Line = 1, Sku = "pen", Quantity = 1 }, Ct);

        // The handler maps the request's sort to a token; an order ends in a unique column, so that ties are stable.
        var orderBy = sort switch {
            "-quantity" => SqlOrderBy.Descending(KeyOrderLine.SqlColumns.Quantity),
            _ => SqlOrderBy.Ascending(KeyOrderLine.SqlColumns.Quantity)
        };
        var where = new SqlWhere();
        where.And($"order_id = {orderId}");
        var rows = await session.QueryAsync<KeyOrderLine>(
            $"{KeyOrderLine.Select} {where} {orderBy.ThenDescending(KeyOrderLine.SqlColumns.Line)}", Ct);

        rows.Select(r => r.Line).Should().Equal(expectedLines);
    }

    private string ConnectionString =>
        new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ConnectionString;

    public void Dispose() {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            if (File.Exists(_path + suffix))
                File.Delete(_path + suffix);
    }
}
