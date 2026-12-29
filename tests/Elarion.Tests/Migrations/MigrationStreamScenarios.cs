using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Tests.Migrations.StreamSteps.Contacts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// Migration streams (ADR-0143) against a real database, the same scenarios on every provider: streams run in
/// dependency order with histories of their own, a failing stream leaves the streams before it complete, and a
/// baseline script, validation, <see cref="IMigrationRunner.BaselineAsync"/> and
/// <see cref="IMigrationRunner.ResolveFailedAsync"/> each work per stream. Contacts and Billing stand for two modules,
/// Billing depending on Contacts; the scripts of a scenario sit in <c>Streams/{Scenario}/{Stream}</c>.
/// </summary>
public abstract class MigrationStreamScenarios {
    private const string StepsNamespace = "Elarion.Tests.Migrations.StreamSteps.Contacts";

    protected static CancellationToken TestToken => TestContext.Current.CancellationToken;

    /// <summary>The resource name prefix of the provider's scripts, ending in a dot.</summary>
    protected abstract string ScriptPrefix { get; }

    /// <summary>A fresh, empty database; skips the test when the provider is unavailable.</summary>
    protected abstract Task<string> CreateDatabaseAsync();

    protected abstract IMigrationRunner CreateRunner(string connectionString, MigrationOptions options);

    /// <summary>Registers the provider's connection, for the container-registered stream.</summary>
    protected abstract void AddProvider(IServiceCollection services, string connectionString);

    protected abstract Task<object?> ScalarAsync(string connectionString, string sql);

    /// <summary>The name of a table of a stream's schema in SQL, as the provider's scripts create it.</summary>
    protected abstract string Table(string schema, string table);

    /// <summary>SQL counting the columns named <paramref name="column"/> of a stream's table.</summary>
    protected abstract string CountColumn(string schema, string table, string column);

    private string History(string? schema) => schema is null ? "elarion_schema_history" : Table(schema, "elarion_schema_history");

    [Fact]
    public async Task Streams_RunInDependencyOrder_EachWithAHistoryOfItsOwn() {
        var connectionString = await CreateDatabaseAsync();
        var runner = CreateRunner(connectionString, Ordered());

        var pending = await runner.GetPendingAsync(TestToken);
        pending.Select(p => $"{p.Stream ?? "app"}:{p.Version}").Should().Equal(
            "Contacts:1", "Contacts:2", "Contacts:3", "Billing:1", "app:1");

        // Billing was added first, yet runs after Contacts: its invoices reference Contacts' people.
        var applied = await runner.MigrateAsync(TestToken);
        applied.Select(a => $"{a.Step.Stream ?? "app"}:{a.Step.Name}").Should().Equal(
            "Contacts:V1__create_people.sql", "Contacts:V2__add_email.sql", "Contacts:ContactsStep",
            "Billing:V1__create_invoices.sql", "app:V1__create_settings.sql");

        (await ScalarAsync(connectionString, $"SELECT count(*) FROM {History("contacts")}")).Should().Be(3L);
        (await ScalarAsync(connectionString, $"SELECT count(*) FROM {History("billing")}")).Should().Be(1L);
        (await ScalarAsync(connectionString, $"SELECT count(*) FROM {History(null)}")).Should().Be(1L);
        (await ScalarAsync(connectionString, $"SELECT count(email) FROM {Table("contacts", "people")}")).Should().Be(1L);

        (await runner.MigrateAsync(TestToken)).Should().BeEmpty();
        var validation = await runner.ValidateAsync(TestToken);
        validation.IsValid.Should().BeTrue();
        validation.Pending.Should().BeEmpty();
    }

    // As after the outbox and the actor snapshots: the package is gone, its tables and its history are still there.
    [Fact]
    public async Task AStreamNobodyRegistersAnyMore_DisturbsNoRun_AndKeepsItsTables() {
        var connectionString = await CreateDatabaseAsync();
        await CreateRunner(connectionString, Ordered()).MigrateAsync(TestToken);

        var options = new MigrationOptions();
        options.AddScripts(typeof(MigrationStreamScenarios).Assembly, ScriptPrefix + "Ordered.App.");
        var runner = CreateRunner(connectionString, options);

        (await runner.MigrateAsync(TestToken)).Should().BeEmpty();
        (await runner.ValidateAsync(TestToken)).IsValid.Should().BeTrue();
        (await ScalarAsync(connectionString, $"SELECT count(*) FROM {Table("contacts", "people")}")).Should().Be(1L);
        (await ScalarAsync(connectionString, $"SELECT count(*) FROM {History("contacts")}")).Should().Be(3L);
    }

