using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Tests.Migrations.StreamSteps.Billing;
using Elarion.Tests.Migrations.StreamSteps.Contacts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The application's composition changing between deployments, the same scenarios on every provider: a stream the
/// application no longer composes is reported orphaned and keeps its schema and data, <c>db drop-stream</c> drops it
/// deliberately, a stream composed again resumes from its recorded history, and a database migrated by a newer release
/// than the one deployed (a downgrade) is refused unless <see cref="MigrationOptions.AheadOfPlan"/> says otherwise. The
/// plan is the stream tests' <c>Ordered</c> scenario: Contacts, Billing depending on it, and the application's stream.
/// </summary>
public abstract class StreamCompositionScenarios : IDisposable {
    private const string ContactsSteps = "Elarion.Tests.Migrations.StreamSteps.Contacts";
    private const string BillingSteps = "Elarion.Tests.Migrations.StreamSteps.Billing";

    private readonly List<ServiceProvider> _providers = [];

    private readonly string _contentRoot =
        Path.Combine(Path.GetTempPath(), "elarion_composition_" + Guid.CreateVersion7().ToString("N"));

    protected static CancellationToken TestToken => TestContext.Current.CancellationToken;

    /// <summary>The resource name prefix of the provider's stream scripts, ending in a dot.</summary>
    protected abstract string ScriptPrefix { get; }

    /// <summary>Whether <c>db drop-stream</c> drops the stream's tables with its history: the provider has schemas.</summary>
    protected abstract bool DropsTheSchema { get; }

    /// <summary>A fresh, empty database; skips the test when the provider is unavailable.</summary>
    protected abstract Task<string> CreateDatabaseAsync();

    /// <summary>Registers the provider over <paramref name="connectionString"/>.</summary>
    protected abstract void AddProvider(IServiceCollection services, string connectionString);

    /// <summary>The number of tables named <paramref name="table"/> in the schema <paramref name="schema"/>.</summary>
    protected abstract Task<long> CountTablesAsync(string connectionString, string schema, string table);

