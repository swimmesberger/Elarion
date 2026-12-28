using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Scheduling;
using Elarion.Features;
using Elarion.Hosting;
using Elarion.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Hosting;

/// <summary>
/// The composition document (ADR-0163, spec 0035): what a host composes, written by the application's
/// <c>composition</c> command from its registrations, without a database and without building a provider.
/// </summary>
public sealed class CompositionDocumentTests : IDisposable {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _contentRoot = Directory.CreateTempSubdirectory("elarion-composition-").FullName;

    public interface IWorkerDirectory;

    public interface ITimeEntryRule;

    public interface ITimeEntryStore;

    private sealed class SqliteTimeEntryStore : ITimeEntryStore;

    private sealed class StaffDirectory : IWorkerDirectory;

    private sealed class NoBlockBeyondADay : ITimeEntryRule;

    private sealed class NoWeekends : ITimeEntryRule;

    private sealed class NoNights : ITimeEntryRule;

    private static readonly ElarionCompositionDescription Description = new() {
        Application = new ElarionComposedAssembly { Name = "Acme.Host", Version = "1.0.0+abc" },
        Modules = [
            new ElarionComposedModule {
                Name = "TimeTracking",
                Assembly = new ElarionComposedAssembly { Name = "Acme.TimeTracking", Version = "2.1.0" },
                Contracts = new ElarionComposedAssembly { Name = "Acme.TimeTracking.Contract", Version = "2.1.0" },
                Parts = [
                    new ElarionComposedAssembly { Name = "Acme.TimeTracking.Csv", Version = "2.1.0" },
                    new ElarionComposedAssembly {
                        Name = "Acme.TimeTracking.PostgreSql", Version = "2.1.0", Database = ElarionDatabaseKind.PostgreSql
                    }
                ],
                IsSwitchable = true,
                Schema = "time_tracking",
                DatabaseParts = [
                    new ElarionModuleDatabasePart { Database = ElarionDatabaseKind.Sqlite, Assembly = "Acme.TimeTracking.Sqlite" },
                    new ElarionModuleDatabasePart { Database = ElarionDatabaseKind.PostgreSql, Assembly = "Acme.TimeTracking.PostgreSql" }
                ],
                ReadSurface = ["time_tracking.weekly_hours"],
                RequiredPorts = [typeof(IWorkerDirectory)],
                ExtensionPoints = [typeof(ITimeEntryRule)],
                Operations = ["timeTracking.record", "timeTracking.exportCsv"]
            },
            new ElarionComposedModule {
                Name = "Payroll",
                Assembly = new ElarionComposedAssembly { Name = "Acme.Payroll", Version = "2.1.0" },
                DependsOn = ["TimeTracking"],
                Reads = ["TimeTracking"],
                OptionalReads = ["Billing"]
            }
        ],
        AvailableModules = [
            new ElarionAvailableModule {
                Name = "Jobs", Assembly = new ElarionComposedAssembly { Name = "Elarion.Jobs", Version = "1.0.0" }
            }
        ]
    };

    public void Dispose() {
        Directory.Delete(_contentRoot, recursive: true);
    }

