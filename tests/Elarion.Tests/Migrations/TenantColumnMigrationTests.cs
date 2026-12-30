using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Protection;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// ADR-0327: the framework's tables lose the column that named a tenant. The rows of one tenant, or of none, stay as they are; a
/// table that has the rows of several is left alone, and the plan says so.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TenantColumnMigrationTests(PostgreSqlMigrationsFixture fixture) : IClassFixture<PostgreSqlMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The tables, each with the registration that creates it.</summary>
    private static readonly Dictionary<string, Action<IServiceCollection>> _tables = new() {
        ["elarion_client_commands"] = static services => services.AddElarionPostgreSqlClientCommands(),
        ["elarion_devices"] = static services => services.AddElarionPostgreSqlDevices(),
        ["elarion_queue_messages"] = static services => services.AddElarionQueues(),
        ["elarion_journal_inbox"] = static services => services.AddElarionJournals(),
        ["elarion_jobs"] = static services => services.AddElarionQueues().AddElarionJobs(),
        ["elarion_workflow_runs"] = static services => services.AddElarionQueues().AddElarionJobs().AddElarionWorkflows(),
        ["elarion_mails"] = static services => services.AddElarionQueues().AddElarionMail(),
        ["elarion_webhook_endpoints"] = static services => services.AddElarionQueues().AddElarionWebhooks(),
        ["elarion_webhook_events"] = static services => services.AddElarionQueues().AddElarionWebhooks(),
        ["elarion_durable_objects"] = static services => services.AddElarionDurableObjects(),
        ["elarion_audit_log"] = static services => services.AddElarionPostgreSqlAuditing(),
        ["elarion_agent_sessions"] = static services => services.AddElarionPostgreSqlAgentSessions()
    };

    public static TheoryData<string> Tables => [.. _tables.Keys];

    [Theory]
    [MemberData(nameof(Tables))]
    public async Task TheRowsOfOneTenantAndOfNone_StayInTheTable(string table) {
        var database = await BeforeAsync(table);
        await InsertAsync(database, table, null);
        await InsertAsync(database, table, "acme");
        await InsertAsync(database, table, "acme");

        await MigrateAsync(database, table, withoutTenant: true);

        (await ScalarAsync(database, $"SELECT count(*) FROM {table}")).Should().Be(3);
        (await HasTenantAsync(database, table)).Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public async Task TheRowsOfTwoTenants_StopThePlan_AndNothingChanges(string table) {
        var database = await BeforeAsync(table);
        await InsertAsync(database, table, "acme");
        await InsertAsync(database, table, "globex");

        var migrate = () => MigrateAsync(database, table, withoutTenant: true);

        var error = (await migrate.Should().ThrowAsync<Exception>()).Which;
        (error.InnerException?.Message ?? error.Message).Should().Contain($"The table {table} holds the rows of several tenants");
        (await ScalarAsync(database, $"SELECT count(DISTINCT tenant_id) FROM {table}")).Should().Be(2);
    }

    /// <summary>A database at the version before the column goes.</summary>
    private async Task<string> BeforeAsync(string table) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var database = await fixture.CreateDatabaseAsync(Ct);
        await MigrateAsync(database, table, withoutTenant: false);
        (await HasTenantAsync(database, table)).Should().BeTrue();
        return database;
    }

    private static async Task MigrateAsync(string database, string table, bool withoutTenant) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(database);
        services.AddElarionMigrations(static options => options.ApplyOnStartup = false);
        services.AddSingleton(ProtectionTestKeys.Ephemeral());
        _tables[table](services);
        if (!withoutTenant)
            foreach (var step in services.Where(static service => service.ServiceType == typeof(ICodeMigration)
                                                                  && service.ImplementationType?.Name.Contains("WithoutTenant") == true).ToArray())
                services.Remove(step);
        await using var host = services.BuildServiceProvider();
        await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
    }

    /// <summary>Adds a row that has a value in each column that needs one.</summary>
    private static async Task InsertAsync(string database, string table, string? tenant) {
        await using var connection = await OpenAsync(database);
        var columns = new List<(string Name, string Value)>();
        await using (var read = new NpgsqlCommand(
                         """
                         SELECT column_name, CASE WHEN column_name = 'tenant_id' THEN 'tenant' ELSE data_type END, character_maximum_length FROM information_schema.columns
                         WHERE table_name = $1 AND table_schema = current_schema() AND is_nullable = 'NO'
                               AND column_default IS NULL AND is_identity = 'NO'
                         """, connection) { Parameters = { new NpgsqlParameter { Value = table } } })
        await using (var reader = await read.ExecuteReaderAsync(Ct))
            while (await reader.ReadAsync(Ct))
                columns.Add((reader.GetString(0), reader.GetString(1) switch {
                    "tenant" => $"'{tenant}'",
                    "uuid" => "gen_random_uuid()",
                    "timestamp with time zone" => "now()",
                    "date" => "now()::date",
                    "interval" => "interval '1 minute'",
                    "boolean" => "false",
                    "json" or "jsonb" => "'{}'",
                    "bytea" => "'\\x01'",
                    "text" or "character varying" => $"'{Guid.NewGuid().ToString("N")[..(reader.IsDBNull(2) ? 32 : Math.Min(32, reader.GetInt32(2)))]}'",
                    "ARRAY" => "'{}'",
                    _ => "1"
                }));
        // Where the column may not be empty, a row of no tenant has the empty text.
        if (tenant is not null && !columns.Exists(static column => column.Name == "tenant_id")) columns.Add(("tenant_id", $"'{tenant}'"));
        await using var insert = new NpgsqlCommand($"INSERT INTO {table} ({string.Join(", ", columns.Select(static column => column.Name))}) "
                                                   + $"VALUES ({string.Join(", ", columns.Select(static column => column.Value))})", connection);
        await insert.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<bool> HasTenantAsync(string database, string table) {
        return await ScalarAsync(database, "SELECT count(*) FROM information_schema.columns "
                                           + $"WHERE table_name = '{table}' AND column_name = 'tenant_id'") == 1;
    }

    private static async Task<long> ScalarAsync(string database, string sql) {
        await using var connection = await OpenAsync(database);
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task<NpgsqlConnection> OpenAsync(string database) {
        var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(Ct);
        return connection;
    }
}