    [Fact]
    public async Task AStreamThatFails_LeavesTheStreamsBeforeItComplete_AndTheRestUntouched() {
        var connectionString = await CreateDatabaseAsync();
        var options = new MigrationOptions();
        options.AddScripts(typeof(MigrationStreamScenarios).Assembly, ScriptPrefix + "Ordered.App.");
        options.AddStream(Stream("Billing", "billing", "Failing", dependsOn: "Contacts"));
        options.AddStream(Stream("Contacts", "contacts", "Failing"));
        var runner = CreateRunner(connectionString, options);

        var act = () => runner.MigrateAsync(TestToken);
        var failure = (await act.Should().ThrowAsync<MigrationExecutionException>()).Which;
        failure.StepName.Should().Be("V2__extend_invoices.sql");
        failure.Message.Should().Contain("migration stream 'Billing'");

        // Contacts is complete, Billing stopped before its failed step, and the application's stream did not run.
        (await ScalarAsync(connectionString, $"SELECT count(*) FROM {History("contacts")}")).Should().Be(1L);
        (await ScalarAsync(connectionString, $"SELECT count(*) FROM {History("billing")}")).Should().Be(1L);
        (await ScalarAsync(connectionString, $"SELECT count(*) FROM {Table("billing", "invoices")}")).Should().Be(0L);
        (await ScalarAsync(connectionString, $"SELECT count(*) FROM {History(null)}")).Should().Be(0L);

        var pending = await runner.GetPendingAsync(TestToken);
        pending.Select(p => $"{p.Stream ?? "app"}:{p.Version}").Should().Equal("Billing:2", "app:1");
    }

    [Fact]
    public async Task ABaselineScript_BuildsAStreamOnANewDatabase_AndADeployedOneIgnoresIt() {
        var fresh = await CreateDatabaseAsync();
        var deployed = await CreateDatabaseAsync();
        await CreateRunner(deployed, Only(Stream("Contacts", "contacts", "Ordered"))).MigrateAsync(TestToken);

        var onFresh = await CreateRunner(fresh, Baselined()).MigrateAsync(TestToken);
        var onDeployed = await CreateRunner(deployed, Baselined()).MigrateAsync(TestToken);

        onFresh.Select(a => $"{a.Step.Stream ?? "app"}:{a.Step.Name}:{a.Outcome}").Should().Equal(
            "Contacts:B2__contacts.sql:Baseline", "Contacts:V3__add_phone.sql:Applied",
            "app:V1__create_settings.sql:Applied");
        onDeployed.Select(a => $"{a.Step.Stream ?? "app"}:{a.Step.Name}").Should().Equal(
            "Contacts:V3__add_phone.sql", "app:V1__create_settings.sql");
        foreach (var connectionString in new[] { fresh, deployed }) {
            (await ScalarAsync(connectionString, CountColumn("contacts", "people", "phone"))).Should().Be(1L);
            (await CreateRunner(connectionString, Baselined()).ValidateAsync(TestToken)).IsValid.Should().BeTrue();
        }

        MigrationOptions Baselined() {
            var options = Only(Stream("Contacts", "contacts", "Baseline"));
            options.AddScripts(typeof(MigrationStreamScenarios).Assembly, ScriptPrefix + "Ordered.App.");
            return options;
        }
    }

    [Fact]
    public async Task Validation_NamesTheStreamOfAnEditedStep_AndMigrateRefusesBeforeAnyStreamRuns() {
        var connectionString = await CreateDatabaseAsync();
        await CreateRunner(connectionString, Only(Stream("Contacts", "contacts", "Ordered"))).MigrateAsync(TestToken);

        // Billing is new and would run, but the edited Contacts script stops the plan before any stream runs.
        var edited = Only(Stream("Contacts", "contacts", "Edited"));
        edited.AddStream(Stream("Billing", "billing", "Ordered", dependsOn: "Contacts"));
        var runner = CreateRunner(connectionString, edited);

        var validation = await runner.ValidateAsync(TestToken);
        validation.IsValid.Should().BeFalse();
        var error = validation.Errors.Should().ContainSingle().Which;
        error.StepName.Should().Be("V1__create_people.sql");
        error.Stream.Should().Be("Contacts");
        error.Message.Should().StartWith("Migration stream 'Contacts': ");

        var act = () => runner.MigrateAsync(TestToken);
        (await act.Should().ThrowAsync<MigrationException>()).Which.Message.Should().Contain("Migration stream 'Contacts'");
        (await ScalarAsync(connectionString, $"SELECT count(*) FROM {History("billing")}")).Should().Be(0L);
    }

