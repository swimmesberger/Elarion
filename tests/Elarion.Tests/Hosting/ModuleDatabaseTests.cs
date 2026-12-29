using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Hosting;

/// <summary>
/// The database a module is written for, or its part per database (ADR-0209, spec 0060): a host requirement of its own,
/// and a host on a SQL database without what it needs refuses to start before anything migrates, in one sentence per
/// module that names the module and the part.
/// </summary>
public sealed class ModuleDatabaseTests {
    // The module's internal store, which a part per database implements.
    private interface ITimeEntryStore;

    private static readonly ElarionDatabase PostgreSql = new() { Kind = ElarionDatabaseKind.PostgreSql, ConnectionString = "Host=unused" };

    private static readonly ElarionDatabase Sqlite = new() { Kind = ElarionDatabaseKind.Sqlite, ConnectionString = "Data Source=unused" };

    [Fact]
    public void AModuleWrittenForPostgreSql_InAHostOnSqlite_IsRefusedBeforeItMigrates() {
        var builder = Compose(Sqlite, Module("AiGateway", ElarionDatabaseKind.PostgreSql));

        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(
            "- Module AiGateway is written for PostgreSQL, and the host's database is SQLite: compose it into a host on PostgreSQL.");
    }

    [Fact]
    public void AModuleWrittenForTheHostsDatabase_IsProvided_AndTheHostBuilds() {
        var builder = Compose(PostgreSql, Module("AiGateway", ElarionDatabaseKind.PostgreSql));

        var requirement = ElarionHostRequirements.Of(builder.Services, "AiGateway").Should().ContainSingle().Which;

        requirement.Should().BeEquivalentTo(new {
            Kind = ElarionHostRequirementKind.Database, Database = ElarionDatabaseKind.PostgreSql,
            Reason = "written for PostgreSQL", Remedy = "compose it into a host on PostgreSQL",
            Implementations = new[] { "PostgreSQL" }, IsProvided = true
        });
        requirement.Service.Should().Be(nameof(ElarionDatabase));
        builder.Build().Dispose();
    }

    [Fact]
    public void AHostWithoutASqlDatabase_IsNotRefused_ForItRunsNoMigrations() {
        var builder = Compose(ElarionDatabase.InMemory, Module("AiGateway", ElarionDatabaseKind.PostgreSql));

        ElarionHostRequirements.Of(builder.Services, "AiGateway").Single().IsProvided.Should().BeTrue();
        builder.Build().Dispose();
    }

    [Fact]
    public void AModuleThatNamesNoDatabase_HasNoDatabaseRequirement_AndComposesAsBefore() {
        var builder = Compose(Sqlite, Module("TimeTracking", null));

        ElarionHostRequirements.Of(builder.Services, "TimeTracking").Should().BeEmpty();
        builder.Build().Dispose();
    }

    [Fact]
    public void ThePartForTheHostsDatabase_IsProvided_AndAPartWithoutADatabaseIsNoneOfTheModulesDatabaseParts() {
        var builder = Compose(Sqlite, TimeTracking(Part("Suite.TimeTracking.Sqlite"), Part("Suite.TimeTracking.Excel")));

        ElarionHostRequirements.Of(builder.Services, "TimeTracking").Should().ContainSingle().Which.Should().BeEquivalentTo(new {
            Kind = ElarionHostRequirementKind.Database, Database = (ElarionDatabaseKind?)null,
            DatabaseParts = TimeTrackingParts,
            Reason = "written for PostgreSQL and SQLite, a part for each",
            Remedy = "reference Suite.TimeTracking.PostgreSql on PostgreSQL, reference Suite.TimeTracking.Sqlite on SQLite",
            Implementations = new[] { "Suite.TimeTracking.Sqlite" }, IsProvided = true
        });
        builder.Build().Dispose();
    }

    [Fact]
    public void AModuleWhosePartForTheHostsDatabaseIsNotReferenced_IsRefused_NamingThePart_NotItsInternalPort() {
        var builder = Compose(Sqlite, TimeTracking(), RequireInternalStore);

        var act = () => builder.Build();

        var message = act.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().Contain("- Module TimeTracking's part for SQLite is not referenced: reference Suite.TimeTracking.Sqlite.");
        message.Should().NotContain("ITimeEntryStore", "the host can neither see nor implement the module's internal store");
    }

    [Fact]
    public void APartForAnotherDatabase_IsRefused_NamingThePartForTheHostsDatabase() {
        var builder = Compose(Sqlite, TimeTracking(Part("Suite.TimeTracking.PostgreSql")), RequireInternalStore);

        var act = () => builder.Build();

        var message = act.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().Contain(
            "- Module TimeTracking's part Suite.TimeTracking.PostgreSql is written for PostgreSQL, and the host's database is "
            + "SQLite: reference Suite.TimeTracking.Sqlite instead.");
        message.Should().NotContain("ITimeEntryStore");
    }

    [Fact]
    public void PartsOfOneModuleForTwoDatabases_AreRefusedAsOneGap() {
        var builder = Compose(PostgreSql, TimeTracking(Part("Suite.TimeTracking.Sqlite"), Part("Suite.TimeTracking.PostgreSql")));

        var act = () => builder.Build();

        var message = act.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().Contain(
            "- Module TimeTracking has parts for PostgreSQL (Suite.TimeTracking.PostgreSql) and SQLite (Suite.TimeTracking.Sqlite): "
            + "reference only the part for the host's database.");
        message.Should().NotContain("'s part", "the two parts are said once, as one gap");
    }

