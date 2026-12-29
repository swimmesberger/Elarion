using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The database commands on SQLite: the throwaway database is a temporary file, and <c>db dump</c> writes the schema
/// table's statements.
/// </summary>
public sealed class SqliteSchemaCommandTests(SqliteMigrationsFixture fixture)
    : SchemaCommandScenarios, IClassFixture<SqliteMigrationsFixture> {
    protected override string ScriptPrefix => "Elarion.Tests.Migrations.SqliteScripts.Streams.";

    protected override string CountTablesSql => "SELECT count(*) FROM sqlite_schema WHERE type = 'table'";

    protected override Task<string> CreateDatabaseAsync() {
        return Task.FromResult(fixture.CreateConnectionString());
    }

    protected override void AddProvider(IServiceCollection services, string connectionString) {
        services.AddElarionSqlite(connectionString);
    }

    protected override async Task ExecuteAsync(string connectionString, string sql) {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(TestToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(TestToken);
    }

    protected override async Task<long> CountAsync(string connectionString, string sql) {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(TestToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(TestToken), System.Globalization.CultureInfo.InvariantCulture);
    }

    protected override string Table(string schema, string table) => $"{schema}_{table}";

    protected override Task<long> CountScratchDatabasesAsync(string connectionString, string output) {
        var path = System.Text.RegularExpressions.Regex.Match(output, "Migrating (?<path>.+?) with the migration plan").Groups["path"].Value;
        path.Should().Contain("elarion_scratch_");
        return Task.FromResult(File.Exists(path) ? 1L : 0L);
    }

    // The settings table as the EF Core mapping before ADR-0145 created it, with two columns of the application's own.
    protected override string AdoptedTablesStep =>
        """
        CREATE TABLE "elarion_settings" (
            "kind" TEXT NOT NULL, "owner" TEXT NOT NULL, "key" TEXT NOT NULL, "value" TEXT NULL, "protection" TEXT NULL,
            "updated_on_utc" TEXT NOT NULL, "version" INTEGER NOT NULL,
            "note" TEXT NULL, "Rank" INTEGER NOT NULL DEFAULT 3,
            CONSTRAINT "PK_elarion_settings" PRIMARY KEY ("kind", "owner", "key")
        );
        CREATE TABLE orders (id INTEGER PRIMARY KEY, title TEXT NOT NULL);
        CREATE INDEX ix_orders_title ON orders (title);
        CREATE VIEW noted_settings AS SELECT key, note FROM elarion_settings WHERE note IS NOT NULL;
        """;

    protected override IReadOnlyList<string> AdoptedColumns => ["elarion_settings.note", "elarion_settings.Rank"];

    protected override void AddAdoptingStores(IServiceCollection services) {
        services.AddElarionSqlSettings();
    }

    protected override string OwnObjectsStep =>
        """
        CREATE TABLE orders (id INTEGER PRIMARY KEY AUTOINCREMENT, title TEXT NOT NULL, touched INTEGER NOT NULL DEFAULT 0);
        CREATE INDEX ix_orders_title ON orders (title);
        CREATE VIEW titles AS SELECT title FROM orders;
        CREATE TRIGGER tr_orders_touch AFTER UPDATE OF title ON orders BEGIN
            UPDATE orders SET touched = 1 WHERE id = NEW.id;
        END;
        """;

    protected override string BesideObjectsStep =>
        """
        CREATE TABLE app_lines (id INTEGER PRIMARY KEY, order_id INTEGER REFERENCES orders (id));
        CREATE INDEX app_ix_lines ON app_lines (order_id);
        CREATE VIEW app_orders AS SELECT id FROM orders;
        CREATE TRIGGER app_tr_lines AFTER INSERT ON app_lines BEGIN
            UPDATE orders SET touched = 1 WHERE id = NEW.order_id;
        END;
        ALTER TABLE orders ADD COLUMN app_note TEXT;
        CREATE INDEX app_ix_orders ON orders (app_note);
        CREATE TRIGGER app_tr_orders AFTER INSERT ON orders BEGIN
            DELETE FROM app_lines WHERE order_id = NEW.id;
        END;
        """;

    // SQLite keeps the text of an added column, so these are written as the dump writes them.
    protected override string OnOtherTablesStep =>
        """
        ALTER TABLE elarion_queue_messages ADD COLUMN "note" TEXT DEFAULT ('new') NOT NULL;
        CREATE INDEX ix_messages_note ON elarion_queue_messages (note);
        CREATE TRIGGER tr_messages_note AFTER UPDATE OF note ON elarion_queue_messages BEGIN
            DELETE FROM contacts_people WHERE name = NEW.note;
        END;
        ALTER TABLE contacts_people ADD COLUMN "rank" INTEGER;
        CREATE UNIQUE INDEX ux_people_rank ON contacts_people (rank);
        """;

    // Each of these streams has triggers.
    protected override void AddStoresWithObjects(IServiceCollection services) {
        services.AddElarionQueues(configure: static options => options.RunWorker = false).AddElarionJobs().AddElarionWorkflows();
    }

    protected override async Task<IReadOnlyList<string>> ObjectsAsync(string connectionString) {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(TestToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT type || ' ' || name || ' ' || coalesce(sql, '') FROM sqlite_schema ORDER BY 1";
        await using var reader = await command.ExecuteReaderAsync(TestToken);
        var lines = new List<string>();
        while (await reader.ReadAsync(TestToken)) lines.Add(reader.GetString(0));
        return lines;
    }

    [Fact]
    public async Task Describe_ReadsTheRowIdKeysChecksAndComputedColumns() {
        var connectionString = await CreateDatabaseAsync();
        await ExecuteAsync(connectionString,
            """
            CREATE TABLE things (
              id INTEGER PRIMARY KEY,
              code text NOT NULL UNIQUE,
              kind TEXT NOT NULL DEFAULT 'a' CHECK (kind IN ('a', 'b')),
              total INTEGER GENERATED ALWAYS AS (id * 2) STORED,
              a INTEGER, b INTEGER
            );
            CREATE UNIQUE INDEX ux_things_ab ON things (b, a);
            CREATE UNIQUE INDEX ux_things_partial ON things (a) WHERE a > 0;
            CREATE TABLE pairs (left_id TEXT, right_id TEXT, PRIMARY KEY (left_id, right_id)) WITHOUT ROWID;
            CREATE VIEW thing_codes AS SELECT id, code FROM things;
            CREATE TABLE contacts_elarion_schema_history (id INTEGER);
            CREATE TABLE "__EFMigrationsHistory" (id INTEGER);
            """);
        var tools = new SqliteMigrationDatabaseTools(connectionString);

        var schema = await tools.DescribeAsync(new SchemaDescribeOptions {
            ExcludedHistories = [new MigrationHistoryLocation { Schema = "contacts", TableName = "elarion_schema_history" }]
        }, TestToken);

        schema.DefaultSchema.Should().BeNull();
        schema.Tables.Select(t => t.Name).Should().Equal("pairs", "thing_codes", "things");
        var things = schema.FindTable("things")!;
        things.FindColumn("id")!.Should().BeEquivalentTo(new { Type = "INTEGER", Identity = true, Nullable = false });
        things.FindColumn("code")!.Type.Should().Be("TEXT");
        things.FindColumn("kind")!.Values.Should().Equal("a", "b");
        things.FindColumn("total")!.Generated.Should().BeTrue();
        things.UniqueKeys.Select(k => string.Join(",", k)).Should().Equal("b,a", "code");
        things.UniqueConstraints.Should().BeEquivalentTo(new[] {
            new SchemaUniqueConstraint { Name = "sqlite_autoindex_things_1", Columns = ["code"] },
            new SchemaUniqueConstraint { Name = "ux_things_ab", Columns = ["b", "a"] },
            new SchemaUniqueConstraint { Name = "ux_things_partial", Columns = ["a"], Partial = true }
        }, options => options.WithStrictOrdering(), "a rowid key has no index to name");
        var pairs = schema.FindTable("pairs")!;
        pairs.UniqueConstraints.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Name = "sqlite_autoindex_pairs_1", Primary = true });
        pairs.PrimaryKey.Should().Equal("left_id", "right_id");
        pairs.Columns.Should().OnlyContain(c => !c.Identity);
        schema.FindTable("thing_codes")!.Kind.Should().Be(SchemaTableKind.View);
    }

    [Fact]
    public async Task Snapshot_DescribesNoStatement_BecauseSqliteDescribesNone() {
        var connectionString = await CreateDatabaseAsync();

        var (exitCode, output) = await RunAsync(Services(connectionString), "db", "snapshot");

        exitCode.Should().Be(0, output);
        output.Should().NotContain("Described");
        var snapshot = await SchemaSnapshot.ReadFileAsync(Path.Combine(ContentRoot, SchemaSnapshot.FileName), TestToken);
        snapshot.Statements.Should().BeNull("a provider that describes no statement leaves the list out");
    }

    [Fact]
    public async Task Dump_IsAScriptThatBuildsTheStreamsTables() {
        var connectionString = await CreateDatabaseAsync();
        (await RunAsync(Services(connectionString), "db", "dump", "--stream", "Contacts")).ExitCode.Should().Be(0);
        var script = await File.ReadAllTextAsync(Path.Combine(ContentRoot, "Migrations", "B3__baseline.sql"), TestToken);

        var target = await CreateDatabaseAsync();
        await ExecuteAsync(target, script);

        (await CountAsync(target, "SELECT count(*) FROM pragma_table_info('contacts_people')")).Should().Be(3);
        (await CountAsync(target, CountTablesSql)).Should().Be(1);
    }
}
