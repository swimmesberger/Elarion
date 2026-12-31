using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Migrations.EntityFrameworkCore;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// EF migrations as plan steps on SQLite (no Docker): raw <c>migrationBuilder.Sql</c> operations without a
/// trailing semicolon apply through the plan exactly as they do through <c>Database.MigrateAsync()</c>.
/// </summary>
public sealed class MigrationPlanEntityFrameworkSqliteTests(SqliteMigrationsFixture fixture)
    : IClassFixture<SqliteMigrationsFixture> {
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Migrate_ExecutesUnterminatedRawSqlOperationsExactlyAsMigrateAsyncDoes() {
        var planned = fixture.CreateConnectionString();
        var viaEf = fixture.CreateConnectionString();

        await using (var provider = BuildProvider(planned)) {
            var applied = await provider.GetRequiredService<IMigrationRunner>().MigrateAsync(TestToken);
            applied.Should().ContainSingle().Which.Outcome.Should().Be(MigrationOutcome.Applied);
        }

        await using (var provider = BuildProvider(viaEf)) {
            await using var scope = provider.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<RawDbContext>().Database.MigrateAsync(TestToken);
        }

        foreach (var connectionString in new[] { planned, viaEf }) {
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(TestToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT group_concat(name, ',') FROM (SELECT name FROM raw_items ORDER BY id)";
            (await command.ExecuteScalarAsync(TestToken)).Should().Be("one,two");
        }
    }

    [Fact]
    public async Task LeavingEfMigrations_ADeployedDatabaseRunsOnlyTheNewScript_AndANewOneStartsWithoutEf() {
        var deployed = fixture.CreateConnectionString();
        await using (var provider = BuildProvider(deployed))
            await provider.GetRequiredService<IMigrationRunner>().MigrateAsync(TestToken);
        var fresh = fixture.CreateConnectionString();

        var onDeployed = await CreateEfExitRunner(deployed).MigrateAsync(TestToken);
        var onFresh = await CreateEfExitRunner(fresh).MigrateAsync(TestToken);

        onDeployed.Select(a => a.Step.Name).Should().Equal("V20261001000000__add_item_note.sql");
        onFresh.Select(a => $"{a.Step.Name}:{a.Outcome}").Should().Equal(
            "B20260903000100__baseline.sql:Baseline", "V20261001000000__add_item_note.sql:Applied");
        (await CreateEfExitRunner(deployed).ValidateAsync(TestToken)).IsValid.Should().BeTrue();
        foreach (var connectionString in new[] { deployed, fresh }) {
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(TestToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM pragma_table_info('raw_items') WHERE name = 'note'";
            (await command.ExecuteScalarAsync(TestToken)).Should().Be(1L);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0012_FR020_ADatabaseThatOnlyEfCoreMigrated_IsTakenOverByTheDumpedScript(bool snakeCase) {
        var deployed = fixture.CreateConnectionString();
        await using (var context = new RawDbContext(Options(deployed, snakeCase))) await context.Database.MigrateAsync(TestToken);
        var script = await DumpAsync();
        script.Should().StartWith("-- elarion: ef-migration 20260903000100_RawStatements\n");
        SqliteMigrationRunner Runner(string database) {
            var options = new MigrationOptions();
            options.AddStepSource(new WrittenScripts(("B20260903000100__baseline.sql", script),
                ("V20261001000000__note.sql", "ALTER TABLE raw_items ADD COLUMN note TEXT;")));
            return new SqliteMigrationRunner(database, options);
        }

        (await Runner(deployed).GetPendingAsync(TestToken)).Should().HaveCount(2);
        var onDeployed = await Runner(deployed).MigrateAsync(TestToken);
        var onFresh = await Runner(fixture.CreateConnectionString()).MigrateAsync(TestToken);

        onDeployed.Select(a => $"{a.Step.Name}:{a.Outcome}").Should().Equal(
            "B20260903000100__baseline.sql:Satisfied", "V20261001000000__note.sql:Applied");
        onFresh.Select(a => a.Outcome).Should().Equal(MigrationOutcome.Baseline, MigrationOutcome.Applied);
        (await Runner(deployed).MigrateAsync(TestToken)).Should().BeEmpty();
        (await Runner(deployed).ValidateAsync(TestToken)).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0012_FR024_AScriptThatAlsoStandsForAStepOfAnotherKind_NamesNoEfCoreMigration() {
        // EF Core's history cannot say whether the database has the step's table.
        (await DumpAsync(("V20260101000000__own.sql", "CREATE TABLE own (id INTEGER PRIMARY KEY);")))
            .Should().Contain("raw_items").And.NotContain("elarion: ef-migration");
    }

    private async Task<string> DumpAsync(params (string, string)[] scripts) {
        var folder = Directory.CreateTempSubdirectory("elarion_ef_dump_").FullName;
        try {
            var services = Registrations(fixture.CreateConnectionString());
            services.AddSingleton<IMigrationStepSource>(new WrittenScripts(scripts));
            var output = new StringWriter();
            var file = Path.Combine(folder, "baseline.sql");
            var exitCode = await ElarionCommands.RunAsync(services,
                new HostingEnvironment { ContentRootPath = folder, EnvironmentName = Environments.Development },
                ["db", "dump", "--output", file], output, TestToken);
            exitCode.Should().Be(0, output.ToString());
            return await File.ReadAllTextAsync(file, TestToken);
        }
        finally {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static DbContextOptions<RawDbContext> Options(string connectionString, bool snakeCase) {
        var options = new DbContextOptionsBuilder<RawDbContext>().UseSqlite(connectionString);
        if (snakeCase) options.UseSnakeCaseNamingConvention();
        return options.Options;
    }

    private static IMigrationRunner CreateEfExitRunner(string connectionString) {
        var options = new MigrationOptions();
        options.AddScripts(typeof(MigrationPlanEntityFrameworkSqliteTests).Assembly,
            SqliteMigrationRunnerIntegrationTests.ScriptPrefix + "EfExit.");
        return new SqliteMigrationRunner(connectionString, options);
    }

    private static ServiceProvider BuildProvider(string connectionString) {
        return Registrations(connectionString).BuildServiceProvider();
    }

    private static ServiceCollection Registrations(string connectionString) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<RawDbContext>(o => o.UseSqlite(connectionString));
        services.AddElarionSqlite(connectionString);
        services.AddElarionMigrations(o => {
            o.ApplyOnStartup = false;
            o.AddEntityFrameworkMigrations<RawDbContext>();
        });
        return services;
    }

    public sealed class RawDbContext(DbContextOptions<RawDbContext> options) : DbContext(options);

    [DbContext(typeof(RawDbContext))]
    [Migration("20260903000100_RawStatements")]
    public sealed class RawStatements : Migration {
        protected override void Up(MigrationBuilder migrationBuilder) {
            migrationBuilder.Sql("CREATE TABLE raw_items (id integer PRIMARY KEY, name text NOT NULL)");
            migrationBuilder.Sql("INSERT INTO raw_items (id, name) VALUES (1, 'one'), (2, 'two')");
        }
    }
}