    [Fact]
    public void AModuleWithNoPartForTheHostsDatabase_IsRefused_NamingTheDatabasesItSupports() {
        var module = TimeTracking() with { DatabaseParts = [TimeTrackingParts[0]] };
        var builder = Compose(Sqlite, module);

        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(
            "- Module TimeTracking has no part for SQLite, only for PostgreSQL: compose it into a host on PostgreSQL.");
    }

    [Fact]
    public void APartOfAnotherVersionThanItsModule_IsRefused_ForItImplementsTheModulesInternalStore() {
        var builder = Compose(Sqlite, TimeTracking(Part("Suite.TimeTracking.Sqlite", "1.2.0")) with {
            Assembly = new ElarionComposedAssembly { Name = "Suite.TimeTracking", Version = "1.3.0" }
        });

        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(
            "- Module TimeTracking's part Suite.TimeTracking.Sqlite is version 1.2.0, and the module is version 1.3.0: "
            + "reference Suite.TimeTracking.Sqlite of the module's version.");
    }

    [Fact]
    public void APartOfTheModulesVersion_BuiltFromAnotherCommit_IsProvided() {
        var builder = Compose(Sqlite, TimeTracking(Part("Suite.TimeTracking.Sqlite", "1.3.0+0a1b2c")) with {
            Assembly = new ElarionComposedAssembly { Name = "Suite.TimeTracking", Version = "1.3.0+9f8e7d" }
        });

        ElarionHostRequirements.Of(builder.Services, "TimeTracking").Single().IsProvided.Should().BeTrue();
        builder.Build().Dispose();
    }

    [Fact]
    public void AHostWithoutASqlDatabase_NeedsNoPartForTheModule() {
        var builder = Compose(ElarionDatabase.InMemory, TimeTracking());

        ElarionHostRequirements.Of(builder.Services, "TimeTracking").Single().IsProvided.Should().BeTrue();
        builder.Build().Dispose();
    }

    [Fact]
    public void ASwitchedOffModule_KeepsItsDatabaseRequirement_ForItsMigrationsRunAnyway() {
        var module = Module("AiGateway", ElarionDatabaseKind.PostgreSql) with { IsSwitchable = true };
        var builder = Compose(Sqlite, module);
        builder.Configuration["Modules:AiGateway:Enabled"] = "false";

        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("Module AiGateway is written for PostgreSQL");
    }

    [Fact]
    public void TheDatabaseRequirement_FollowsTheOthers() {
        var builder = Compose(PostgreSql, Module("TimeTracking", ElarionDatabaseKind.PostgreSql), elarion =>
            elarion.RequirePort("TimeTracking", typeof(IDisposable)));

        ElarionHostRequirements.Of(builder.Services, "TimeTracking").Select(static r => r.Kind).Should().Equal(
            ElarionHostRequirementKind.RequiredPort, ElarionHostRequirementKind.Database);
    }

    private static readonly ElarionModuleDatabasePart[] TimeTrackingParts = [
        new() { Database = ElarionDatabaseKind.PostgreSql, Assembly = "Suite.TimeTracking.PostgreSql" },
        new() { Database = ElarionDatabaseKind.Sqlite, Assembly = "Suite.TimeTracking.Sqlite" }
    ];

    // A module with a part per database, as [ModuleDatabasePart] declares them, and the parts the host references.
    private static ElarionComposedModule TimeTracking(params ElarionComposedAssembly[] parts) {
        return Module("TimeTracking", null, parts) with { DatabaseParts = TimeTrackingParts };
    }

    // What the module's generated AddPorts registers for its internal store, inside the module's switch.
    private static void RequireInternalStore(IElarionBuilder elarion) {
        elarion.Services.AddSingleton(new ElarionPort { Module = "TimeTracking", Type = typeof(ITimeEntryStore), IsRequired = true });
    }

    private static ElarionComposedModule Module(string name, ElarionDatabaseKind? database, params ElarionComposedAssembly[] parts) {
        return new ElarionComposedModule {
            Name = name,
            Assembly = new ElarionComposedAssembly { Name = "Suite." + name, Version = "1.0.0" },
            Parts = parts,
            Schema = "module_schema",
            Database = database
        };
    }

    private static ElarionComposedAssembly Part(string name, string version = "1.0.0") {
        return new ElarionComposedAssembly { Name = name, Version = version };
    }

    private static HostApplicationBuilder Compose(ElarionDatabase database, ElarionComposedModule module,
        Action<IElarionBuilder>? compose = null) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings {
            EnvironmentName = Environments.Production
        });
        builder.Services.AddLogging();
        ElarionComposition.Compose(builder, elarion => elarion.UseDatabase(database), elarion => {
            compose?.Invoke(elarion);
            elarion.Describe(new ElarionCompositionDescription {
                Application = new ElarionComposedAssembly { Name = "Suite.Host", Version = "1.0.0" },
                Modules = [module]
            });
        }, static (services, validate) =>
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
        return builder;
    }
}
