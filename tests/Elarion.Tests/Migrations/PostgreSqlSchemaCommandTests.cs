using System.Text.RegularExpressions;
using AwesomeAssertions;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Identity.PostgreSql;
using Elarion.Migrations;
using Elarion.Migrations.EntityFrameworkCore;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
    // The read a page of 'SELECT id, name, email FROM contacts.people WHERE id = @p0' runs, as the generator registers it.
    private const string PageRead = Elarion.Sql.SqlPagingExtensions.PagePrefix
                                    + "SELECT id, name, email FROM contacts.people WHERE id = @p0"
                                    + Elarion.Sql.SqlPagingExtensions.PageSuffix;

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
        // Only the command's own: the test classes share the server, and others run such commands at the same time.
        var names = System.Text.RegularExpressions.Regex.Matches(output, "elarion_scratch_[0-9a-f]+").Select(static match => match.Value)
            .Distinct().ToList();
        names.Should().NotBeEmpty();
        return CountAsync(connectionString, $"SELECT count(*) FROM pg_database WHERE datname IN ('{string.Join("', '", names)}')");
    }

    // A DROP DATABASE that the command timeout cancels can leave a database that PostgreSQL refuses to connect to.
    [Fact]
    public async Task Reset_OutlastsTheCommandTimeout() {
        var settings = new NpgsqlConnectionStringBuilder(await CreateDatabaseAsync());
        var (database, connectionString) = (settings.Database!, settings.ConnectionString);
        settings.CommandTimeout = 1;
        await using var services = new ServiceCollection().AddLogging()
            .AddElarionPostgreSql(settings.ConnectionString).BuildServiceProvider();
        var tools = services.GetRequiredService<IMigrationDatabaseTools>();

        await fixture.KeepWaitingAsync(database, TimeSpan.FromSeconds(2), () => tools.ResetAsync(TestToken), TestToken);

        (await CountAsync(connectionString, CountTablesSql)).Should().Be(0, "the new database takes connections");
    }

    // The stock Identity tables and the settings table, as EF Core migrations created them, with columns of the
    // application's own whose types and defaults the script has to define first, a table that references a user, and a
    // view that reads one of the columns.
    protected override string AdoptedTablesStep {
        get {
            using var stock = new StockIdentityContext(
                new DbContextOptionsBuilder<StockIdentityContext>().UseNpgsql("Host=unused").Options);
            return stock.Database.GenerateCreateScript() +
                   """
                   CREATE TABLE elarion_settings (
                       kind character varying(64) NOT NULL,
                       owner character varying(256) NOT NULL,
                       key character varying(512) NOT NULL,
                       value text,
                       protection character varying(64),
                       updated_on_utc timestamp with time zone NOT NULL,
                       version integer NOT NULL,
                       CONSTRAINT "PK_elarion_settings" PRIMARY KEY (kind, owner, key)
                   );
                   CREATE TYPE mood AS ENUM ('fine', 'tired');
                   CREATE FUNCTION first_mood() RETURNS mood LANGUAGE sql IMMUTABLE AS $$ SELECT 'fine'::public.mood $$;
                   ALTER TABLE elarion_settings ADD COLUMN "Note" character varying(40) DEFAULT 'it''s new';
                   ALTER TABLE elarion_settings ADD COLUMN mood mood NOT NULL DEFAULT first_mood();
                   ALTER TABLE elarion_settings ADD COLUMN key_length integer GENERATED ALWAYS AS (length(key)) STORED;
                   ALTER TABLE "AspNetUsers" ADD COLUMN "NickName" character varying(30);
                   COMMENT ON COLUMN "AspNetUsers"."NickName" IS 'the person''s own';
                   CREATE TABLE orders (
                       id uuid PRIMARY KEY,
                       user_id uuid NOT NULL CONSTRAINT fk_orders_user REFERENCES "AspNetUsers" ("Id")
                   );
                   CREATE VIEW nicknames AS SELECT "Id" AS id, "NickName" AS nickname FROM "AspNetUsers";
                   """;
        }
    }

    protected override IReadOnlyList<string> AdoptedColumns =>
        ["elarion_settings.Note", "elarion_settings.mood", "elarion_settings.key_length", "users.NickName"];

    protected override void AddAdoptingStores(IServiceCollection services) {
        services.AddElarionSqlSettings();
        PostgreSqlIdentityFixture.AddWebParts(services);
        services.AddElarionIdentity<SqlUser, SqlRole>()
            .AddElarionPostgreSqlStores<SqlUser, SqlRole, Guid>(
                static options => options.AspNetTables = AspNetIdentityTables.Rename);
    }

    // The description of a schema has no length and no foreign key.
    protected override async Task<IReadOnlyList<string>> ColumnsAsync(string connectionString) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT a.attrelid::regclass::text || '.' || a.attname || ' ' || format_type(a.atttypid, a.atttypmod)
                   || CASE WHEN a.attnotnull THEN ' not null' ELSE '' END || a.attgenerated::text || a.attidentity::text
                   || coalesce(' ' || pg_get_expr(d.adbin, d.adrelid), '') || coalesce(' -- ' || col_description(a.attrelid, a.attnum), '')
            FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid
            LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
            WHERE c.relnamespace = 'public'::regnamespace AND c.relkind IN ('r', 'v') AND a.attnum > 0 AND NOT a.attisdropped
            UNION ALL
            SELECT conrelid::regclass::text || ' ' || conname || ' ' || pg_get_constraintdef(oid) FROM pg_constraint
            WHERE connamespace = 'public'::regnamespace
            ORDER BY 1
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(TestToken);
        var lines = new List<string>();
        while (await reader.ReadAsync(TestToken)) lines.Add(reader.GetString(0));
        lines.Should().Contain("elarion_settings.Note character varying(40) 'it''s new'::character varying");
        return lines;
    }

    [Fact]
    public async Task Spec0152_FR023_DumpAdopted_KeepsAStreamThatRunsFirst_ForTheApplicationsSteps() {
        // The steps of an application use what such a stream creates: here the function of search, in a column on a table
        // that a store's stream took over and in one on a table of the application's own.
        var deployed = await CreateDatabaseAsync();
        (string, string)[] old = [
            ("V1__first.sql", AdoptedTablesStep),
            ("V2__search.sql",
                """
                ALTER TABLE elarion_settings ADD COLUMN search_text text GENERATED ALWAYS AS (elarion_search_text(key)) STORED;
                CREATE TABLE clients (
                    id uuid PRIMARY KEY,
                    name text NOT NULL,
                    search_text text NOT NULL GENERATED ALWAYS AS (elarion_search_text(name)) STORED
                );
                """)
        ];

        var dump = await RunAsync(WithSearch(deployed, old), DumpArguments("--adopted"));

        dump.ExitCode.Should().Be(0, dump.Output);
        dump.Output.Should().Contain("elarion_settings.search_text");
        (await CountScratchDatabasesAsync(deployed, dump.Output)).Should().Be(0);
        var file = Path.Combine(ContentRoot, "Migrations", "B2__baseline.sql");
        var script = await File.ReadAllTextAsync(file, TestToken);
        script.Should().Contain("CREATE TABLE public.clients").And.NotContain("CREATE FUNCTION public.elarion_search_text")
            .And.NotContain("CREATE TABLE public.elarion_settings");

        var created = await CreateDatabaseAsync();
        var first = await RunAsync(WithSearch(created, [.. old, (Path.GetFileName(file), script)]), "db", "migrate");
        first.ExitCode.Should().Be(0, first.Output);
        first.Output.Should().Contain("baseline  B2__baseline.sql").And.NotContain("V2__search.sql");
        (await ColumnsAsync(created)).Should().Contain(line => line.StartsWith("clients.search_text text not null"))
            .And.Contain(line => line.StartsWith("elarion_settings.search_text text"));
    }

    private ServiceCollection WithSearch(string connectionString, (string FileName, string Text)[] scripts) {
        var services = ApplicationServices(connectionString, stores: true, scripts);
        services.AddElarionPostgreSqlSearch();
        return services;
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
    public async Task Snapshot_DescribesTheApplicationsStatements_OnTheThrowawayDatabase() {
        var connectionString = await CreateDatabaseAsync();
        var services = Services(connectionString);
        services.Replace(ServiceDescriptor.Singleton<ISchemaStatementSource>(new Statements(
            "SELECT id, name, email FROM contacts.people WHERE id = @p0",
            "SELECT count(*) AS n FROM contacts.people WHERE id = ANY(@p0)",
            "SELECT p.name, i.id AS invoice FROM billing.invoices i LEFT JOIN contacts.people p ON p.id = i.person_id",
            "SELECT phone FROM contacts.people",
            "SELECT id FROM nowhere",
            PageRead)));

        var (exitCode, output) = await RunAsync(services, "db", "snapshot");

        exitCode.Should().Be(0, output);
        output.Should().Contain("Described 6 statement(s); the database refuses 2")
            .And.Contain("refused   42703").And.Contain("refused   42P01");
        var snapshot = await SchemaSnapshot.ReadFileAsync(Path.Combine(ContentRoot, SchemaSnapshot.FileName), TestToken);
        var statements = snapshot.Statements.Should().NotBeNull().And.HaveCount(6).And.Subject!.ToDictionary(s => s.Text);

        // A page's derived-table read (ADR-0168): PostgreSQL follows each column through the derived table to its table.
        var page = statements[PageRead];
        page.Parameters.Should().Equal("int8");
        page.Columns.Select(c => (c.Name, c.Type, c.Nullable, c.Table, c.Column)).Should().Equal(
            ("id", "int8", false, "contacts.people", "id"),
            ("name", "text", false, "contacts.people", "name"),
            ("email", "text", true, "contacts.people", "email"));

        var byId = statements["SELECT id, name, email FROM contacts.people WHERE id = @p0"];
        byId.Error.Should().BeNull();
        byId.Parameters.Should().Equal("int8");
        byId.Columns.Select(c => (c.Name, c.Type, c.Nullable, c.Table, c.Column)).Should().Equal(
            ("id", "int8", false, "contacts.people", "id"),
            ("name", "text", false, "contacts.people", "name"),
            ("email", "text", true, "contacts.people", "email"));

        var count = statements["SELECT count(*) AS n FROM contacts.people WHERE id = ANY(@p0)"];
        count.Parameters.Should().Equal("_int8");
        count.Columns.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Name = "n", Type = "int8", Nullable = (bool?)null, Table = (string?)null, Column = (string?)null },
            "a computed column has no table column, so its nullability is not known");

        var joined = statements[
            "SELECT p.name, i.id AS invoice FROM billing.invoices i LEFT JOIN contacts.people p ON p.id = i.person_id"];
        joined.Parameters.Should().BeEmpty();
        // name is NOT NULL in its table, but the left join's inner side reads NULL without a match (ADR-0176).
        joined.Columns.Select(c => (c.Name, c.Nullable, c.Table, c.Column)).Should().Equal(
            ("name", true, "contacts.people", "name"), ("invoice", false, "billing.invoices", "id"));

        statements["SELECT phone FROM contacts.people"].Error!.Code.Should().Be("42703");
        statements["SELECT id FROM nowhere"].Error!.Code.Should().Be("42P01");
        (await CountScratchDatabasesAsync(connectionString, output)).Should().Be(0);
    }

    [Fact]
    public async Task Status_ExitsNonZero_WhenAStatementIsNotDescribedInTheSnapshot() {
        var connectionString = await CreateDatabaseAsync();
        var services = Services(connectionString);
        services.Replace(ServiceDescriptor.Singleton<ISchemaStatementSource>(new Statements("SELECT id FROM contacts.people")));
        (await RunAsync(services, "db", "snapshot")).ExitCode.Should().Be(0);
        (await RunAsync(services, "db", "migrate")).ExitCode.Should().Be(0);
        (await RunAsync(services, "db", "status")).ExitCode.Should().Be(0);

        services.Replace(ServiceDescriptor.Singleton<ISchemaStatementSource>(
            new Statements("SELECT id FROM contacts.people", "SELECT name\nFROM contacts.people")));
        var (exitCode, output) = await RunAsync(services, "db", "status");

        exitCode.Should().Be(1, output);
        output.Should().Contain("stale     statement not described: SELECT name FROM contacts.people")
            .And.Contain("write it again with 'db snapshot'");
    }

    [Fact]
    public async Task Snapshot_DescribesNoStatement_WhenTheApplicationHasNone() {
        var connectionString = await CreateDatabaseAsync();
        var services = Services(connectionString);
        services.Replace(ServiceDescriptor.Singleton<ISchemaStatementSource>(new Statements()));

        var (exitCode, output) = await RunAsync(services, "db", "snapshot");

        exitCode.Should().Be(0, output);
        output.Should().Contain("Described 0 statement(s).");
        var snapshot = await SchemaSnapshot.ReadFileAsync(Path.Combine(ContentRoot, SchemaSnapshot.FileName), TestToken);
        snapshot.Statements.Should().NotBeNull().And.BeEmpty(
            "an empty list says the statements were described, which lets the build report one that was not");
    }

    protected override string OwnObjectsStep =>
        """
        CREATE TYPE mood AS ENUM ('fine', 'tired');
        CREATE TYPE "Size" AS (width integer, height integer);
        CREATE DOMAIN email AS text CHECK (VALUE LIKE '%@%');
        CREATE SEQUENCE invoice_numbers START 1000;
        CREATE FUNCTION first_mood() RETURNS mood LANGUAGE sql IMMUTABLE AS $$ SELECT 'fine'::public.mood $$;
        CREATE FUNCTION touch() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN NEW.touched := true; RETURN NEW; END $$;
        COMMENT ON FUNCTION touch() IS 'The application''s own.';
        CREATE TABLE orders (
            id bigserial PRIMARY KEY, no bigint NOT NULL DEFAULT nextval('invoice_numbers'), size "Size", contact email,
            mood mood NOT NULL DEFAULT first_mood(), touched boolean NOT NULL DEFAULT false
        );
        CREATE TRIGGER tr_orders_touch BEFORE UPDATE ON orders FOR EACH ROW EXECUTE FUNCTION touch();
        CREATE PROCEDURE clear_orders() LANGUAGE sql AS $$ DELETE FROM public.orders $$;
        CREATE VIEW fine_orders AS SELECT id FROM orders WHERE mood = 'fine';
        CREATE SCHEMA reporting;
        CREATE TABLE reporting.totals (day date PRIMARY KEY, total numeric(12,2) NOT NULL);
        CREATE FUNCTION reporting.total(day date) RETURNS numeric LANGUAGE sql STABLE AS
            $$ SELECT t.total FROM reporting.totals t WHERE t.day = $1 $$;
        """;

    // Kinds that are no table, function or type too, and objects on the stream's own table and type.
    protected override string BesideObjectsStep =>
        """
        CREATE SCHEMA app_billing;
        COMMENT ON SCHEMA app_billing IS 'app_ schema';
        CREATE TABLE app_billing.app_lines (id bigserial PRIMARY KEY, mood mood);
        CREATE COLLATION app_collation (provider = libc, locale = 'C');
        CREATE TEXT SEARCH CONFIGURATION app_search (COPY = simple);
        CREATE TYPE app_kind AS ENUM ('a', 'b');
        CREATE SEQUENCE app_numbers;
        CREATE FUNCTION app_kind_of(mood) RETURNS app_kind LANGUAGE sql IMMUTABLE AS $$ SELECT 'a'::public.app_kind $$;
        CREATE CAST (mood AS app_kind) WITH FUNCTION app_kind_of(mood);
        CREATE FUNCTION app_touch() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NEW; END $$;
        CREATE INDEX app_ix_orders_contact ON orders (contact);
        CREATE TRIGGER app_tr_orders BEFORE INSERT ON orders FOR EACH ROW EXECUTE FUNCTION app_touch();
        ALTER TABLE orders ADD COLUMN app_note text;
        ALTER TABLE orders ADD CONSTRAINT app_ck_orders CHECK (id > 0);
        COMMENT ON TYPE mood IS 'app_ comment';
        CREATE PUBLICATION app_changes FOR TABLE orders;
        CREATE VIEW app_orders AS SELECT id FROM orders;
        """;

    // One of everything a table can get after it was made. The numbers come from an identity, from a sequence the column owns
    // and from one that stands alone, which pg_dump writes in three ways.
    protected override string OnOtherTablesStep =>
        """
        CREATE TYPE mood AS ENUM ('fine', 'tired');
        CREATE SEQUENCE message_numbers START 1000;
        CREATE FUNCTION is_short(text) RETURNS boolean LANGUAGE sql IMMUTABLE AS $$ SELECT length($1) < 40 $$;
        CREATE FUNCTION touch() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NEW; END $$;
        CREATE TABLE orders (id bigserial PRIMARY KEY);
        ALTER TABLE elarion_queue_messages ADD COLUMN note text NOT NULL DEFAULT 'it''s new';
        ALTER TABLE elarion_queue_messages ADD COLUMN "Mood" mood DEFAULT 'fine';
        ALTER TABLE elarion_queue_messages ADD COLUMN order_id bigint CONSTRAINT fk_messages_order REFERENCES orders (id);
        ALTER TABLE elarion_queue_messages ADD COLUMN own_no bigserial;
        ALTER TABLE elarion_queue_messages ADD COLUMN shared_no bigint NOT NULL DEFAULT nextval('message_numbers');
        ALTER TABLE elarion_queue_messages ADD CONSTRAINT ck_messages_note CHECK (is_short(note));
        ALTER TABLE elarion_queue_messages ADD CONSTRAINT ux_messages_own_no UNIQUE (own_no);
        COMMENT ON COLUMN elarion_queue_messages.note IS 'the application''s own';
        CREATE INDEX ix_messages_note ON elarion_queue_messages (note) WHERE "Mood" = 'fine';
        CREATE TRIGGER tr_messages_touch BEFORE UPDATE ON elarion_queue_messages FOR EACH ROW EXECUTE FUNCTION touch();
        ALTER TABLE contacts.people ADD COLUMN no bigint GENERATED BY DEFAULT AS IDENTITY (START 500);
        ALTER TABLE contacts.people ADD COLUMN name_length integer GENERATED ALWAYS AS (length(name)) STORED;
        ALTER TABLE contacts.people ADD CONSTRAINT ck_people_name CHECK (name <> '');
        CREATE INDEX ix_people_name ON contacts.people (name_length, name);
        """;

    protected override void AddStoresWithObjects(IServiceCollection services) {
        services.AddElarionQueues(configure: static options => options.RunWorker = false);
        services.AddElarionPostgreSqlBlobStore();
    }

    protected override async Task<IReadOnlyList<string>> ObjectsAsync(string connectionString) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestToken);
        await using var command = new NpgsqlCommand(
            """
            WITH own AS (SELECT oid FROM pg_namespace WHERE nspname NOT LIKE 'pg\_%' AND nspname <> 'information_schema')
            SELECT 'schema ' || nspname FROM pg_namespace WHERE oid IN (SELECT oid FROM own)
            UNION ALL
            SELECT 'relation ' || c.relkind::text || ' ' || c.oid::regclass || coalesce(' ' || pg_get_indexdef(i.indexrelid), '')
            FROM pg_class c LEFT JOIN pg_index i ON i.indexrelid = c.oid WHERE c.relnamespace IN (SELECT oid FROM own)
            UNION ALL
            SELECT 'column ' || a.attrelid::regclass || '.' || a.attname || ' ' || format_type(a.atttypid, a.atttypmod)
                   || CASE WHEN a.attnotnull THEN ' not null' ELSE '' END || a.attgenerated::text || a.attidentity::text
                   || coalesce(' ' || pg_get_expr(d.adbin, d.adrelid), '')
                   || coalesce(' from ' || pg_get_serial_sequence(a.attrelid::regclass::text, a.attname), '')
                   || coalesce(' -- ' || col_description(a.attrelid, a.attnum), '')
            FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid
            LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
            WHERE c.relnamespace IN (SELECT oid FROM own) AND c.relkind IN ('r', 'v') AND a.attnum > 0 AND NOT a.attisdropped
            UNION ALL
            SELECT 'sequence ' || seqrelid::regclass || ' ' || seqstart FROM pg_sequence
            UNION ALL
            SELECT 'constraint ' || conrelid::regclass || ' ' || conname || ' ' || pg_get_constraintdef(oid) FROM pg_constraint
            WHERE connamespace IN (SELECT oid FROM own)
            UNION ALL
            SELECT 'routine ' || pg_get_functiondef(p.oid) || coalesce(obj_description(p.oid, 'pg_proc'), '') FROM pg_proc p
            WHERE p.pronamespace IN (SELECT oid FROM own)
            UNION ALL
            SELECT 'type ' || t.typtype::text || ' ' || t.typname FROM pg_type t WHERE t.typnamespace IN (SELECT oid FROM own)
            UNION ALL
            SELECT 'trigger ' || pg_get_triggerdef(t.oid) FROM pg_trigger t WHERE NOT t.tgisinternal
            ORDER BY 1
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(TestToken);
        var lines = new List<string>();
        while (await reader.ReadAsync(TestToken)) lines.Add(reader.GetString(0));
        return [.. lines.Select(WithoutCastsOfAList)];

        // PostgreSQL writes state IN ('a', 'b') on a varchar column as a cast of the list, and after a dump and a restore as a
        // cast of each value.
        static string WithoutCastsOfAList(string line) {
            return line.StartsWith("relation i ", StringComparison.Ordinal) || line.StartsWith("constraint ", StringComparison.Ordinal)
                ? Regex.Replace(line, @"::character varying|::text(\[\])?|[()]", "")
                : line;
        }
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
        things.UniqueConstraints.Should().BeEquivalentTo(new[] {
            new SchemaUniqueConstraint { Name = "things_code_key", Columns = ["code"] },
            new SchemaUniqueConstraint { Name = "things_pkey", Columns = ["id"], Primary = true },
            new SchemaUniqueConstraint { Name = "ux_things_ab", Columns = ["b", "a"] },
            new SchemaUniqueConstraint { Name = "ux_things_partial", Columns = ["a"], Partial = true }
        }, options => options.WithStrictOrdering());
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

    [Fact]
    public async Task Snapshot_MarksTheOuterSideOfAJoinNullable_InAStatementWithParameters() {
        // Regression: the generic plan was asked for the text with its @p0, which PostgreSQL refuses.
        const string text = "SELECT p.name, i.id AS invoice FROM billing.invoices i LEFT JOIN contacts.people p "
                            + "ON p.id = i.person_id WHERE i.id >= @p0 AND p.email IS DISTINCT FROM @p1";
        var connectionString = await CreateDatabaseAsync();
        var services = Services(connectionString);
        services.Replace(ServiceDescriptor.Singleton<ISchemaStatementSource>(new Statements(text)));

        var (exitCode, output) = await RunAsync(services, "db", "snapshot");

        exitCode.Should().Be(0, output);
        var snapshot = await SchemaSnapshot.ReadFileAsync(Path.Combine(ContentRoot, SchemaSnapshot.FileName), TestToken);
        var joined = snapshot.Statements.Should().ContainSingle().Which;
        joined.Parameters.Should().Equal("int8", "text");
        joined.Columns.Select(c => (c.Name, c.Nullable)).Should().Equal(("name", true), ("invoice", false));
    }

    [Fact]
    public async Task Snapshot_DescribesARowRecordsStatement_FromWhichTheGeneratorWritesItsProperties() {
        // Spec 0040, FR-014 to FR-016 end to end: the generator registers the row record's statement, db snapshot
        // describes it on PostgreSQL, and the generator writes the record's properties from that description.
        const string record =
            """"
            #nullable enable
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Sql;

            namespace Sample.Billing;

            [SqlRecord(FromStatement = nameof(Query))]
            public sealed partial record InvoicePayer {
                public static SqlStatement Query(long minimum) => new(
                    $"""
                     SELECT i.id AS invoice, p.name AS payer_name, p.email FROM billing.invoices i
                     LEFT JOIN contacts.people p ON p.id = i.person_id WHERE i.id >= {minimum}
                     """);
            }

            public static class Payers {
                public static async Task<string?> FirstAsync(ISqlSession db, CancellationToken ct) {
                    var rows = await db.QueryAsync<InvoicePayer>(InvoicePayer.Query(1), ct);
                    long invoice = rows[0].Invoice;
                    return invoice + rows[0].PayerName + rows[0].Email;
                }
            }
            """";
        var connectionString = await CreateDatabaseAsync();
        var registered = RowRecordGeneration.RegisteredStatements(record);
        registered.Should().Equal(
            "SELECT i.id AS invoice, p.name AS payer_name, p.email FROM billing.invoices i\n"
            + "LEFT JOIN contacts.people p ON p.id = i.person_id WHERE i.id >= @p0");
        var services = Services(connectionString);
        services.Replace(ServiceDescriptor.Singleton<ISchemaStatementSource>(new Statements([.. registered])));

        var (exitCode, output) = await RunAsync(services, "db", "snapshot");

        exitCode.Should().Be(0, output);
        var snapshot = await File.ReadAllTextAsync(Path.Combine(ContentRoot, SchemaSnapshot.FileName), TestToken);
        var (errors, generated) = RowRecordGeneration.Compile(record, snapshot);
        errors.Should().BeEmpty();
        // name is NOT NULL in contacts.people, but the left join's inner side reads NULL without a match.
        generated.Should().Contain("public required long Invoice { get; init; }")
            .And.Contain("public string? PayerName { get; init; }")
            .And.Contain("public string? Email { get; init; }");
    }

    [Fact]
    public async Task MigrationAddFromDbContext_MigratesAFreshDatabaseToTheSchemaEnsureCreatedMakes_AndBaselineAdoptsOne() {
        // The script is written from the model alone; the configured database is never touched.
        var written = await RunAsync(ShopServices(await CreateDatabaseAsync(), null),
            "migration", "add", "create_schema", "--from-dbcontext", nameof(ShopDbContext));
        written.ExitCode.Should().Be(0, written.Output);
        var script = Directory.GetFiles(Path.Combine(ContentRoot, "Migrations"), "V*__create_schema.sql").Single();
        var version = Path.GetFileName(script)[1..15];

        var ensured = await CreateDatabaseAsync();
        await using (var context = new ShopDbContext(
                         new DbContextOptionsBuilder<ShopDbContext>().UseNpgsql(ensured).Options))
            (await context.Database.EnsureCreatedAsync(TestToken)).Should().BeTrue();

        var migrated = await CreateDatabaseAsync();
        var migrate = await RunAsync(ShopServices(migrated, script), "db", "migrate");
        migrate.ExitCode.Should().Be(0, migrate.Output);
        migrate.Output.Should().Contain("create_schema");

        var expected = await DescribeAsync(ensured);
        var actual = await DescribeAsync(migrated);
        expected.Tables.Select(t => t.Name).Should().BeEquivalentTo("shop_customers", "shop_orders");
        SchemaDrift.Compare(expected, actual).Should().BeEmpty();
        SchemaDrift.Compare(actual, expected).Should().BeEmpty();
        (await IndexesAsync(migrated)).Should().Equal(await IndexesAsync(ensured));

        // The database EnsureCreated made has the tables: the script fails there until db baseline records it as run.
        var refused = await RunAsync(ShopServices(ensured, script), "db", "migrate");
        refused.ExitCode.Should().Be(1, refused.Output);
        var baseline = await RunAsync(ShopServices(ensured, script), "db", "baseline", version);
        baseline.ExitCode.Should().Be(0, baseline.Output);
        var adopted = await RunAsync(ShopServices(ensured, script), "db", "migrate");
        adopted.ExitCode.Should().Be(0, adopted.Output);
        adopted.Output.Should().Contain("nothing to apply");
        (await RunAsync(ShopServices(ensured, script), "db", "baseline", version)).ExitCode.Should().Be(1,
            "a database with history is never baselined again");
    }

    [Fact]
    public async Task SnapshotAndStatus_CompareEveryEfModelWithTheSnapshot_InTheCatalogsTypesAndSpelling() {
        var connectionString = await CreateDatabaseAsync();
        // The plan creates both contexts' tables from their create scripts, as after a move off EnsureCreated; the
        // ledger's is a PascalCase table in a PascalCase schema, with an array column.
        var scripts = Directory.CreateDirectory(Path.Combine(ContentRoot, "Scripts")).FullName;
        var shopScript = Path.Combine(scripts, "V1__shop.sql");
        var ledgerScript = Path.Combine(scripts, "V2__ledger.sql");
        await using (var shop = new ShopDbContext(new DbContextOptionsBuilder<ShopDbContext>().UseNpgsql(connectionString).Options))
            await File.WriteAllTextAsync(shopScript, shop.Database.GenerateCreateScript(), TestToken);
        await using (var ledger = new LedgerDbContext(new DbContextOptionsBuilder<LedgerDbContext>().UseNpgsql(connectionString).Options))
            await File.WriteAllTextAsync(ledgerScript, ledger.Database.GenerateCreateScript(), TestToken);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(connectionString);
        services.AddElarionDbContext<ShopDbContext>((options, connection) => options.UseNpgsql(connection));
        services.AddElarionDbContext<LedgerDbContext>((options, connection) => options.UseNpgsql(connection));
        services.AddEntityFrameworkCreateScripts();
        services.AddElarionMigrations(o => {
            o.ApplyOnStartup = false;
            o.AddStepSource(new ScriptFile(shopScript)).AddStepSource(new ScriptFile(ledgerScript));
        });

        // The models agree with the catalog's own description of the schema their scripts made.
        var written = await RunAsync(services, "db", "snapshot");
        written.ExitCode.Should().Be(0, written.Output);
        written.Output.Should().NotContain("model ").And.NotContain("note ");
        (await RunAsync(services, "db", "migrate")).ExitCode.Should().Be(0);
        var agreeing = await RunAsync(services, "db", "status");
        agreeing.ExitCode.Should().Be(0, agreeing.Output);
        agreeing.Output.Should().NotContain("model ");
        // Each context that agrees says so, with the number of tables compared, in both commands.
        foreach (var output in new[] { written.Output, agreeing.Output })
            output.Should().Contain("LedgerDbContext matches the schema snapshot (1 table(s) compared).")
                .And.Contain("ShopDbContext matches the schema snapshot (2 table(s) compared).");

        // A baseline script from one context would stand for the whole stream, and the snapshot records the other's
        // table in it too: refused, naming the table, unless --partial.
        var partial = await RunAsync(services, "migration", "add", "baseline", "--from-dbcontext", nameof(ShopDbContext),
            "--kind", "B", "--output", Path.Combine(ContentRoot, "Baseline"));
        partial.ExitCode.Should().Be(2, partial.Output);
        partial.Output.Should().Contain("lacks 1 of the 3 table(s) and view(s)").And.Contain(": Billing.Invoices.");

        // A model that did not follow the scripts fails db status, line by line.
        services.AddElarionDbContext<DriftedShopDbContext>((options, connection) => options.UseNpgsql(connection));
        var drifted = await RunAsync(services, "db", "status");
        drifted.ExitCode.Should().Be(1, drifted.Output);
        drifted.Output.Split('\n').Where(l => l.StartsWith("model ", StringComparison.Ordinal))
            .Select(l => l["model     ".Length..].TrimEnd('\r'))
            .Should().BeEquivalentTo(
                "column public.shop_customers.Email is nullable in the snapshot, NOT NULL in DriftedShopDbContext.",
                "column public.shop_orders.\"Amount\" of DriftedShopDbContext is missing from the snapshot.",
                "column public.shop_orders.Total is in the snapshot but not in DriftedShopDbContext.",
                "column public.shop_orders.Status has the type varchar in the snapshot, int4 in DriftedShopDbContext.");
    }

    private static ServiceCollection ShopServices(string connectionString, string? script) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(connectionString);
        services.AddElarionDbContext<ShopDbContext>((options, connection) => options.UseNpgsql(connection));
        services.AddEntityFrameworkCreateScripts();
        services.AddElarionMigrations(o => {
            o.ApplyOnStartup = false;
            if (script is not null) o.AddStepSource(new ScriptFile(script));
        });
        return services;
    }

    private static async Task<SchemaSnapshot> DescribeAsync(string connectionString) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(connectionString);
        await using var provider = services.BuildServiceProvider();
        return await provider.GetRequiredService<IMigrationDatabaseTools>().DescribeAsync(
            new SchemaDescribeOptions {
                ExcludedHistories = [new MigrationHistoryLocation { TableName = "elarion_schema_history" }]
            },
            TestToken);
    }

    private static async Task<IReadOnlyList<string>> IndexesAsync(string connectionString) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestToken);
        await using var command = new NpgsqlCommand(
            "SELECT indexdef FROM pg_indexes WHERE schemaname = 'public' AND tablename LIKE 'shop\\_%' ORDER BY indexdef",
            connection);
        var indexes = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(TestToken);
        while (await reader.ReadAsync(TestToken)) indexes.Add(reader.GetString(0));
        return indexes;
    }

    /// <summary>
    /// A script the test wrote, as a step of the application's stream: an application embeds it, which a test cannot do
    /// after its assembly is built.
    /// </summary>
    private sealed class ScriptFile(string path) : IMigrationStepSource {
        public MigrationStepSet Discover(IServiceProvider services) {
            var name = Path.GetFileName(path);
            MigrationScriptDiscovery.TryParseScriptName(name, out var version, out var description, out var isBaseline,
                out var error).Should().BeTrue(error);
            var sql = MigrationChecksum.Normalize(File.ReadAllText(path));
            return new MigrationStepSet {
                Steps = [
                    new ScriptMigrationStep {
                        ResourceName = name, ScriptName = name, Sql = sql, ContentChecksum = MigrationChecksum.Compute(sql),
                        NoTransaction = false, ParsedVersion = version, ScriptDescription = description,
                        IsBaseline = isBaseline
                    }
                ],
                Errors = []
            };
        }
    }

    [Fact]
    public async Task Snapshot_DescribesAStatementOverAQuotedTable_AndTheGeneratorReadsItsSpelling() {
        // ADR-0185: a table as EF Core creates it on Npgsql. The scanner registers the statement with its quoted names,
        // db snapshot describes it, and the generator matches the snapshot's names by their real spelling.
        const string record =
            """"
            #nullable enable
            using System;
            using Elarion.Sql;

            namespace Sample.Workspaces;

            [SqlRecord("WorkspaceMembers", FromSchema = true)]
            public sealed partial record WorkspaceMember {
                public required string Role { get; init; }
            }

            [SqlRecord(FromStatement = nameof(Query))]
            public sealed partial record MemberUser {
                public static SqlStatement Query(Guid workspace) => new(
                    $"""SELECT m."UserId", m.joined_at FROM "WorkspaceMembers" m WHERE m."WorkspaceId" = {workspace}""");
            }
            """";
        var connectionString = await CreateDatabaseAsync();
        var registered = RowRecordGeneration.RegisteredStatements(record);
        registered.Should().Equal(
            """SELECT m."UserId", m.joined_at FROM "WorkspaceMembers" m WHERE m."WorkspaceId" = @p0""");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(connectionString);
        services.AddElarionMigrations(o => {
            o.ApplyOnStartup = false;
            o.AddCodeMigrations(new StreamSteps.Contacts.ContactsStep("1",
                """
                CREATE TABLE "WorkspaceMembers" (
                    "Id" uuid PRIMARY KEY, "WorkspaceId" uuid NOT NULL, "UserId" text NOT NULL, "Role" text NOT NULL,
                    joined_at timestamptz NULL)
                """));
        });
        services.Replace(ServiceDescriptor.Singleton<ISchemaStatementSource>(new Statements([.. registered])));

        var (exitCode, output) = await RunAsync(services, "db", "snapshot");

        exitCode.Should().Be(0, output);
        var text = await File.ReadAllTextAsync(Path.Combine(ContentRoot, SchemaSnapshot.FileName), TestToken);
        var snapshot = SchemaSnapshot.Parse(text);
        snapshot.FindTable("public.WorkspaceMembers")!.Columns.Select(c => c.Name).Should()
            .Equal("Id", "WorkspaceId", "UserId", "Role", "joined_at");
        snapshot.Statements.Should().ContainSingle().Which.Columns.Select(c => (c.Name, c.Nullable)).Should()
            .Equal(("UserId", false), ("joined_at", true));
        var (errors, generated) = RowRecordGeneration.Compile(record, text);
        errors.Should().BeEmpty();
        generated.Should().Contain("public required string UserId { get; init; }")
            .And.Contain("public global::System.DateTimeOffset? JoinedAt { get; init; }")
            .And.Contain("public required global::System.Guid WorkspaceId { get; init; }")
            .And.Contain("FROM \\\"WorkspaceMembers\\\"");
    }

    /// <summary>The statements a test has <c>db snapshot</c> describe, in place of the generated list.</summary>
    private sealed class Statements(params string[] texts) : ISchemaStatementSource {
        IReadOnlyCollection<string> ISchemaStatementSource.Statements => texts;
    }
}