    [Fact]
    public void TheDocument_SaysWhatTheHostComposes_FromTheBuildAndTheRegistrations() {
        var builder = Builder();
        builder.Services.AddSingleton<IWorkerDirectory, StaffDirectory>();
        builder.Services.AddSingleton<ITimeEntryRule, NoBlockBeyondADay>();
        builder.Services.AddSingleton<ITimeEntryRule>(static _ => new NoWeekends());
        // A module's [Service] under a module contract: a plain registration, named by its implementation.
        builder.Services.AddSingleton<ITimeEntryRule, NoNights>();
        builder.Services.AddKeyedSingleton<IWorkerDirectory, StaffDirectory>("other");
        builder.Services.AddSingleton(new PermissionCatalogModule {
            Module = "TimeTracking",
            Permissions = [
                new PermissionCatalogEntry { Permission = "timeTracking.record", Resource = "timeTracking", Verb = "record" },
                new PermissionCatalogEntry { Permission = "timeTracking.export", Resource = "timeTracking", Verb = "export" }
            ],
            Roles = []
        });
        builder.Services.AddElarionBackendFeatureFlag("timeTracking.overtime", "TimeTracking");
        builder.Services.AddSingleton(Job("timeTracking.remind"));
        builder.Services.AddSingleton(Job("timeTracking.closeWeek") with {
            Schedule = new JobSchedule { Every = "7d", CreateCommand = static () => new object() }
        });
        builder.Services.AddSingleton(new NodeTimerDescriptor {
            Name = "Acme.TimeTracking.RateCache.RefreshAsync", Interval = "5m", InvokeAsync = static (_, _) => ValueTask.CompletedTask
        });
        Compose(builder);

        using var document = Document(builder);

        var root = document.RootElement;
        root.GetProperty("format").GetInt32().Should().Be(1);
        root.GetProperty("application").GetProperty("version").GetString().Should().Be("1.0.0+abc");
        root.GetProperty("database").GetString().Should().Be("InMemory");
        // Spec 0069: the recurring work of the host, a job on one node of the cluster and a node timer on every node.
        root.GetProperty("jobs").EnumerateArray().Select(static j => j.GetString()).Should()
            .Equal("timeTracking.closeWeek", "timeTracking.remind");
        root.GetProperty("schedules").EnumerateArray().Select(static j => j.GetString()).Should()
            .Equal("timeTracking.closeWeek");
        root.GetProperty("nodeTimers").EnumerateArray().Select(static t => t.GetString()).Should()
            .Equal("Acme.TimeTracking.RateCache.RefreshAsync");

        var modules = root.GetProperty("modules").EnumerateArray().ToList();
        modules.Select(static m => m.GetProperty("name").GetString()).Should().Equal("TimeTracking", "Payroll");
        // Spec 0165, FR-006: what the host could name in [assembly: OptInModules] and does not.
        var available = root.GetProperty("availableModules").EnumerateArray().Should().ContainSingle().Subject;
        available.GetProperty("name").GetString().Should().Be("Jobs");
        available.GetProperty("assembly").GetProperty("name").GetString().Should().Be("Elarion.Jobs");

        var timeTracking = modules[0];
        timeTracking.GetProperty("assembly").GetProperty("name").GetString().Should().Be("Acme.TimeTracking");
        timeTracking.GetProperty("contracts").GetProperty("name").GetString().Should().Be("Acme.TimeTracking.Contract");
        timeTracking.GetProperty("parts")[0].GetProperty("name").GetString().Should().Be("Acme.TimeTracking.Csv");
        timeTracking.GetProperty("parts")[0].GetProperty("database").ValueKind.Should().Be(JsonValueKind.Null);
        timeTracking.GetProperty("parts")[1].GetProperty("database").GetString().Should().Be("PostgreSql");
        timeTracking.GetProperty("database").ValueKind.Should().Be(JsonValueKind.Null);
        timeTracking.GetProperty("databaseParts").EnumerateArray()
            .Select(static p => (p.GetProperty("database").GetString(), p.GetProperty("assembly").GetString()))
            .Should().Equal(("PostgreSql", "Acme.TimeTracking.PostgreSql"), ("Sqlite", "Acme.TimeTracking.Sqlite"));
        timeTracking.GetProperty("switch").GetString().Should().Be("Modules:TimeTracking:Enabled");
        timeTracking.GetProperty("enabled").GetBoolean().Should().BeTrue();
        timeTracking.GetProperty("schema").GetString().Should().Be("time_tracking");
        timeTracking.GetProperty("readSurface").EnumerateArray().Select(static r => r.GetString())
            .Should().Equal("time_tracking.weekly_hours");
        timeTracking.GetProperty("reads").GetArrayLength().Should().Be(0);
        var port = timeTracking.GetProperty("requiredPorts")[0];
        port.GetProperty("type").GetString().Should().Be(typeof(IWorkerDirectory).FullName!.Replace('+', '.'));
        port.GetProperty("implementations").EnumerateArray().Select(static i => i.GetString())
            .Should().Equal(new[] { typeof(StaffDirectory).FullName!.Replace('+', '.') }, "a keyed registration does not count");
        timeTracking.GetProperty("extensionPoints")[0].GetProperty("contributions").EnumerateArray()
            .Select(static i => i.GetString())
            .Should().Equal(typeof(NoBlockBeyondADay).FullName!.Replace('+', '.'), "a factory",
                typeof(NoNights).FullName!.Replace('+', '.'));
        timeTracking.GetProperty("operations").EnumerateArray().Select(static o => o.GetString())
            .Should().Equal("timeTracking.exportCsv", "timeTracking.record");
        timeTracking.GetProperty("permissions").EnumerateArray().Select(static p => p.GetString())
            .Should().Equal("timeTracking.export", "timeTracking.record");
        timeTracking.GetProperty("flags").EnumerateArray().Select(static f => f.GetString())
            .Should().Equal("timeTracking.overtime");

        var payroll = modules[1];
        payroll.GetProperty("contracts").ValueKind.Should().Be(JsonValueKind.Null);
        payroll.GetProperty("switch").ValueKind.Should().Be(JsonValueKind.Null, "the host did not name it switchable");
        payroll.GetProperty("dependsOn").EnumerateArray().Select(static d => d.GetString()).Should().Equal("TimeTracking");
        payroll.GetProperty("reads").EnumerateArray().Select(static d => d.GetString()).Should().Equal("TimeTracking");
        payroll.GetProperty("optionalReads").EnumerateArray().Select(static d => d.GetString()).Should().Equal("Billing");
        payroll.GetProperty("readSurface").GetArrayLength().Should().Be(0);
        payroll.GetProperty("permissions").GetArrayLength().Should().Be(0);
        payroll.GetProperty("operations").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public void TheDocument_SaysWhichCapabilitiesAModuleUses_AndWhetherTheHostProvidesThem() {
        var builder = Builder();
        foreach (var (capability, handler) in new[] {
                     (ElarionCapability.Auditing, "RecordTime"), (ElarionCapability.Auditing, "ExportCsv"),
                     (ElarionCapability.Validation, "RecordTime")
                 })
            builder.Services.AddSingleton(new ElarionCapabilityUse { Capability = capability, Module = "TimeTracking", Handler = handler });
        builder.Services.AddSingleton<Elarion.Abstractions.Validation.IRequestValidator>(static _ => null!);
        Compose(builder);

        using var document = Document(builder);

        var modules = document.RootElement.GetProperty("modules");
        var capabilities = modules[0].GetProperty("capabilities").EnumerateArray().ToList();
        capabilities.Select(static c => c.GetProperty("capability").GetString()).Should().Equal("Auditing", "Validation");
        capabilities[0].GetProperty("service").GetString().Should().Be("Elarion.Abstractions.Auditing.IAuditTrail");
        capabilities[0].GetProperty("handlers").EnumerateArray().Select(static h => h.GetString())
            .Should().Equal("ExportCsv", "RecordTime");
        capabilities[0].GetProperty("provided").GetBoolean().Should().BeFalse();
        capabilities[1].GetProperty("provided").GetBoolean().Should().BeTrue();
        modules[1].GetProperty("capabilities").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public void AModuleConfigurationSwitchesOff_IsListedAsOff_WithWhatTheBuildKnows() {
        var builder = Builder();
        builder.Configuration.AddInMemoryCollection([new("Modules:TimeTracking:Enabled", "false")]);
        Compose(builder);

        using var document = Document(builder);

        var timeTracking = document.RootElement.GetProperty("modules")[0];
        timeTracking.GetProperty("enabled").GetBoolean().Should().BeFalse();
        timeTracking.GetProperty("schema").GetString().Should().Be("time_tracking");
        timeTracking.GetProperty("requiredPorts")[0].GetProperty("implementations").GetArrayLength().Should().Be(0);
        timeTracking.GetProperty("operations").GetArrayLength().Should().Be(2, "the build knows them");
    }

    [Fact]
    public void TheDocument_IsTheSameForTheSameComposition_AndEndsInOneLineFeed() {
        var first = Builder();
        Compose(first);
        var second = Builder();
        Compose(second);

        var text = Text(first);

        text.Should().Be(Text(second));
        text.Should().NotContain("\r").And.EndWith("}\n");
    }

    [Fact]
    public async Task TheCompositionCommand_WritesTheDocumentToTheContentRoot() {
        var builder = Builder();
        Compose(builder);

        var exitCode = await builder.RunElarionCommandAsync(["composition"], Ct);

        exitCode.Should().Be(0);
        var written = await File.ReadAllTextAsync(Path.Combine(_contentRoot, ElarionCompositionDocument.FileName), Ct);
        written.Should().Be(Text(builder));
    }

    [Fact]
    public async Task TheCompositionCommand_WritesWhereOutputSays() {
        var builder = Builder();
        Compose(builder);

        var exitCode = await builder.RunElarionCommandAsync(["composition", "--output", "deploy/app.json"], Ct);

        exitCode.Should().Be(0);
        File.Exists(Path.Combine(_contentRoot, "deploy", "app.json")).Should().BeTrue();
    }

    [Fact]
    public async Task TheCompositionCommand_RefusesAnUnknownArgument() {
        var builder = Builder();
        Compose(builder);

        var exitCode = await builder.RunElarionCommandAsync(["composition", "--force"], Ct);

        exitCode.Should().Be(2);
    }

    [Fact]
    public async Task OtherArguments_StartTheApplication() {
        var builder = Builder();
        Compose(builder);

        (await builder.RunElarionCommandAsync([], Ct)).Should().BeNull();
        (await builder.RunElarionCommandAsync(["--urls", "http://localhost:5000"], Ct)).Should().BeNull();
        (await builder.RunElarionCommandAsync(["db", "status"], Ct)).Should().BeNull(
            "the database commands come with Elarion.Migrations, which this host does not register");
    }

    [Fact]
    public async Task TheDatabaseCommands_JoinTheSameCommandLine() {
        var builder = Builder();
        builder.Services.AddElarionMigrations();
        Compose(builder);

        builder.Services.Count(static d => d.ServiceType == typeof(IElarionCommand))
            .Should().Be(2, "the database commands and the composition command");
        (await builder.RunElarionCommandAsync(["db", "help"], Ct)).Should().Be(0);
    }

    // ADR-0209: a module-internal port is declared by the module's own registrations, not described by the build, so the
    // document lists it from the registrations, with the part that implements it.
    [Fact]
    public void AModuleInternalPort_IsListedFromTheRegistrations() {
        var builder = Builder();
        builder.Services.AddSingleton(new ElarionPort { Module = "TimeTracking", Type = typeof(ITimeEntryStore), IsRequired = true });
        builder.Services.AddSingleton<ITimeEntryStore, SqliteTimeEntryStore>();
        Compose(builder);

        using var document = Document(builder);

        var ports = document.RootElement.GetProperty("modules")[0].GetProperty("requiredPorts").EnumerateArray().ToList();
        ports.Select(static p => p.GetProperty("type").GetString()).Should().Equal(
            typeof(ITimeEntryStore).FullName!.Replace('+', '.'), typeof(IWorkerDirectory).FullName!.Replace('+', '.'));
        ports[0].GetProperty("implementations")[0].GetString().Should().Be(typeof(SqliteTimeEntryStore).FullName!.Replace('+', '.'));
    }

    [Fact]
    public void AHostNotComposedWithAddElarion_HasNoDocument() {
        var builder = Builder();

        ElarionCompositionDocument.IsComposed(builder.Services).Should().BeFalse();
        var act = () => ElarionCompositionDocument.Write(builder.Services, builder.Configuration, Stream.Null);
        act.Should().Throw<InvalidOperationException>().WithMessage("*not composed with builder.AddElarion*");
    }

    private HostApplicationBuilder Builder() {
        return Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings {
            EnvironmentName = Environments.Production,
            ContentRootPath = _contentRoot
        });
    }

    private static void Compose(IHostApplicationBuilder builder) {
        ElarionComposition.Compose(builder, static elarion => elarion.UseInMemory(),
            static elarion => elarion.Describe(Description),
            static (services, validate) => services.BuildServiceProvider(
                new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
    }

    // A job as the generated registration of the TimeTracking module adds it; the document reads only its name and schedule.
    private static JobDescriptor Job(string name) {
        return new JobDescriptor {
            Name = name,
            Module = "TimeTracking",
            HandlerType = typeof(CompositionDocumentTests),
            CommandType = typeof(object),
            Serialize = static (_, _) => "{}",
            Deserialize = static (_, _) => new object(),
            DispatchAsync = static (_, _, _) => ValueTask.FromResult<Elarion.Abstractions.AppError?>(null)
        };
    }

    private static string Text(IHostApplicationBuilder builder) {
        using var stream = new MemoryStream();
        ElarionCompositionDocument.Write(builder.Services, builder.Configuration, stream);
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static JsonDocument Document(IHostApplicationBuilder builder) {
        return JsonDocument.Parse(Text(builder));
    }
}