    public void Dispose() {
        foreach (var provider in _providers) provider.Dispose();
        try {
            if (Directory.Exists(_contentRoot)) Directory.Delete(_contentRoot, true);
        }
        catch (IOException) {
            // Best-effort temp cleanup.
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task ADatabaseAheadOfThePlan_IsADowngrade_RefusedBeforeAnyStepRuns_UnlessIgnored() {
        var connectionString = await CreateDatabaseAsync();
        // The newer release: Contacts with its code step at version 3.
        (await MigrateAsync(connectionString, contactsStep: true, billing: false, app: false))
            .Select(a => a.Step.Version).Should().Equal("1", "2", "3");

        // The older release knows Contacts up to version 2; Billing and the application's stream would run after it.
        var older = Runner(Services(connectionString));
        var validation = await older.ValidateAsync(TestToken);
        var error = validation.Errors.Should().ContainSingle().Which;
        error.Stream.Should().Be("Contacts");
        error.StepName.Should().Be("ContactsStep");
        error.Message.Should().Contain("Stream 'Contacts' records version 3 ('ContactsStep')")
            .And.Contain("the newest version this release's plan knows is 2")
            .And.Contain("A downgrade is refused; deploy the release that wrote version 3 or a newer one");

        var act = () => older.MigrateAsync(TestToken);
        (await act.Should().ThrowAsync<MigrationException>()).Which.Message.Should().Contain("Downgrade refused");
        (await older.GetPendingAsync(TestToken)).Select(p => $"{p.Stream ?? "app"}:{p.Version}")
            .Should().Equal(["Billing:1", "app:1"], "the plan stops before any stream runs");

        var ignoring = Runner(Services(connectionString, options => options.AheadOfPlan = AheadOfPlanPolicy.Ignore));
        (await ignoring.ValidateAsync(TestToken)).IsValid.Should().BeTrue();
        (await ignoring.MigrateAsync(TestToken)).Select(a => $"{a.Step.Stream ?? "app"}:{a.Step.Version}")
            .Should().Equal("Billing:1", "app:1");
    }

    [Fact]
    public async Task AStreamNoLongerComposed_IsOrphaned_AndResumesFromItsHistoryWhenComposedAgain() {
        var connectionString = await CreateDatabaseAsync();
        await MigrateAsync(connectionString);

        // Billing leaves the application: its history, tables and data stay, reported and never a problem.
        var without = Runner(Services(connectionString, billing: false));
        var orphaned = await without.FindOrphanedStreamsAsync(TestToken);
        orphaned.Should().ContainSingle().Which.Should().Be(
            new MigrationHistoryLocation { Schema = "billing", TableName = "elarion_schema_history" });
        var validation = await without.ValidateAsync(TestToken);
        validation.IsValid.Should().BeTrue();
        validation.Pending.Should().BeEmpty();
        validation.Orphaned.Should().Equal(orphaned);
        (await without.MigrateAsync(TestToken)).Should().BeEmpty();

        // Billing comes back with a new step: only that step runs, on the tables it left.
        var back = await MigrateAsync(connectionString, billingStep: true);
        back.Select(a => $"{a.Step.Stream}:{a.Step.Name}").Should().Equal("Billing:BillingStep");
        (await Runner(Services(connectionString, billingStep: true)).FindOrphanedStreamsAsync(TestToken))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task StatusAndMigrate_ListAnOrphanedStream_WithoutFailing() {
        var connectionString = await CreateDatabaseAsync();
        (await RunAsync(Services(connectionString), "db", "migrate")).ExitCode.Should().Be(0);
        var without = Services(connectionString, billing: false);
        const string line =
            "orphaned  billing.elarion_schema_history: recorded by a stream the application no longer composes; its "
            + "schema and data are kept. Drop them with 'db drop-stream billing'.";

        var status = await RunAsync(without, "db", "status");
        status.ExitCode.Should().Be(0, status.Output);
        status.Output.Should().Contain("The database is up to date with the migration plan.").And.Contain(line);

        var migrate = await RunAsync(without, "db", "migrate");
        migrate.ExitCode.Should().Be(0, migrate.Output);
        migrate.Output.Should().Contain("nothing to apply").And.Contain(line);
    }

    [Fact]
    public async Task DropStream_RefusesAComposedStream_AndASchemaWithoutHistory() {
        var connectionString = await CreateDatabaseAsync();
        var services = Services(connectionString);
        (await RunAsync(services, "db", "migrate")).ExitCode.Should().Be(0);

        var composed = await RunAsync(services, "db", "drop-stream", "billing");
        composed.ExitCode.Should().Be(2, composed.Output);
        composed.Output.Should().Contain("stream 'Billing' keeps its history in schema 'billing'")
            .And.Contain("keeps its data even while it is switched off");
        (await CountTablesAsync(connectionString, "billing", "invoices")).Should().Be(1);

        var unknown = await RunAsync(Services(connectionString, billing: false), "db", "drop-stream", "shipping");
        unknown.ExitCode.Should().Be(1, unknown.Output);
        unknown.Output.Should().Contain("dropped nothing: no database records a migration history in schema 'shipping'");

        (await RunAsync(services, "db", "drop-stream")).ExitCode.Should().Be(2);
    }

    [Fact]
    public async Task DropStream_NeedsForceOutsideDevelopment_ThenDropsTheOrphanedStream() {
        var connectionString = await CreateDatabaseAsync();
        (await RunAsync(Services(connectionString), "db", "migrate")).ExitCode.Should().Be(0);
        var without = Services(connectionString, billing: false);

        var refused = await RunInAsync(Environments.Production, without, "db", "drop-stream", "billing");
        refused.ExitCode.Should().Be(1, refused.Output);
        refused.Output.Should().Contain("Development environment only").And.Contain("--force");
        (await CountTablesAsync(connectionString, "billing", "elarion_schema_history")).Should().Be(1);

        var (exitCode, output) = await RunInAsync(Environments.Production, without, "db", "drop-stream", "billing", "--force");

        exitCode.Should().Be(0, output);
        (await CountTablesAsync(connectionString, "billing", "elarion_schema_history")).Should().Be(0);
        if (DropsTheSchema) {
            output.Should().Contain("Dropped schema 'billing' with its tables, data and migration history.");
            (await CountTablesAsync(connectionString, "billing", "invoices")).Should().Be(0);
        }
        else {
            output.Should().Contain("This database has no schemas, so the stream's tables stay");
            (await CountTablesAsync(connectionString, "billing", "invoices")).Should().Be(1);
        }

        var status = await RunAsync(without, "db", "status");
        status.ExitCode.Should().Be(0, status.Output);
        status.Output.Should().NotContain("orphaned");
    }

    /// <summary>
    /// The services of the <c>Ordered</c> plan: Contacts with its scripts (and its code step at version 3 when
    /// <paramref name="contactsStep"/>), Billing with its script (and its code step at version 2 when
    /// <paramref name="billingStep"/>) unless left out, and the application's script unless left out.
    /// </summary>
    protected ServiceCollection Services(string connectionString, Action<MigrationOptions>? configure = null,
        bool contactsStep = false, bool billing = true, bool billingStep = false, bool app = true) {
        var assembly = typeof(StreamCompositionScenarios).Assembly;
        var services = new ServiceCollection();
        services.AddLogging();
        AddProvider(services, connectionString);
        services.AddElarionMigrations(options => {
            options.ApplyOnStartup = false;
            if (app) options.AddScripts(assembly, ScriptPrefix + "Ordered.App.");
            options.AddStream(new MigrationStream {
                Name = "Contacts", Schema = "contacts",
                Scopes = [
                    new MigrationStreamScope(assembly, ScriptPrefix + "Ordered.Contacts"),
                    new MigrationStreamScope(assembly, ContactsSteps)
                ]
            });
            if (contactsStep) options.AddCodeMigrations(new ContactsStep("3"));
            if (billing)
                options.AddStream(new MigrationStream {
                    Name = "Billing", Schema = "billing", DependsOn = ["Contacts"],
                    Scopes = [
                        new MigrationStreamScope(assembly, ScriptPrefix + "Ordered.Billing"),
                        new MigrationStreamScope(assembly, BillingSteps)
                    ]
                });
            if (billingStep) options.AddCodeMigrations(new BillingStep("2"));
            configure?.Invoke(options);
        });
        return services;
    }

    /// <summary>Migrates the database with the plan <see cref="Services"/> describes.</summary>
    private async Task<IReadOnlyList<MigrationStepResult>> MigrateAsync(string connectionString, bool contactsStep = false,
        bool billing = true, bool billingStep = false, bool app = true) {
        var services = Services(connectionString, null, contactsStep, billing, billingStep, app);
        return await Runner(services).MigrateAsync(TestToken);
    }

    private IMigrationRunner Runner(ServiceCollection services) {
        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        return provider.GetRequiredService<IMigrationRunner>();
    }

    protected Task<(int ExitCode, string Output)> RunAsync(IServiceCollection services, params string[] args) {
        return RunInAsync(Environments.Development, services, args);
    }

    protected async Task<(int ExitCode, string Output)> RunInAsync(string environment, IServiceCollection services,
        params string[] args) {
        Directory.CreateDirectory(_contentRoot);
        var output = new StringWriter();
        var host = new CommandEnvironment { EnvironmentName = environment, ContentRootPath = _contentRoot };
        var exitCode = await ElarionCommands.RunAsync(services, host, args, output, TestToken);
        return (exitCode ?? -1, output.ToString());
    }

    private sealed class CommandEnvironment : IHostEnvironment {
        public string EnvironmentName { get; set; } = Environments.Development;

        public string ApplicationName { get; set; } = "Elarion.Tests";

        public string ContentRootPath { get; set; } = "";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
