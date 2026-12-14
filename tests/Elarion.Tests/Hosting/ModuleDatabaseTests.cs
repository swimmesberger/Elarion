using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Hosting;

/// <summary>
/// The database a module or its part is written for (ADR-0209, spec 0060): a host requirement of its own, and a host on
/// another SQL database refuses to start before anything migrates, with a sentence that names the module or the part.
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
            Kind = ElarionHostRequirementKind.Database, Database = ElarionDatabaseKind.PostgreSql, Part = (string?)null,
            Reason = "written for PostgreSQL", Remedy = "compose it into a host on PostgreSQL",
            Implementations = new[] { "PostgreSQL" }, IsProvided = true
        });
        requirement.Service.Should().Be<ElarionDatabase>();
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
    public void APartForAnotherDatabase_IsRefused_NamingThePart() {
        var builder = Compose(Sqlite, Module("TimeTracking", null, Part("Suite.TimeTracking.PostgreSql", ElarionDatabaseKind.PostgreSql)));

        ElarionHostRequirements.Of(builder.Services, "TimeTracking").Single().Reason
            .Should().Be("part Suite.TimeTracking.PostgreSql is written for PostgreSQL");
        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(
            "- Module TimeTracking's part Suite.TimeTracking.PostgreSql is written for PostgreSQL, and the host's database is "
            + "SQLite: reference the module's part for SQLite instead.");
    }

    [Fact]
    public void ThePartForTheHostsDatabase_IsProvided() {
        var builder = Compose(Sqlite, Module("TimeTracking", null, Part("Suite.TimeTracking.Sqlite", ElarionDatabaseKind.Sqlite),
            Part("Suite.TimeTracking.Excel", null)));

        ElarionHostRequirements.Of(builder.Services, "TimeTracking").Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { Part = "Suite.TimeTracking.Sqlite", IsProvided = true });
        builder.Build().Dispose();
    }

    [Fact]
    public void AModuleWhosePartIsNotReferenced_IsRefused_ForItsInternalPort() {
        // What the module's generated AddPorts registers for its internal port, inside the module's switch.
        var builder = Compose(Sqlite, Module("TimeTracking", null), elarion =>
            elarion.Services.AddSingleton(new ElarionPort { Module = "TimeTracking", Type = typeof(ITimeEntryStore), IsRequired = true }));

        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(
            "- Module TimeTracking requires ITimeEntryStore, and no implementation is registered.");
    }

    [Fact]
    public void PartsOfOneModuleForTwoDatabases_AreRefusedAsOneGap() {
        var builder = Compose(PostgreSql, Module("TimeTracking", null,
            Part("Suite.TimeTracking.Sqlite", ElarionDatabaseKind.Sqlite),
            Part("Suite.TimeTracking.PostgreSql", ElarionDatabaseKind.PostgreSql)));

        var act = () => builder.Build();

        var message = act.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().Contain(
            "- Module TimeTracking has parts for PostgreSQL (Suite.TimeTracking.PostgreSql) and SQLite (Suite.TimeTracking.Sqlite): "
            + "reference only the part for the host's database.");
        message.Should().NotContain("'s part", "the two parts are said once, as one gap");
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
    public void TheDatabaseRequirements_FollowTheOthers_ModuleFirstThenItsPartsByName() {
        var builder = Compose(PostgreSql, Module("TimeTracking", ElarionDatabaseKind.PostgreSql,
            Part("Suite.TimeTracking.Reports", ElarionDatabaseKind.PostgreSql),
            Part("Suite.TimeTracking.Archive", ElarionDatabaseKind.PostgreSql)), elarion =>
            elarion.RequirePort("TimeTracking", typeof(IDisposable)));

        ElarionHostRequirements.Of(builder.Services, "TimeTracking").Select(static r => (r.Kind, r.Part)).Should().Equal(
            (ElarionHostRequirementKind.RequiredPort, null),
            (ElarionHostRequirementKind.Database, null),
            (ElarionHostRequirementKind.Database, "Suite.TimeTracking.Archive"),
            (ElarionHostRequirementKind.Database, "Suite.TimeTracking.Reports"));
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

    private static ElarionComposedAssembly Part(string name, ElarionDatabaseKind? database) {
        return new ElarionComposedAssembly { Name = name, Version = "1.0.0", Database = database };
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
