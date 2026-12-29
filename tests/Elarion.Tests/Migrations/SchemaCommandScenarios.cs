using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Tests.Migrations.StreamSteps.Contacts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The database commands (ADR-0150) against a real database, the same scenarios on every provider: <c>db snapshot</c>
/// migrates a throwaway database and records which stream created each table, <c>db status</c> exits non-zero when a
/// step is pending, the snapshot is stale or the database drifted, <c>db dump</c> writes one stream's baseline script,
/// and <c>db reset</c> rebuilds a development database. The plan is the stream tests' <c>Ordered</c> scenario: the
/// Contacts and Billing streams, a code step of Contacts, and the application's stream.
/// </summary>
public abstract class SchemaCommandScenarios : IDisposable {
    private const string StepsNamespace = "Elarion.Tests.Migrations.StreamSteps.Contacts";

    private readonly string _contentRoot = Path.Combine(Path.GetTempPath(), "elarion_commands_" + Guid.CreateVersion7().ToString("N"));

    protected SchemaCommandScenarios() {
        Directory.CreateDirectory(_contentRoot);
    }

    protected static CancellationToken TestToken => TestContext.Current.CancellationToken;

    protected string ContentRoot => _contentRoot;

    /// <summary>The resource name prefix of the provider's stream scripts, ending in a dot.</summary>
    protected abstract string ScriptPrefix { get; }

    /// <summary>A fresh, empty database; skips the test when the provider is unavailable.</summary>
    protected abstract Task<string> CreateDatabaseAsync();

    /// <summary>Registers the provider over <paramref name="connectionString"/>.</summary>
    protected abstract void AddProvider(IServiceCollection services, string connectionString);

    protected abstract Task ExecuteAsync(string connectionString, string sql);

    protected abstract Task<long> CountAsync(string connectionString, string sql);

    /// <summary>SQL counting the tables of the database, history tables included.</summary>
    protected abstract string CountTablesSql { get; }

    /// <summary>The name of a table of a stream's schema in SQL, as the provider's scripts create it.</summary>
    protected abstract string Table(string schema, string table);

    /// <summary>The <c>--tool</c> argument of <c>db dump</c>, when the provider's dump tool needs one.</summary>
    protected virtual string? DumpTool => null;

    /// <summary>
    /// The first step of an application that is older than the streams of the framework's stores: it creates tables that a
    /// stream of <see cref="AddAdoptingStores"/> creates today, with a column of its own on each, and tables and a view of
    /// its own that use them.
    /// </summary>
    protected abstract string AdoptedTablesStep { get; }

    /// <summary>Registers the stores whose streams take the tables of <see cref="AdoptedTablesStep"/> over.</summary>
    protected abstract void AddAdoptingStores(IServiceCollection services);

    /// <summary>The columns of the application's own on tables of a stream, as the command names them.</summary>
    protected abstract IReadOnlyList<string> AdoptedColumns { get; }

    /// <summary>
    /// A step of an application that has one of everything the database keeps in a schema: its own objects have to stay in
    /// its baseline script.
    /// </summary>
    protected abstract string OwnObjectsStep { get; }

    /// <summary>
    /// A step of an application beside a stream that has <see cref="OwnObjectsStep"/>: objects of its own, on the tables of
    /// that stream too, each with a name that starts with <c>app_</c>.
    /// </summary>
    protected abstract string BesideObjectsStep { get; }

    /// <summary>
    /// A step of an application that gives the tables of other streams what it needs on them: the messages of the queue
    /// and <c>people</c> of a stream with a schema of its own.
    /// </summary>
    protected abstract string OnOtherTablesStep { get; }

    /// <summary>Registers the stores of the framework whose streams create more than tables.</summary>
    protected abstract void AddStoresWithObjects(IServiceCollection services);

    /// <summary>Every object of the database with its definition, a line each, sorted.</summary>
    protected abstract Task<IReadOnlyList<string>> ObjectsAsync(string connectionString);

    /// <summary>The number of throwaway databases a command left behind; <paramref name="output"/> names the one it made.</summary>
    protected abstract Task<long> CountScratchDatabasesAsync(string connectionString, string output);