    [Fact]
    public async Task BaselineAsync_MarksOneStream_AndAnUnknownStreamIsRefused() {
        var connectionString = await CreateDatabaseAsync();
        var runner = CreateRunner(connectionString, Ordered());

        await runner.BaselineAsync("2", "adopt the contacts tables", stream: "Contacts", cancellationToken: TestToken);

        // Only Contacts' steps up to the baseline are skipped; the other streams are untouched.
        var pending = await runner.GetPendingAsync(TestToken);
        pending.Select(p => $"{p.Stream ?? "app"}:{p.Version}").Should().Equal("Contacts:3", "Billing:1", "app:1");

        var unknown = () => runner.BaselineAsync("1", stream: "Shipping", cancellationToken: TestToken);
        (await unknown.Should().ThrowAsync<MigrationException>()).Which.Message.Should()
            .Contain("No migration stream is named 'Shipping'");
    }

    [Fact]
    public async Task AFailedNoTransactionStep_BlocksTheRun_UntilResolvedInItsStream() {
        var connectionString = await CreateDatabaseAsync();
        var runner = CreateRunner(connectionString, Only(Stream("Contacts", "contacts", "NoTxFail")));

        var act = () => runner.MigrateAsync(TestToken);
        (await act.Should().ThrowAsync<MigrationExecutionException>()).Which.Message.Should()
            .Contain("stream: \"Contacts\"");

        var blocked = () => runner.MigrateAsync(TestToken);
        var failedState = (await blocked.Should().ThrowAsync<MigrationFailedStateException>()).Which;
        failedState.Version.Should().Be("2");
        failedState.Stream.Should().Be("Contacts");

        // The application's stream has no failed row; the step is resolved in its own stream.
        var wrongStream = () => runner.ResolveFailedAsync("2", ResolveAction.MarkApplied, cancellationToken: TestToken);
        await wrongStream.Should().ThrowAsync<MigrationException>();
        await runner.ResolveFailedAsync("2", ResolveAction.MarkApplied, stream: "Contacts", cancellationToken: TestToken);

        (await runner.MigrateAsync(TestToken)).Should().BeEmpty();
        (await runner.ValidateAsync(TestToken)).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task AStreamRegisteredInTheContainer_JoinsThePlan() {
        // The generated bootstrapper registers a module's stream this way, outside the module's switch, so a
        // switched-off module's migrations still run.
        var connectionString = await CreateDatabaseAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        AddProvider(services, connectionString);
        services.AddElarionMigrationStream(Stream("Contacts", "contacts", "Ordered"));
        services.AddElarionMigrations(o => {
            o.ApplyOnStartup = false;
            o.AddScripts(typeof(MigrationStreamScenarios).Assembly, ScriptPrefix + "Ordered.App.");
        });
        await using var provider = services.BuildServiceProvider();

        var applied = await provider.GetRequiredService<IMigrationRunner>().MigrateAsync(TestToken);

        applied.Select(a => $"{a.Step.Stream ?? "app"}:{a.Step.Version}").Should().Equal(
            "Contacts:1", "Contacts:2", "app:1");
    }

    private MigrationOptions Ordered() {
        var options = new MigrationOptions();
        options.AddScripts(typeof(MigrationStreamScenarios).Assembly, ScriptPrefix + "Ordered.App.");
        options.AddStream(Stream("Billing", "billing", "Ordered", dependsOn: "Contacts"));
        options.AddStream(Stream("Contacts", "contacts", "Ordered") with {
            Scopes = [
                new MigrationStreamScope(typeof(MigrationStreamScenarios).Assembly, ScriptPrefix + "Ordered.Contacts"),
                new MigrationStreamScope(typeof(MigrationStreamScenarios).Assembly, StepsNamespace),
            ],
        });
        options.AddCodeMigrations(new ContactsStep(
            "3", $"INSERT INTO {Table("contacts", "people")} (id, name, email) VALUES (1, 'ada', 'ada@example.org')"));
        return options;
    }

    private static MigrationOptions Only(MigrationStream stream) {
        var options = new MigrationOptions();
        options.AddStream(stream);
        return options;
    }

    private MigrationStream Stream(string name, string schema, string scenario, string? dependsOn = null) {
        return new MigrationStream {
            Name = name,
            Schema = schema,
            DependsOn = dependsOn is null ? [] : [dependsOn],
            Scopes = [new MigrationStreamScope(typeof(MigrationStreamScenarios).Assembly, $"{ScriptPrefix}{scenario}.{name}")],
        };
    }
}
