using System.Globalization;
using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The composition scenarios on SQLite: a stream's history is the table <c>billing_elarion_schema_history</c>, and
/// <c>db drop-stream</c> drops that table alone, since SQLite has no schema that holds the stream's tables.
/// </summary>
public sealed class SqliteStreamCompositionTests(SqliteMigrationsFixture fixture)
    : StreamCompositionScenarios, IClassFixture<SqliteMigrationsFixture> {
    protected override string ScriptPrefix => SqliteMigrationRunnerIntegrationTests.ScriptPrefix + "Streams.";

    protected override bool DropsTheSchema => false;

    protected override Task<string> CreateDatabaseAsync() {
        return Task.FromResult(fixture.CreateConnectionString());
    }

    protected override void AddProvider(IServiceCollection services, string connectionString) {
        services.AddElarionSqlite(connectionString);
    }

    protected override async Task<long> CountTablesAsync(string connectionString, string schema, string table) {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(TestToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name = $name";
        command.Parameters.AddWithValue("$name", $"{schema}_{table}");
        return Convert.ToInt64(await command.ExecuteScalarAsync(TestToken), CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task FindHistories_ReadsTheSchemaFromTheStartOfTheTableName() {
        var connectionString = fixture.CreateConnectionString();
        await using (var connection = new SqliteConnection(connectionString)) {
            await connection.OpenAsync(TestToken);
            await using var command = connection.CreateCommand();
            command.CommandText =
                "CREATE TABLE elarion_schema_history (id INTEGER); CREATE TABLE time_tracking_elarion_schema_history (id INTEGER); "
                + "CREATE TABLE elarion_schema_history_old (id INTEGER); CREATE TABLE other (id INTEGER);";
            await command.ExecuteNonQueryAsync(TestToken);
        }

        var database = new SqliteMigrationDatabase(connectionString, new MigrationOptions());
        await using var session = await database.ConnectAsync(false, TestToken);

        var found = await session.FindHistoriesAsync("elarion_schema_history", TestToken);

        found.Should().Equal(
            new MigrationHistoryLocation { TableName = "elarion_schema_history" },
            new MigrationHistoryLocation { Schema = "time_tracking", TableName = "elarion_schema_history" });
    }
}