    public void Dispose() {
        try {
            Directory.Delete(_contentRoot, true);
        }
        catch (IOException) {
            // Best-effort temp cleanup.
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task Snapshot_MigratesAThrowawayDatabase_AndRecordsWhichStreamCreatedEachTable() {
        var connectionString = await CreateDatabaseAsync();
        var services = Services(connectionString);

        var (exitCode, output) = await RunAsync(services, "db", "snapshot");

        exitCode.Should().Be(0, output);
        var snapshot = await SchemaSnapshot.ReadFileAsync(Path.Combine(ContentRoot, SchemaSnapshot.FileName), TestToken);
        snapshot.Streams.Select(s => s.Name ?? "app").Should().Equal("Contacts", "Billing", "app");
        snapshot.Streams[0].Steps.Select(s => $"{s.Kind}:{s.Name}").Should().Equal(
            "sql:V1__create_people.sql", "sql:V2__add_email.sql", "code:ContactsStep");
        snapshot.Streams[0].Steps[0].Checksum.Should().MatchRegex("^[0-9a-f]{64}$");

        snapshot.Tables.Should().HaveCount(3, "history tables are left out");
        snapshot.FindTable(Table("contacts", "people"))!.Stream.Should().Be("Contacts");
        snapshot.FindTable(Table("billing", "invoices"))!.Stream.Should().Be("Billing");
        snapshot.FindTable("mig_settings")!.Stream.Should().BeNull();

        var people = snapshot.FindTable(Table("contacts", "people"))!;
        people.Columns.Select(c => c.Name).Should().Equal("id", "name", "email");
        people.PrimaryKey.Should().Equal("id");
        people.FindColumn("name")!.Nullable.Should().BeFalse();
        people.FindColumn("email")!.Nullable.Should().BeTrue();

        // The configured database is untouched, and the throwaway database is gone.
        (await CountAsync(connectionString, CountTablesSql)).Should().Be(0);
        (await CountScratchDatabasesAsync(connectionString, output)).Should().Be(0);
        output.Should().Contain("Wrote").And.Contain("3 table(s)");
    }

    [Fact]
    public async Task Status_ExitsNonZero_WhilePending_AndWhenTheDatabaseDrifted() {
        var connectionString = await CreateDatabaseAsync();
        var services = Services(connectionString);
        (await RunAsync(services, "db", "snapshot")).ExitCode.Should().Be(0);

        var pending = await RunAsync(services, "db", "status");
        pending.ExitCode.Should().Be(1, pending.Output);
        pending.Output.Should().Contain("pending   [Contacts] V1__create_people.sql");

        (await RunAsync(services, "db", "migrate")).ExitCode.Should().Be(0);
        var clean = await RunAsync(services, "db", "status");
        clean.ExitCode.Should().Be(0, clean.Output);
        clean.Output.Should().Contain("The database matches the schema snapshot");

        await ExecuteAsync(connectionString, $"ALTER TABLE {Table("contacts", "people")} ADD COLUMN phone TEXT");
        var drifted = await RunAsync(services, "db", "status");
        drifted.ExitCode.Should().Be(1, drifted.Output);
        drifted.Output.Should().Contain("drift").And.Contain("phone is in the database but not in the snapshot");
    }

    [Fact]
    public async Task Status_ExitsNonZero_WhenTheSnapshotIsOlderThanThePlan() {
        var connectionString = await CreateDatabaseAsync();
        (await RunAsync(Services(connectionString, withoutBilling: true), "db", "snapshot")).ExitCode.Should().Be(0);
        var services = Services(connectionString);
        (await RunAsync(services, "db", "migrate")).ExitCode.Should().Be(0);

        var (exitCode, output) = await RunAsync(services, "db", "status");

        exitCode.Should().Be(1, output);
        output.Should().Contain("stale     [Billing] V1__create_invoices.sql is not in the schema snapshot.")
            .And.Contain("write it again with 'db snapshot'");
    }

    [Fact]
    public async Task Dump_WritesTheBaselineScriptOfOneStream() {
        var connectionString = await CreateDatabaseAsync();
        var arguments = new List<string> { "db", "dump", "--stream", "Contacts" };
        if (DumpTool is { } tool) arguments.AddRange(["--tool", tool]);

        var (exitCode, output) = await RunAsync(Services(connectionString), [.. arguments]);

        exitCode.Should().Be(0, output);
        var script = await File.ReadAllTextAsync(Path.Combine(ContentRoot, "Migrations", "B3__baseline.sql"), TestToken);
        script.Should().Contain("people").And.Contain("email");
        script.Should().NotContain("invoices").And.NotContain("mig_settings").And.NotContain("elarion_schema_history");
        (await CountScratchDatabasesAsync(connectionString, output)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0152_FR023_DumpAdopted_LeavesOutTheTablesAStreamCreates_AndANewDatabaseHasTheDeployedSchema() {
        // A deployed database: the application's step ran before the stores had a stream, then their streams took over.
        var deployed = await CreateDatabaseAsync();
        (string, string)[] old = [("V1__first.sql", AdoptedTablesStep)];
        (await RunAsync(ApplicationServices(deployed, stores: false, old), "db", "migrate")).ExitCode.Should().Be(0);
        var takeover = await RunAsync(ApplicationServices(deployed, stores: true, old), "db", "migrate");
        takeover.ExitCode.Should().Be(0, takeover.Output);

        // A new one runs the streams first, so the application's step finds the table there.
        var broken = await RunAsync(ApplicationServices(await CreateDatabaseAsync(), stores: true, old), "db", "migrate");
        broken.ExitCode.Should().Be(1, broken.Output);
        broken.Output.Should().Contain("already exists");

        var dump = await RunAsync(ApplicationServices(deployed, stores: true, old), DumpArguments("--adopted"));

        dump.ExitCode.Should().Be(0, dump.Output);
        dump.Output.Should().Contain("elarion_settings").And.Contain("add them by hand");
        foreach (var column in AdoptedColumns) dump.Output.Should().Contain(column);
        (await CountScratchDatabasesAsync(deployed, dump.Output)).Should().Be(0);
        var file = Path.Combine(ContentRoot, "Migrations", "B1__baseline.sql");
        var script = await File.ReadAllTextAsync(file, TestToken);
        script.Should().NotContain("CREATE TABLE elarion_settings").And.NotContain("CREATE TABLE public.elarion_settings");

        (string, string)[] now = [.. old, (Path.GetFileName(file), script)];
        var created = await CreateDatabaseAsync();
        var first = await RunAsync(ApplicationServices(created, stores: true, now), "db", "migrate");
        first.ExitCode.Should().Be(0, first.Output);
        first.Output.Should().Contain("baseline  B1__baseline.sql").And.NotContain("V1__first.sql");

        // The command is given the deployed database's plan, the script changes nothing there, and both have one schema.
        (await RunAsync(ApplicationServices(created, stores: true, now), "db", "snapshot")).ExitCode.Should().Be(0);
        foreach (var database in new[] { created, deployed }) {
            var services = ApplicationServices(database, stores: true, now);
            (await RunAsync(services, "db", "migrate")).Output.Should().Contain("nothing to apply");
            var status = await RunAsync(services, "db", "status");
            status.ExitCode.Should().Be(0, status.Output);
        }

        (await ColumnsAsync(created)).Should().Equal(await ColumnsAsync(deployed));
    }

    [Fact]
    public async Task Spec0152_FR023_DumpAdopted_RefusesWhatItCannotDo() {
        var connectionString = await CreateDatabaseAsync();
        (string, string)[] old = [("V1__first.sql", AdoptedTablesStep)];

        var given = await RunAsync(ApplicationServices(connectionString, stores: true, old),
            "db", "dump", "--adopted", "--database", connectionString);
        given.ExitCode.Should().Be(2);
        given.Output.Should().Contain("does not take --database");
        var stream = await RunAsync(ApplicationServices(connectionString, stores: true, old),
            "db", "dump", "--adopted", "--stream", "Elarion.Settings");
        stream.ExitCode.Should().Be(2);
        stream.Output.Should().Contain("does not take --stream");

        var none = await RunAsync(Services(connectionString), "db", "dump", "--adopted");
        none.ExitCode.Should().Be(2);
        none.Output.Should().Contain("nothing to leave out");

        // A step that uses a table only the stream creates does not run without the stream.
        var needing = await RunAsync(ApplicationServices(connectionString, stores: true,
                ("V1__first.sql", "ALTER TABLE elarion_settings ADD COLUMN note TEXT")),
            "db", "dump", "--adopted");
        needing.ExitCode.Should().Be(1);
        needing.Output.Should().Contain("V1__first.sql").And.Contain("write the baseline script by hand");
    }

    [Theory]
    [InlineData("dump")]
    [InlineData("snapshot")]
    public async Task Spec0152_FR023_ADatabaseWithAHistory_IsRefused(string verb) {
        var migrated = await CreateDatabaseAsync();
        var services = Services(migrated);
        (await RunAsync(services, "db", "migrate")).ExitCode.Should().Be(0);

        var refused = await RunAsync(services, "db", verb, "--database", migrated);

        refused.ExitCode.Should().Be(1, refused.Output);
        refused.Output.Should().Contain("has a migration history").And.Contain("empty database");
        Directory.EnumerateFiles(ContentRoot, "*", SearchOption.AllDirectories).Should().BeEmpty();
        (await RunAsync(services, "db", "snapshot", "--database", await CreateDatabaseAsync())).ExitCode.Should().Be(0);
    }

    [Fact]
    public async Task Reset_RebuildsTheDatabaseInDevelopment_AndRefusesElsewhere() {
        var connectionString = await CreateDatabaseAsync();
        var services = Services(connectionString);
        (await RunAsync(services, "db", "migrate")).ExitCode.Should().Be(0);
        await ExecuteAsync(connectionString, "INSERT INTO mig_settings (key) VALUES ('kept')");

        var refused = await RunInAsync(Environments.Production, services, "db", "reset");
        refused.ExitCode.Should().Be(1);
        refused.Output.Should().Contain("Development environment only");
        (await CountAsync(connectionString, "SELECT count(*) FROM mig_settings")).Should().Be(1);

        var (exitCode, output) = await RunInAsync(Environments.Development, services, "db", "reset");

        exitCode.Should().Be(0, output);
        (await CountAsync(connectionString, "SELECT count(*) FROM mig_settings")).Should().Be(0);
        (await CountAsync(connectionString, $"SELECT count(*) FROM {Table("contacts", "people")}")).Should().Be(1, "the code step ran again");
    }

    [Fact]
    public async Task Seed_LoadsTheSeedData_OnAMigratedDevelopmentDatabase() {
        var connectionString = await CreateDatabaseAsync();
        var services = Services(connectionString);
        services.AddSeedData<DemoSetting>();

        var pending = await RunAsync(services, "db", "seed");
        pending.ExitCode.Should().Be(1);
        pending.Output.Should().Contain("run 'db migrate' before 'db seed'");

        (await RunAsync(services, "db", "migrate")).ExitCode.Should().Be(0);
        var refused = await RunInAsync(Environments.Production, services, "db", "seed");
        refused.ExitCode.Should().Be(1);
        refused.Output.Should().Contain("Development environment only");
        (await CountAsync(connectionString, "SELECT count(*) FROM mig_settings")).Should().Be(0);

        var (exitCode, output) = await RunAsync(services, "db", "seed");

        exitCode.Should().Be(0, output);
        output.Should().Contain("seeded    a demo setting").And.Contain("Ran 1 seed(s).");
        (await CountAsync(connectionString, "SELECT count(*) FROM mig_settings WHERE key = 'demo'")).Should().Be(1);
        (await RunInAsync(Environments.Staging, services, "db", "seed", "--force")).ExitCode.Should().Be(0,
            "--force runs it outside Development, and the seed is safe to run again");
    }

    [Fact]
    public async Task ResetWithSeed_RebuildsTheDatabase_AndLoadsTheSeedData() {
        var connectionString = await CreateDatabaseAsync();
        var services = Services(connectionString);
        (await RunAsync(services, "db", "migrate")).ExitCode.Should().Be(0);
        (await RunAsync(services, "db", "seed")).Output.Should().Contain("No seed data is registered");
        services.AddSeedData<DemoSetting>();
        await ExecuteAsync(connectionString, "INSERT INTO mig_settings (key) VALUES ('dropped')");

        var (exitCode, output) = await RunAsync(services, "db", "reset", "--seed");

        exitCode.Should().Be(0, output);
        output.Should().Contain("seeded    a demo setting");
        (await CountAsync(connectionString, "SELECT count(*) FROM mig_settings")).Should().Be(1);
        (await CountAsync(connectionString, "SELECT count(*) FROM mig_settings WHERE key = 'demo'")).Should().Be(1);
    }

    [Fact]
    public async Task UnknownCommand_ExitsWithTheUsageCode_AndOtherArgumentsAreNotCommands() {
        var services = new ServiceCollection();

        (await RunAsync(services, "db", "frobnicate")).ExitCode.Should().Be(2);
        (await RunAsync(services, "db", "migrate", "--nope")).ExitCode.Should().Be(2);
        (await ElarionCommands.RunAsync(services, Environment(Environments.Development), ["--urls", "http://*:5000"],
            TextWriter.Null, TestToken)).Should().BeNull();
    }

    [Fact]
    public async Task MigrationAdd_WritesAnEmptyVersionedScript() {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 9, 30, 15, TimeSpan.Zero));
        var output = new StringWriter();

        var exitCode = await ElarionCommands.RunAsync(new ServiceCollection(), Environment(Environments.Development),
            ["migration", "add", "AddStatusToOrders"], output, TestToken, time);

        exitCode.Should().Be(0, output.ToString());
        var path = Path.Combine(ContentRoot, "Migrations", "V20261207093015__add_status_to_orders.sql");
        (await File.ReadAllTextAsync(path, TestToken)).Should().Be("-- AddStatusToOrders\n");
    }

    [Fact]
    public async Task Dump_LeavesOutWhatTheStoresStreamsCreate_AndANewDatabaseStartsFromIt() {
        var replayed = await CreateDatabaseAsync();
        (string, string)[] steps = [("V1__first.sql", OwnObjectsStep)];
        var replay = await RunAsync(StoreServices(replayed, steps), "db", "migrate");
        replay.ExitCode.Should().Be(0, replay.Output);

        var dump = await RunAsync(StoreServices(replayed, steps), DumpArguments());

        dump.ExitCode.Should().Be(0, dump.Output);
        const string file = "B1__baseline.sql";
        var script = await File.ReadAllTextAsync(Path.Combine(ContentRoot, "Migrations", file), TestToken);

        // A new database runs the streams of the stores first, then the baseline script in place of the application's step.
        var created = await CreateDatabaseAsync();
        var migrate = await RunAsync(StoreServices(created, [.. steps, (file, script)]), "db", "migrate");
        migrate.ExitCode.Should().Be(0, migrate.Output);
        migrate.Output.Should().Contain(file).And.NotContain("V1__first.sql");
        (await ObjectsAsync(created)).Should().Equal(await ObjectsAsync(replayed));
        script.Should().NotContain("elarion_");
    }

    [Fact]
    public async Task Dump_HasWhatTheApplicationPutOnTheTablesOfOtherStreams_AndANewDatabaseStartsFromIt() {
        var replayed = await CreateDatabaseAsync();
        (string, string)[] steps = [("V1__first.sql", OnOtherTablesStep)];
        var replay = await RunAsync(WithContacts(StoreServices(replayed, steps)), "db", "migrate");
        replay.ExitCode.Should().Be(0, replay.Output);

        var dump = await RunAsync(WithContacts(StoreServices(replayed, steps)), DumpArguments());

        dump.ExitCode.Should().Be(0, dump.Output);
        const string file = "B1__baseline.sql";
        var script = await File.ReadAllTextAsync(Path.Combine(ContentRoot, "Migrations", file), TestToken);

        var created = await CreateDatabaseAsync();
        var migrate = await RunAsync(WithContacts(StoreServices(created, [.. steps, (file, script)])), "db", "migrate");
        migrate.ExitCode.Should().Be(0, migrate.Output);
        migrate.Output.Should().Contain(file).And.NotContain("V1__first.sql");
        (await ObjectsAsync(created)).Should().Equal(await ObjectsAsync(replayed));
    }

    [Fact]
    public async Task Dump_OfAGivenDatabase_LeavesOutWhatItHeldBefore() {
        var given = await CreateDatabaseAsync();
        await ExecuteAsync(given, "CREATE TABLE given_places (id INTEGER PRIMARY KEY, name TEXT);");
        await ExecuteAsync(given, "CREATE INDEX given_ix_places ON given_places (name);");
        const string step = """
            CREATE TABLE people (id INTEGER PRIMARY KEY);
            ALTER TABLE given_places ADD COLUMN "note" TEXT;
            CREATE INDEX ix_places_note ON given_places (note);
            """;

        var (exitCode, output) = await RunAsync(ApplicationServices(given, stores: false, ("V1__first.sql", step)),
            DumpArguments("--database", given));

        exitCode.Should().Be(0, output);
        var script = await File.ReadAllTextAsync(Path.Combine(ContentRoot, "Migrations", "B1__baseline.sql"), TestToken);
        script.Should().Contain("people").And.Contain("ix_places_note").And.Contain("ADD COLUMN");
        script.Should().NotContain("given_ix_places").And.NotMatchRegex("CREATE TABLE [^ ]*given_places");
    }

    [Fact]
    public async Task Dump_OfAStreamThatOnlyAddsAColumnToAnothersTable_AddsIt() {
        var replayed = await CreateDatabaseAsync();
        (string, string)[] steps = [("V1__first.sql", $"ALTER TABLE {Table("contacts", "people")} ADD COLUMN \"note\" TEXT;")];
        const string beside = "CREATE TABLE app_notes (id INTEGER);";
        var replay = await RunAsync(WithContacts(SharingServices(replayed, beside, steps)), "db", "migrate");
        replay.ExitCode.Should().Be(0, replay.Output);

        var dump = await RunAsync(WithContacts(SharingServices(replayed, beside, steps)), DumpArguments("--stream", "Sharing"));

        dump.ExitCode.Should().Be(0, dump.Output);
        const string file = "B1__baseline.sql";
        var script = await File.ReadAllTextAsync(Path.Combine(ContentRoot, "Migrations", file), TestToken);
        var created = await CreateDatabaseAsync();
        var migrate = await RunAsync(WithContacts(SharingServices(created, beside, [.. steps, (file, script)])), "db", "migrate");
        migrate.ExitCode.Should().Be(0, migrate.Output);
        (await ObjectsAsync(created)).Should().Equal(await ObjectsAsync(replayed));
        script.Should().NotContain("CREATE ");
    }

    [Fact]
    public async Task Dump_OfAStreamThatSharesTheApplicationsSchema_HoldsEverythingItCreates_AndNothingElse() {
        const string stream = "Elarion.Queues";
        var dump = await RunAsync(StoreServices(await CreateDatabaseAsync(), [("V1__first.sql", OwnObjectsStep)]),
            DumpArguments("--stream", stream));

        dump.ExitCode.Should().Be(0, dump.Output);
        var file = Directory.GetFiles(Path.Combine(ContentRoot, "Migrations"), "B*__baseline.sql").Should().ContainSingle().Which;
        var script = await File.ReadAllTextAsync(file, TestToken);

        // The script makes what the stream's own steps make: one database has the script alone, the other the stream alone.
        var fromScript = await CreateDatabaseAsync();
        var migrate = await RunAsync(ApplicationServices(fromScript, stores: false, (Path.GetFileName(file), script)), "db", "migrate");
        migrate.ExitCode.Should().Be(0, migrate.Output);
        var fromSteps = await CreateDatabaseAsync();
        var services = ApplicationServices(fromSteps, stores: false);
        services.AddElarionQueues(configure: static options => options.RunWorker = false);
        var steps = await RunAsync(services, "db", "migrate");
        steps.ExitCode.Should().Be(0, steps.Output);
        var expected = await ObjectsWithoutHistoriesAsync(fromSteps);
        expected.Should().NotBeEmpty();
        (await ObjectsWithoutHistoriesAsync(fromScript)).Should().Equal(expected);

        async Task<IReadOnlyList<string>> ObjectsWithoutHistoriesAsync(string connectionString) {
            return [.. (await ObjectsAsync(connectionString)).Where(line => !line.Contains("schema_history"))];
        }
    }

    [Fact]
    public async Task Dump_OfAStreamThatCreatedNothing_SaysSo() {
        var services = new ServiceCollection();
        services.AddLogging();
        AddProvider(services, await CreateDatabaseAsync());
        services.AddElarionMigrations(static options => options.AddCodeMigrations(new ContactsStep("1")).AddStream(new MigrationStream {
            Name = "Contacts",
            HistoryTableName = "contacts_schema_history",
            Scopes = [new MigrationStreamScope(typeof(ContactsStep).Assembly, typeof(ContactsStep).Namespace)]
        }));

        var (exitCode, output) = await RunAsync(services, DumpArguments("--stream", "Contacts"));

        exitCode.Should().Be(1, output);
        output.Should().Contain("created nothing; there is nothing to dump");
    }

    [Fact]
    public async Task Dump_OfAStream_HasNothingTheApplicationPutOnItsTables() {
        var replayed = await CreateDatabaseAsync();
        (string, string)[] steps = [("V1__first.sql", OwnObjectsStep)];
        var replay = await RunAsync(SharingServices(replayed, BesideObjectsStep, steps), "db", "migrate");
        replay.ExitCode.Should().Be(0, replay.Output);

        var dump = await RunAsync(SharingServices(replayed, BesideObjectsStep, steps), DumpArguments("--stream", "Sharing"));

        dump.ExitCode.Should().Be(0, dump.Output);
        const string file = "B1__baseline.sql";
        var script = await File.ReadAllTextAsync(Path.Combine(ContentRoot, "Migrations", file), TestToken);

        // A new database runs the stream's baseline script in place of its step, then the application's step.
        var created = await CreateDatabaseAsync();
        var migrate = await RunAsync(SharingServices(created, BesideObjectsStep, [.. steps, (file, script)]), "db", "migrate");
        migrate.ExitCode.Should().Be(0, migrate.Output);
        migrate.Output.Should().Contain(file).And.NotContain("[Sharing] V1__first.sql");
        (await ObjectsAsync(created)).Should().Equal(await ObjectsAsync(replayed));
        script.Should().NotContain("app_").And.NotContain("history");
    }

    /// <summary>
    /// An application with one step, <paramref name="beside"/>, beside a stream without a schema of its own that has
    /// <paramref name="scripts"/>.
    /// </summary>
    private ServiceCollection SharingServices(string connectionString, string beside,
        params (string FileName, string Text)[] scripts) {
        var scope = new MigrationStreamScope(typeof(SchemaCommandScenarios).Assembly, "Sharing.Migrations");
        var services = new ServiceCollection();
        services.AddLogging();
        AddProvider(services, connectionString);
        services.AddElarionMigrations(options => {
            options.ApplyOnStartup = false;
            options.AddStream(new MigrationStream { Name = "Sharing", HistoryTableName = "sharing_history", Scopes = [scope] });
            options.AddStepSource(new WrittenScripts(scripts) { Scope = scope });
            options.AddStepSource(new WrittenScripts(("V7__beside.sql", beside)));
        });
        return services;
    }

    /// <summary>Adds a stream with a schema of its own and the table <c>people</c>.</summary>
    private ServiceCollection WithContacts(ServiceCollection services) {
        var scope = new MigrationStreamScope(typeof(SchemaCommandScenarios).Assembly, "Contacts.Migrations");
        services.AddElarionMigrationStream(new MigrationStream { Name = "Contacts", Schema = "contacts", Scopes = [scope] });
        services.AddSingleton<IMigrationStepSource>(new WrittenScripts(("V1__people.sql",
            $"CREATE TABLE {Table("contacts", "people")} (id INTEGER PRIMARY KEY, name TEXT NOT NULL);")) { Scope = scope });
        return services;
    }

    private ServiceCollection StoreServices(string connectionString, (string FileName, string Text)[] scripts) {
        var services = new ServiceCollection();
        services.AddLogging();
        AddProvider(services, connectionString);
        AddStoresWithObjects(services);
        services.AddElarionMigrations(options => {
            options.ApplyOnStartup = false;
            options.AddStepSource(new WrittenScripts(scripts));
        });
        return services;
    }

    protected ServiceCollection Services(string connectionString, bool withoutBilling = false) {
        var services = new ServiceCollection();
        services.AddLogging();
        AddProvider(services, connectionString);
        services.AddElarionMigrations(options => {
            options.ApplyOnStartup = false;
            options.AddScripts(typeof(SchemaCommandScenarios).Assembly, ScriptPrefix + "Ordered.App.");
            if (!withoutBilling)
                options.AddStream(new MigrationStream {
                    Name = "Billing", Schema = "billing", DependsOn = ["Contacts"],
                    Scopes = [new MigrationStreamScope(typeof(SchemaCommandScenarios).Assembly, ScriptPrefix + "Ordered.Billing")]
                });
            options.AddStream(new MigrationStream {
                Name = "Contacts", Schema = "contacts",
                Scopes = [
                    new MigrationStreamScope(typeof(SchemaCommandScenarios).Assembly, ScriptPrefix + "Ordered.Contacts"),
                    new MigrationStreamScope(typeof(SchemaCommandScenarios).Assembly, StepsNamespace)
                ]
            });
            options.AddCodeMigrations(new ContactsStep(
                "3", $"INSERT INTO {Table("contacts", "people")} (id, name, email) VALUES (1, 'ada', 'ada@example.org')"));
        });
        return services;
    }

    /// <summary>An application whose own stream has <paramref name="scripts"/>, with the adopting stores or without.</summary>
    protected ServiceCollection ApplicationServices(string connectionString, bool stores, params (string FileName, string Text)[] scripts) {
        var services = new ServiceCollection();
        services.AddLogging();
        AddProvider(services, connectionString);
        services.AddElarionMigrations(options => {
            options.ApplyOnStartup = false;
            options.AddStepSource(new WrittenScripts(scripts));
        });
        if (stores) AddAdoptingStores(services);
        return services;
    }

    protected string[] DumpArguments(params string[] options) {
        return ["db", "dump", .. options, .. DumpTool is { } tool ? new[] { "--tool", tool } : []];
    }

    /// <summary>Every column of every table and view but the histories, a line each.</summary>
    protected virtual async Task<IReadOnlyList<string>> ColumnsAsync(string connectionString) {
        var services = ApplicationServices(connectionString, stores: true, ("V1__first.sql", AdoptedTablesStep));
        await using var provider = services.BuildServiceProvider();
        var plan = provider.GetRequiredService<IMigrationRunner>().DescribePlan();
        var schema = await provider.GetRequiredService<IMigrationDatabaseTools>().DescribeAsync(
            new SchemaDescribeOptions { ExcludedHistories = [.. plan.Select(s => s.History)] }, TestToken);
        return [
            .. schema.Tables
                .SelectMany(t => t.Columns.Select(c =>
                    $"{t.QualifiedName}.{c.Name} {c.Type} {(c.Nullable ? "null" : "not null")} {c.Default?.Trim('(', ')')} {c.Comment}"))
                .Order(StringComparer.Ordinal)
        ];
    }

    protected Task<(int ExitCode, string Output)> RunAsync(IServiceCollection services, params string[] args) {
        return RunInAsync(Environments.Development, services, args);
    }

    protected async Task<(int ExitCode, string Output)> RunInAsync(string environment, IServiceCollection services,
        params string[] args) {
        var output = new StringWriter();
        var exitCode = await ElarionCommands.RunAsync(services, Environment(environment), args, output, TestToken);
        return (exitCode ?? -1, output.ToString());
    }

    private TestHostEnvironment Environment(string name) {
        return new TestHostEnvironment { EnvironmentName = name, ContentRootPath = ContentRoot };
    }

    private sealed class DemoSetting : ISeedData {
        public string Description => "a demo setting";

        public async Task SeedAsync(IServiceProvider services, CancellationToken cancellationToken) {
            var session = services.GetRequiredService<ISqlSession>();
            if (await session.QueryValueAsync<long>($"SELECT count(*) FROM mig_settings WHERE key = 'demo'", cancellationToken) == 0)
                await session.ExecuteAsync($"INSERT INTO mig_settings (key) VALUES ('demo')", cancellationToken);
        }
    }

    private sealed class TestHostEnvironment : IHostEnvironment {
        public string EnvironmentName { get; set; } = Environments.Development;

        public string ApplicationName { get; set; } = "Elarion.Tests";

        public string ContentRootPath { get; set; } = "";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
