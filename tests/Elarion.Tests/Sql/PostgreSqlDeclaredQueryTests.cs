using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The acceptance scenarios of spec 0043 on PostgreSQL, and its own: the query runs as the positional text with its
/// parameters unnamed, and prepares on the server like any statement the tier runs.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlDeclaredQueryTests(PostgreSqlKeyStatementsFixture fixture)
    : SqlDeclaredQueryTests, IClassFixture<PostgreSqlKeyStatementsFixture> {
    protected override bool IsAvailable => fixture.IsAvailable;

    protected override string SkipReason => fixture.SkipReason;

    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(fixture.DataSource));
    }

    [Fact]
    public async Task ADeclaredQuery_RunsPositionally_AndPreparesOnTheServer_WithANullOrAValue() {
        SkipUnlessAvailable();
        var builder = new NpgsqlDataSourceBuilder(fixture.ConnectionString);
        builder.ConnectionStringBuilder.MaxAutoPrepare = 8;
        builder.ConnectionStringBuilder.AutoPrepareMinUsages = 2;
        await using var dataSource = builder.Build();
        await using var connection = await dataSource.OpenConnectionAsync(Ct);
        var customer = "c" + Guid.CreateVersion7().ToString("N");
        await StoreAsync(customer);
        var db = connection.AsSqlSession();

        // A null shipped date and a value alternate: the typed null keeps one prepared statement for both.
        for (var run = 0; run < 4; run++)
            (await KeyOrderQueries.ShipAsync(db, customer, KeyOrderStatus.Open,
                run % 2 == 0 ? null : DateTimeOffset.UtcNow, Ct)).Should().Be(1);

        await using var prepared = new NpgsqlCommand("SELECT statement FROM pg_prepared_statements", connection);
        var statements = new List<string>();
        await using (var reader = await prepared.ExecuteReaderAsync(Ct))
            while (await reader.ReadAsync(Ct))
                statements.Add(reader.GetString(0));

        statements.Should().ContainSingle(text => text.StartsWith("UPDATE key_orders", StringComparison.Ordinal))
            .Which.Should().Contain("SET shipped_at = $1, status = $2").And.Contain("customer = $3")
            .And.Contain("'@notAPlaceholder' OR customer = $3");
    }

    [Fact]
    public async Task AFilteredCall_AfterUnfilteredCalls_ReadsThroughTheIndex_EvenOnTheGenericPlan() {
        SkipUnlessAvailable();
        // Spec 0044: one text for every filter combination ends on a generic plan that scans the table once unfiltered
        // calls ran; the variant of a filtered call is its own prepared statement, and even its generic plan uses the
        // index.
        var bulk = "bulk" + Guid.CreateVersion7().ToString("N")[..8] + "_";
        await using (var setup = fixture.DataSource.CreateCommand(
                         $"""
                          CREATE INDEX IF NOT EXISTS key_orders_customer ON key_orders (customer);
                          INSERT INTO key_orders (id, customer, status, shipped_at, version)
                          SELECT gen_random_uuid(), '{bulk}' || (g % 2000), 'Open', NULL, 1 FROM generate_series(1, 20000) g;
                          ANALYZE key_orders;
                          """))
            await setup.ExecuteNonQueryAsync(Ct);

        try {
            var builder = new NpgsqlDataSourceBuilder(fixture.ConnectionString);
            builder.ConnectionStringBuilder.MaxAutoPrepare = 8;
            builder.ConnectionStringBuilder.AutoPrepareMinUsages = 2;
            await using var dataSource = builder.Build();
            await using var connection = await dataSource.OpenConnectionAsync(Ct);
            var db = connection.AsSqlSession();
            for (var run = 0; run < 6; run++) await KeyOrderSearches.FlatAsync(db, null, null, Ct);
            for (var run = 0; run < 3; run++)
                (await KeyOrderSearches.FlatAsync(db, bulk + "7", null, Ct)).Should().HaveCount(10);

            string name;
            await using (var find = new NpgsqlCommand(
                             "SELECT name FROM pg_prepared_statements WHERE statement LIKE '%(customer = $1) AND (TRUE)%'",
                             connection))
                name = (string)(await find.ExecuteScalarAsync(Ct))!;

            var plan = new List<string>();
            await using (var explain = new NpgsqlCommand(
                             $"SET plan_cache_mode = force_generic_plan; EXPLAIN EXECUTE \"{name}\"('{bulk}7'); RESET plan_cache_mode;",
                             connection))
            await using (var reader = await explain.ExecuteReaderAsync(Ct))
                do {
                    while (await reader.ReadAsync(Ct)) plan.Add(reader.GetString(0));
                } while (await reader.NextResultAsync(Ct));

            plan.Should().Contain(line => line.Contains("key_orders_customer", StringComparison.Ordinal),
                string.Join("\n", plan));
        }
        finally {
            await using var cleanup = fixture.DataSource.CreateCommand($"DELETE FROM key_orders WHERE customer LIKE '{bulk}%'");
            await cleanup.ExecuteNonQueryAsync(Ct);
        }
    }

    [Fact]
    public async Task ADeclaredQuery_IsDescribedByDbSnapshot_UnderItsCatalogText() {
        SkipUnlessAvailable();
        // The text the generator registers for KeyOrderQueries.OfCustomerAsync: its placeholders @p0, @p1 by first
        // appearance. Regression: registered as its $n text, the describer could not derive its parameters.
        const string catalogText =
            "SELECT id, customer, status, shipped_at, version\nFROM key_orders\nWHERE customer = @p0 AND status = @p1\nORDER BY id";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(fixture.ConnectionString);
        await using var provider = services.BuildServiceProvider();
        var tools = provider.GetRequiredService<IMigrationDatabaseTools>();

        var described = (await tools.DescribeStatementsAsync([catalogText], Ct))!.Should().ContainSingle().Which;

        described.Error.Should().BeNull();
        described.Parameters.Should().HaveCount(2);
        described.Columns.Select(column => column.Name).Should().Equal("id", "customer", "status", "shipped_at", "version");
    }
}
