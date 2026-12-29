using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.Hosting;
using Elarion.Idempotency.PostgreSql;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Hosting;

/// <summary>
/// A deployment that no longer uses a store (spec 0155): registration by use takes its migration stream out of the plan, and
/// nothing of what it left in the database.
/// </summary>
[Trait("Category", "Integration")]
public sealed class StoreWithoutAUseTests(PostgreSqlMigrationsFixture fixture) : IClassFixture<PostgreSqlMigrationsFixture> {
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0155_FR008_AStoreNoLongerUsed_KeepsItsTablesAndItsHistory() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var database = await fixture.CreateDatabaseAsync(TestToken);
        using (var used = Build(database, isUsed: true)) {
            (await Runner(used).MigrateAsync(TestToken)).Should().NotBeEmpty();
        }

        await ExecuteAsync(database, """
            INSERT INTO elarion_idempotency_keys (operation, scope, owner, key, fingerprint, completed, is_failure, created_on_utc, version)
            VALUES ('op', 'Global', '', 'k', 'f', true, false, now(), 1)
            """);
        var history = await CountAsync(database, "elarion_idempotency_schema_history");

        using (var unused = Build(database, isUsed: false)) {
            unused.Services.GetServices<MigrationStream>().Should().BeEmpty();
            (await Runner(unused).ValidateAsync(TestToken)).IsValid.Should().BeTrue();
            (await Runner(unused).MigrateAsync(TestToken)).Should().BeEmpty();
        }

        (await CountAsync(database, "elarion_idempotency_keys")).Should().Be(1);
        (await CountAsync(database, "elarion_idempotency_schema_history")).Should().Be(history).And.BePositive();

        // Used again, it goes on from its history.
        using var again = Build(database, isUsed: true);
        (await Runner(again).MigrateAsync(TestToken)).Should().BeEmpty();
        (await CountAsync(database, "elarion_idempotency_keys")).Should().Be(1);
    }

    private static IHost Build(string database, bool isUsed) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        builder.Services.AddLogging().AddElarionMigrations();
        ElarionComposition.Compose(builder, elarion => elarion.UsePostgreSql(database), elarion => {
            if (isUsed) elarion.DeclareUse(ElarionCapability.Idempotency);
            PostgreSqlIdempotencyPackageDefaults.Register(elarion);
        }, static (services, _) => services.BuildServiceProvider());
        return builder.Build();
    }

    private static IMigrationRunner Runner(IHost host) {
        return host.Services.GetRequiredService<IMigrationRunner>();
    }

    private static async Task ExecuteAsync(string database, string sql) {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(TestToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(TestToken);
    }

    private static async Task<long> CountAsync(string database, string table) {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(TestToken);
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {table}", connection);
        return (long)(await command.ExecuteScalarAsync(TestToken))!;
    }
}
