using System.Globalization;
using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The composition scenarios on PostgreSQL (Docker-gated): a stream's history is <c>billing.elarion_schema_history</c>,
/// and <c>db drop-stream</c> drops the schema <c>billing</c> with everything in it.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlStreamCompositionTests(PostgreSqlMigrationsFixture fixture)
    : StreamCompositionScenarios, IClassFixture<PostgreSqlMigrationsFixture> {
    protected override string ScriptPrefix => MigrationScriptDiscoveryTests.ScriptPrefix + "Streams.";

    protected override bool DropsTheSchema => true;

    protected override async Task<string> CreateDatabaseAsync() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        return await fixture.CreateDatabaseAsync(TestToken);
    }

    protected override void AddProvider(IServiceCollection services, string connectionString) {
        services.AddElarionPostgreSql(connectionString);
    }

    protected override async Task<long> CountTablesAsync(string connectionString, string schema, string table) {
        return await ScalarAsync(connectionString,
            $"SELECT count(*) FROM pg_tables WHERE schemaname = '{schema}' AND tablename = '{table}'");
    }

    [Fact]
    public async Task FindHistories_NamesTheApplicationsSchemaWithoutASchema_AndEveryOtherWithItsOwn() {
        var server = await CreateDatabaseAsync();
        await ExecuteAsync(server,
            """
            CREATE SCHEMA app; CREATE SCHEMA "Odd Name";
            CREATE TABLE app.elarion_schema_history (id int);
            CREATE TABLE public.elarion_schema_history (id int);
            CREATE TABLE "Odd Name".elarion_schema_history (id int);
            CREATE TABLE app.other_table (id int);
            """);

        // The application's stream lives in the Search Path schema; without one, in current_schema() (public).
        var inApp = await FindAsync(new NpgsqlConnectionStringBuilder(server) { SearchPath = "app" }.ConnectionString);
        inApp.Should().BeEquivalentTo([Location(null), Location("Odd Name"), Location("public")]);
        var inPublic = await FindAsync(server);
        inPublic.Should().BeEquivalentTo([Location(null), Location("Odd Name"), Location("app")]);

        static MigrationHistoryLocation Location(string? schema) {
            return new MigrationHistoryLocation { Schema = schema, TableName = "elarion_schema_history" };
        }
    }

    [Fact]
    public async Task DropStream_QuotesTheSchema_AndRefusesPublic() {
        var server = await CreateDatabaseAsync();
        await ExecuteAsync(server,
            """
            CREATE SCHEMA app; CREATE SCHEMA "Odd Name";
            CREATE TABLE public.elarion_schema_history (id int);
            CREATE TABLE "Odd Name".elarion_schema_history (id int);
            CREATE TABLE "Odd Name".kept_data (id int);
            """);
        var options = new MigrationOptions();
        var database = new PostgreSqlMigrationDatabase(
            new NpgsqlConnectionStringBuilder(server) { SearchPath = "app" }.ConnectionString, options,
            PostgreSqlMigrationRunner.DefaultAdvisoryLockKey);
        await using var session = await database.ConnectAsync(true, TestToken);

        var odd = new MigrationHistoryLocation { Schema = "Odd Name", TableName = "elarion_schema_history" };
        (await session.DropStreamAsync(odd, TestToken)).Should().BeTrue();
        (await ScalarAsync(server, "SELECT count(*) FROM pg_namespace WHERE nspname = 'Odd Name'")).Should().Be(0);

        var publicHistory = new MigrationHistoryLocation { Schema = "public", TableName = "elarion_schema_history" };
        var act = () => session.DropStreamAsync(publicHistory, TestToken);
        (await act.Should().ThrowAsync<MigrationException>()).Which.Message.Should().Contain("by hand");
        (await CountTablesAsync(server, "public", "elarion_schema_history")).Should().Be(1);
    }

    private async Task<IReadOnlyList<MigrationHistoryLocation>> FindAsync(string connectionString) {
        var database = new PostgreSqlMigrationDatabase(connectionString, new MigrationOptions(),
            PostgreSqlMigrationRunner.DefaultAdvisoryLockKey);
        await using var session = await database.ConnectAsync(false, TestToken);
        return await session.FindHistoriesAsync("elarion_schema_history", TestToken);
    }

    private static async Task ExecuteAsync(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(TestToken);
    }

    private static async Task<long> ScalarAsync(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestToken);
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(TestToken), CultureInfo.InvariantCulture);
    }
}
