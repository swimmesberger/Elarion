using Elarion.Migrations;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The migration stream scenarios on SQLite (in-process): SQLite has no schemas, so a stream's history is the table
/// <c>contacts_elarion_schema_history</c>, and its scripts prefix their tables the same way.
/// </summary>
public sealed class SqliteMigrationStreamTests(SqliteMigrationsFixture fixture)
    : MigrationStreamScenarios, IClassFixture<SqliteMigrationsFixture> {
    protected override string ScriptPrefix => SqliteMigrationRunnerIntegrationTests.ScriptPrefix + "Streams.";

    protected override Task<string> CreateDatabaseAsync() {
        return Task.FromResult(fixture.CreateConnectionString());
    }

    protected override IMigrationRunner CreateRunner(string connectionString, MigrationOptions options) {
        return new SqliteMigrationRunner(connectionString, options);
    }

    protected override void AddProvider(IServiceCollection services, string connectionString) {
        services.AddElarionSqlite(connectionString);
    }

    protected override async Task<object?> ScalarAsync(string connectionString, string sql) {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(TestToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(TestToken);
    }

    protected override string Table(string schema, string table) => $"{schema}_{table}";

    protected override string CountColumn(string schema, string table, string column) {
        return $"SELECT count(*) FROM pragma_table_info('{schema}_{table}') WHERE name = '{column}'";
    }
}
