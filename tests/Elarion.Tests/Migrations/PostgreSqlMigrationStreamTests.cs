using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The migration stream scenarios on PostgreSQL (Docker-gated): a stream's tables and history live in its schema,
/// <c>contacts.elarion_schema_history</c>, which the runner creates.
/// </summary>
public sealed class PostgreSqlMigrationStreamTests(PostgreSqlMigrationsFixture fixture)
    : MigrationStreamScenarios, IClassFixture<PostgreSqlMigrationsFixture> {
    protected override string ScriptPrefix => MigrationScriptDiscoveryTests.ScriptPrefix + "Streams.";

    protected override async Task<string> CreateDatabaseAsync() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        return await fixture.CreateDatabaseAsync(TestToken);
    }

    protected override IMigrationRunner CreateRunner(string connectionString, MigrationOptions options) {
        return new PostgreSqlMigrationRunner(connectionString, options);
    }

    protected override void AddProvider(IServiceCollection services, string connectionString) {
        services.AddElarionPostgreSql(connectionString);
    }

    protected override async Task<object?> ScalarAsync(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestToken);
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(TestToken);
    }

    protected override string Table(string schema, string table) => $"{schema}.{table}";

    protected override string CountColumn(string schema, string table, string column) {
        return "SELECT count(*) FROM information_schema.columns "
            + $"WHERE table_schema = '{schema}' AND table_name = '{table}' AND column_name = '{column}'";
    }
}
