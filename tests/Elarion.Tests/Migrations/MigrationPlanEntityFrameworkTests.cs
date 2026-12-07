using AwesomeAssertions;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Migrations;
using Elarion.Migrations.EntityFrameworkCore;
using Elarion.Sql.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// ADR-0081 on the EF tier: EF Core migrations are plan steps, so an EF expand migration, a C# backfill and an
/// EF contract migration interleave in one ordered sequence, one history and one lock — and a database EF
/// already migrated is adopted without a baseline.
/// </summary>
[Trait("Category", "Integration")]
public sealed class MigrationPlanEntityFrameworkTests(PostgreSqlMigrationsFixture fixture)
    : IClassFixture<PostgreSqlMigrationsFixture> {
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Migrate_InterleavesEfMigrationsWithACodeBackfill() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);
        await using var provider = BuildProvider(connectionString);
        var runner = provider.GetRequiredService<IMigrationRunner>();

        var pending = await runner.GetPendingAsync(TestToken);
        pending.Select(p => $"{p.Kind}:{p.Version}").Should().Equal(
            "ef:20260901000100", "code:20260901000200", "ef:20260901000300");
        pending[0].Name.Should().Be("20260901000100_CreateWidgets");
        pending[0].Description.Should().Be("CreateWidgets");

        var applied = await runner.MigrateAsync(TestToken);

        // The contract migration (slug NOT NULL) only succeeds because the backfill ran between the two EF steps.
        applied.Select(a => a.Outcome).Should().OnlyContain(o => o == MigrationOutcome.Applied);
        (await ScalarAsync(connectionString, "SELECT count(*) FROM widgets WHERE slug IN ('alpha', 'beta')"))
            .Should().Be(2L);
        (await ScalarAsync(connectionString, "SELECT is_nullable FROM information_schema.columns WHERE table_name = 'widgets' AND column_name = 'slug'"))
            .Should().Be("NO");

        // One Elarion history for all three kinds; EF's own table was kept truthful by the generated script.
        (await StringsAsync(connectionString, "SELECT kind || ':' || step_name FROM elarion_schema_history ORDER BY installed_rank"))
            .Should().Equal(
                "ef:20260901000100_CreateWidgets", "code:WidgetSlugBackfill", "ef:20260901000300_RequireSlug");
        (await StringsAsync(connectionString, "SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\" ORDER BY \"MigrationId\""))
            .Should().Equal("20260901000100_CreateWidgets", "20260901000300_RequireSlug");

        (await runner.MigrateAsync(TestToken)).Should().BeEmpty();
        (await runner.ValidateAsync(TestToken)).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Migrate_RunsTheEfStepsOfAContextOnTheSqlSession() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(connectionString);
        // The session is only asynchronously disposable; discovering the context's migrations must not dispose it
        // synchronously.
        services.AddElarionDbContext<WidgetDbContext>((options, connection) => options.UseNpgsql(connection));
        services.AddCodeMigration<WidgetSlugBackfill>();
        services.AddElarionMigrations(o => {
            o.ApplyOnStartup = false;
            o.AddEntityFrameworkMigrations<WidgetDbContext>();
        });
        await using var provider = services.BuildServiceProvider();

        var applied = await provider.GetRequiredService<IMigrationRunner>().MigrateAsync(TestToken);

        applied.Select(a => $"{a.Step.Kind}:{a.Outcome}").Should().Equal("ef:Applied", "code:Applied", "ef:Applied");
    }

    [Fact]
    public async Task Migrate_AdoptsADatabaseEfAlreadyMigrated_RecordingItsEfStepsAsSatisfied() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);
        await using var provider = BuildProvider(connectionString);

        // The first EF migration ran the pre-Elarion way, through EF's own migrator.
        await using (var scope = provider.CreateAsyncScope()) {
            var db = scope.ServiceProvider.GetRequiredService<WidgetDbContext>();
            await db.GetService<IMigrator>().MigrateAsync("20260901000100_CreateWidgets", TestToken);
        }

        var runner = provider.GetRequiredService<IMigrationRunner>();
        var applied = await runner.MigrateAsync(TestToken);

        applied.Select(a => $"{a.Step.Version}:{a.Outcome}").Should().Equal(
            "20260901000100:Satisfied", "20260901000200:Applied", "20260901000300:Applied");
    }

    [Fact]
    public async Task Migrate_ExecutesUnterminatedRawSqlOperationsExactlyAsMigrateAsyncDoes() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var planned = await fixture.CreateDatabaseAsync(TestToken);
        var viaEf = await fixture.CreateDatabaseAsync(TestToken);

        await using (var provider = BuildRawSqlProvider(planned)) {
            var applied = await provider.GetRequiredService<IMigrationRunner>().MigrateAsync(TestToken);
            applied.Select(a => a.Outcome).Should().OnlyContain(o => o == MigrationOutcome.Applied);
        }

        await using (var provider = BuildRawSqlProvider(viaEf)) {
            await using var scope = provider.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<RawSqlDbContext>().Database.MigrateAsync(TestToken);
        }

        foreach (var connectionString in new[] { planned, viaEf }) {
            (await StringsAsync(connectionString, "SELECT id::text || name FROM raw_items ORDER BY id"))
                .Should().Equal("1one", "2two");
            (await ScalarAsync(connectionString, "SELECT count(*) FROM pg_indexes WHERE indexname = 'ix_raw_items_name'"))
                .Should().Be(1L);
        }
    }

    [Fact]
    public async Task LeavingEfMigrations_ADeployedDatabaseKeepsItsHistory_AndRunsOnlyTheNewScript() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);
        await using (var provider = BuildProvider(connectionString))
            await provider.GetRequiredService<IMigrationRunner>().MigrateAsync(TestToken);

        var withoutEf = CreateEfExitRunner(connectionString);

        (await withoutEf.ValidateAsync(TestToken)).IsValid.Should().BeTrue();
        var applied = await withoutEf.MigrateAsync(TestToken);
        applied.Select(a => a.Step.Name).Should().Equal("V20261001000000__add_widget_color.sql");
        (await ScalarAsync(connectionString, "SELECT count(*) FROM widgets WHERE color IS NULL")).Should().Be(2L);
        (await StringsAsync(connectionString, "SELECT kind FROM elarion_schema_history ORDER BY installed_rank"))
            .Should().Equal("ef", "code", "ef", "sql");
    }

    [Fact]
    public async Task LeavingEfMigrations_ANewDatabaseStartsFromTheBaselineScript_WithoutEf() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);

        var applied = await CreateEfExitRunner(connectionString).MigrateAsync(TestToken);

        applied.Select(a => $"{a.Step.Name}:{a.Outcome}").Should().Equal(
            "B20260901000300__baseline.sql:Baseline", "V20261001000000__add_widget_color.sql:Applied");
        (await ScalarAsync(connectionString, "SELECT count(*) FROM information_schema.columns WHERE table_name = 'widgets'"))
            .Should().Be(4L);
        (await ScalarAsync(connectionString, "SELECT to_regclass('\"__EFMigrationsHistory\"') IS NULL")).Should().Be(true);
    }

    [Fact]
    public async Task LeavingEfMigrations_ADatabaseBehindTheLastEfMigration_IsRefused() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);
        var withoutEf = CreateEfExitRunner(connectionString);
        // A history that ends at the first EF migration, as a database that missed the later releases has it.
        await withoutEf.BaselineAsync("20260901000100", cancellationToken: TestToken);

        var act = () => withoutEf.MigrateAsync(TestToken);

        (await act.Should().ThrowAsync<MigrationException>()).Which.Message.Should()
            .Contain("ends at version 20260901000100").And.Contain("B20260901000300__baseline.sql");
    }

    /// <summary>The plan after the move: no EF step source, a baseline script at the last EF version, a new script.</summary>
    private static IMigrationRunner CreateEfExitRunner(string connectionString) {
        var options = new MigrationOptions();
        options.AddScripts(typeof(MigrationPlanEntityFrameworkTests).Assembly,
            MigrationScriptDiscoveryTests.ScriptPrefix + "EfExit.");
        return new PostgreSqlMigrationRunner(connectionString, options);
    }

    private static ServiceProvider BuildRawSqlProvider(string connectionString) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<RawSqlDbContext>(o => o.UseNpgsql(connectionString));
        services.AddElarionPostgreSql(connectionString);
        services.AddElarionMigrations(o => {
            o.ApplyOnStartup = false;
            o.AddEntityFrameworkMigrations<RawSqlDbContext>();
        });
        return services.BuildServiceProvider();
    }

    private static ServiceProvider BuildProvider(string connectionString) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<WidgetDbContext>(o => o.UseNpgsql(connectionString));
        services.AddElarionPostgreSql(connectionString);
        services.AddCodeMigration<WidgetSlugBackfill>();
        services.AddElarionMigrations(o => {
            o.ApplyOnStartup = false;
            o.AddEntityFrameworkMigrations<WidgetDbContext>();
        });
        return services.BuildServiceProvider();
    }

    private static async Task<object?> ScalarAsync(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestToken);
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(TestToken);
    }

    private static async Task<IReadOnlyList<string>> StringsAsync(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(TestToken);
        var values = new List<string>();
        while (await reader.ReadAsync(TestToken)) values.Add(reader.GetString(0));

        return values;
    }

    public sealed class WidgetDbContext(DbContextOptions<WidgetDbContext> options) : DbContext(options);

    /// <summary>Expand: adds the table and a nullable column the backfill will fill.</summary>
    [DbContext(typeof(WidgetDbContext))]
    [Migration("20260901000100_CreateWidgets")]
    public sealed class CreateWidgets : Migration {
        protected override void Up(MigrationBuilder migrationBuilder) {
            migrationBuilder.CreateTable(
                "widgets",
                table => new {
                    id = table.Column<int>(nullable: false),
                    name = table.Column<string>(nullable: false),
                    slug = table.Column<string>(nullable: true)
                },
                constraints: table => table.PrimaryKey("pk_widgets", x => x.id));
            migrationBuilder.InsertData("widgets", ["id", "name"], ["integer", "text"],
                new object[,] { { 1, "Alpha" }, { 2, "Beta" } });
        }
    }

    /// <summary>Contract: tightens the column the backfill filled.</summary>
    [DbContext(typeof(WidgetDbContext))]
    [Migration("20260901000300_RequireSlug")]
    public sealed class RequireSlug : Migration {
        protected override void Up(MigrationBuilder migrationBuilder) {
            migrationBuilder.AlterColumn<string>("slug", "widgets", nullable: false, oldClrType: typeof(string),
                oldNullable: true);
        }
    }

    /// <summary>The C# step between the two EF migrations.</summary>
    public sealed class WidgetSlugBackfill : ICodeMigration {
        public string Version => "20260901000200";

        public string Description => "backfill widget slugs";

        public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
            return context.ExecuteSqlAsync("UPDATE widgets SET slug = lower(name)", cancellationToken);
        }
    }

    public sealed class RawSqlDbContext(DbContextOptions<RawSqlDbContext> options) : DbContext(options);

    /// <summary>Raw SQL operations without a trailing semicolon: a concatenated script would run them together.</summary>
    [DbContext(typeof(RawSqlDbContext))]
    [Migration("20260902000100_RawStatements")]
    public sealed class RawStatements : Migration {
        protected override void Up(MigrationBuilder migrationBuilder) {
            migrationBuilder.Sql("CREATE TABLE raw_items (id integer PRIMARY KEY, name text NOT NULL)");
            migrationBuilder.Sql("INSERT INTO raw_items (id, name) VALUES (1, 'one'), (2, 'two')");
        }
    }

    /// <summary>Suppressed transaction: the step must opt out of the plan's transaction.</summary>
    [DbContext(typeof(RawSqlDbContext))]
    [Migration("20260902000200_ConcurrentIndex")]
    public sealed class ConcurrentIndex : Migration {
        protected override void Up(MigrationBuilder migrationBuilder) {
            migrationBuilder.Sql("CREATE INDEX CONCURRENTLY ix_raw_items_name ON raw_items (name)",
                suppressTransaction: true);
        }
    }
}
