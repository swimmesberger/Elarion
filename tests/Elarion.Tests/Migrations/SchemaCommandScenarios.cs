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
            if (await session.ExecuteScalarAsync<long>($"SELECT count(*) FROM mig_settings WHERE key = 'demo'", cancellationToken) == 0)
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
