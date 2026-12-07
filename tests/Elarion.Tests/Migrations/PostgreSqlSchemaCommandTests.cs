using AwesomeAssertions;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Migrations;
using Elarion.Migrations.EntityFrameworkCore;
using Elarion.Sql.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The database commands on PostgreSQL (Docker-gated). The throwaway database lives on the same server; <c>db dump</c>
/// runs the container's own <c>pg_dump</c>, so that the test does not depend on the client tools of the machine.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlSchemaCommandTests(PostgreSqlMigrationsFixture fixture)
    : SchemaCommandScenarios, IClassFixture<PostgreSqlMigrationsFixture> {
    protected override string ScriptPrefix => MigrationScriptDiscoveryTests.ScriptPrefix + "Streams.";

    protected override string CountTablesSql =>
        "SELECT count(*) FROM pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema')";

    protected override string? DumpTool => fixture.IsAvailable
        ? $"docker exec -e PGUSER -e PGPASSWORD -e PGDATABASE {fixture.ContainerId} pg_dump"
        : null;

    protected override async Task<string> CreateDatabaseAsync() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        return await fixture.CreateDatabaseAsync(TestToken);
    }

    protected override void AddProvider(IServiceCollection services, string connectionString) {
        services.AddElarionPostgreSql(connectionString);
    }

    protected override async Task ExecuteAsync(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(TestToken);
    }

    protected override async Task<long> CountAsync(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestToken);
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(TestToken), System.Globalization.CultureInfo.InvariantCulture);
    }

    protected override string Table(string schema, string table) => $"{schema}.{table}";

    protected override Task<long> CountScratchDatabasesAsync(string connectionString, string output) {
        return CountAsync(connectionString, "SELECT count(*) FROM pg_database WHERE datname LIKE 'elarion\\_scratch\\_%'");
    }

    [Fact]
    public async Task Snapshot_RunsCodeAndEfCoreSteps_OnTheThrowawayDatabase() {
        var connectionString = await CreateDatabaseAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(connectionString);
        services.AddElarionDbContext<MigrationPlanEntityFrameworkTests.WidgetDbContext>(
            (options, connection) => options.UseNpgsql(connection));
        services.AddCodeMigration<MigrationPlanEntityFrameworkTests.WidgetSlugBackfill>();
        services.AddElarionMigrations(o => {
            o.ApplyOnStartup = false;
            o.AddEntityFrameworkMigrations<MigrationPlanEntityFrameworkTests.WidgetDbContext>();
        });

        var (exitCode, output) = await RunAsync(services, "db", "snapshot");

        exitCode.Should().Be(0, output);
        var snapshot = await SchemaSnapshot.ReadFileAsync(Path.Combine(ContentRoot, SchemaSnapshot.FileName), TestToken);
        snapshot.Streams.Single().Steps.Select(s => $"{s.Kind}:{s.Name}").Should().Equal(
            "ef:20260901000100_CreateWidgets", "code:WidgetSlugBackfill", "ef:20260901000300_RequireSlug");
        var widgets = snapshot.Tables.Should().ContainSingle().Which;
        widgets.QualifiedName.Should().Be("public.widgets");
        widgets.FindColumn("slug")!.Nullable.Should().BeFalse("the contract migration ran after the backfill");
        widgets.FindColumn("id")!.Type.Should().Be("int4");
        (await CountAsync(connectionString, CountTablesSql)).Should().Be(0);
    }

    [Fact]
    public async Task Describe_ReadsTypesKeysChecksEnumsAndComments_AndLeavesOutWhatIsNotTheApplicationsSchema() {
        var connectionString = await CreateDatabaseAsync();
        await ExecuteAsync(connectionString,
            """
            CREATE TYPE mood AS ENUM ('sad', 'happy');
            CREATE DOMAIN email AS text NOT NULL;
            CREATE TABLE things (
              id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
              serial_no serial,
              code varchar(20) NOT NULL UNIQUE,
              tags text[],
              feeling mood,
              contact email,
              kind text NOT NULL DEFAULT 'a' CHECK (kind IN ('a', 'b')),
              total numeric GENERATED ALWAYS AS (id * 2) STORED,
              a int, b int
            );
            CREATE UNIQUE INDEX ux_things_ab ON things (b, a);
            CREATE UNIQUE INDEX ux_things_partial ON things (a) WHERE a > 0;
            COMMENT ON TABLE things IS 'A thing.';
            COMMENT ON COLUMN things.code IS 'The code.';
            CREATE VIEW thing_codes AS SELECT id, code FROM things;
            CREATE TABLE elarion_schema_history (id int);
            CREATE TABLE "__EFMigrationsHistory" (id int);
            CREATE TABLE events (at date NOT NULL) PARTITION BY RANGE (at);
            CREATE TABLE events_2026 PARTITION OF events FOR VALUES FROM ('2026-01-01') TO ('2027-01-01');
            """);
        await using var provider = Services(connectionString).BuildServiceProvider();
        var tools = provider.GetRequiredService<IMigrationDatabaseTools>();

        var schema = await tools.DescribeAsync(new SchemaDescribeOptions {
            ExcludedHistories = [new MigrationHistoryLocation { TableName = "elarion_schema_history" }]
        }, TestToken);

        schema.DefaultSchema.Should().Be("public");
        schema.Tables.Select(t => t.QualifiedName).Should().Equal("public.events", "public.thing_codes", "public.things");
        schema.FindTable("thing_codes")!.Kind.Should().Be(SchemaTableKind.View);
        var things = schema.FindTable("things")!;
        things.Comment.Should().Be("A thing.");
        things.PrimaryKey.Should().Equal("id");
        things.UniqueKeys.Select(k => string.Join(",", k)).Should().Equal("b,a", "code");
        Column("id").Should().BeEquivalentTo(new { Type = "int8", Nullable = false, Identity = true });
        Column("serial_no").Should().BeEquivalentTo(new { Type = "int4", Identity = true });
        Column("code").Should().BeEquivalentTo(new { Type = "varchar", Comment = "The code." });
        Column("tags").Should().BeEquivalentTo(new { Type = "_text", Nullable = true });
        Column("feeling").Type.Should().Be("mood");
        Column("contact").Should().BeEquivalentTo(new { Type = "text", Nullable = false }, "a domain is described by its base type");
        Column("kind").Values.Should().Equal("a", "b");
        Column("total").Generated.Should().BeTrue();
        schema.Enums.Should().ContainSingle().Which.Labels.Should().Equal("sad", "happy");

        SchemaColumn Column(string name) => things.FindColumn(name)!;
    }
}
