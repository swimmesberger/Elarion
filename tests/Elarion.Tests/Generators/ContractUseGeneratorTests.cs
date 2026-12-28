using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// Spec 0155, FR-002 and FR-012: a constructor parameter whose type names its capability (<c>[UsesCapability]</c>) is recorded as
/// a use, for the types of a module, the kernel services and the classes of the host.
/// </summary>
public sealed class ContractUseGeneratorTests {
    private const string ModuleFile = "Sample_Gateway_GatewayModuleElarionModuleServices.ContractUses.g.cs";
    private const string HostFile = "ElarionAssemblyServices.Uses.g.cs";

    private const string Module =
        """
        using System.Collections.Generic;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Jobs;
        using Elarion.Abstractions.Modules;
        using Elarion.Abstractions.Protection;
        using Elarion.Abstractions.Queues;

        namespace Sample.Gateway {
            [AppModule("Gateway")]
            public static class GatewayModule { }

            public sealed record Reading;

            public sealed class UpstreamSecrets(IColumnProtector protector) {
                public IColumnProtector Protector { get; } = protector;
            }

            public sealed class RotateKey {
                public RotateKey(string name, IColumnProtector protector) { }
            }

            public sealed class Readings(IQueue<Reading> queue) {
                public IQueue<Reading> Queue { get; } = queue;
            }

            public sealed class EveryScheduler(IEnumerable<IJobs> all) {
                public IEnumerable<IJobs> All { get; } = all;
            }

            public sealed class MayGoWithout(IJobs? jobs = null) {
                public IJobs? Jobs { get; } = jobs;
            }

            public sealed class Unrelated(string name, IEnumerable<string> more) {
                public string Name { get; } = name + more;
            }
        }
        """;

    private const string Outside =
        """

        namespace Sample.Kernel {
            [Elarion.Abstractions.Service]
            public sealed class Clock(Elarion.Abstractions.Jobs.IJobs jobs) {
                public object Jobs { get; } = jobs;
            }
        }

        namespace Sample.Web {
            public sealed class ImportEndpoint(Elarion.Abstractions.Jobs.ISchedules schedules) {
                public object Schedules { get; } = schedules;
            }
        }
        """;

    [Fact]
    public void Spec0155_FR002_ATypeOfAModule_IsRecorded_WithTheContractItInjects() {
        var (result, errors) = Run(Module);

        errors.Should().BeEmpty();
        var uses = Generated(result, ModuleFile);
        uses.Should().Contain("static partial void RecordContractUses(");
        uses.Should().Contain(
            "Capability = global::Elarion.Abstractions.Hosting.ElarionCapability.ProtectedColumns, Module = \"Gateway\", "
            + "Handler = \"RotateKey\", Contract = typeof(global::Elarion.Abstractions.Protection.IColumnProtector), IsModuleSwitchedOff = isSwitchedOff }");
        uses.Should().Contain("Handler = \"UpstreamSecrets\"");
        uses.Should().NotContain("Unrelated").And.NotContain("Reading\"");
        uses.IndexOf("RotateKey", StringComparison.Ordinal).Should()
            .BeLessThan(uses.IndexOf("UpstreamSecrets", StringComparison.Ordinal), "the uses are sorted");
    }

    [Fact]
    public void Spec0155_FR002_AGenericContract_AndACollectionOfContracts_AreUses() {
        var uses = Generated(Run(Module).Result, ModuleFile);

        uses.Should().Contain(
            "ElarionCapability.Queues, Module = \"Gateway\", Handler = \"Readings\", Contract = typeof(global::Elarion.Abstractions.Queues.IQueue<>), IsModuleSwitchedOff");
        uses.Should().Contain(
            "ElarionCapability.Jobs, Module = \"Gateway\", Handler = \"EveryScheduler\", Contract = typeof(global::Elarion.Abstractions.Jobs.IJobs), IsModuleSwitchedOff");
    }

    [Fact]
    public void Spec0155_FR012_AParameterThatMayBeMissing_IsAnOptionalUse() {
        Generated(Run(Module).Result, ModuleFile).Should().Contain(
            "Handler = \"MayGoWithout\", IsOptional = true, Contract = typeof(global::Elarion.Abstractions.Jobs.IJobs)");
    }

    [Fact]
    public void Spec0155_FR012_AType_NeedsTheContract_ThatMayNotBeMissing() {
        var uses = Generated(Run(
            """
            #nullable enable
            using Elarion.Abstractions.Jobs;

            namespace Sample.Gateway {
                [Elarion.Abstractions.Modules.AppModule("Gateway")]
                public static class GatewayModule { }

                public sealed class Imports(IJobs? jobs, ISchedules schedules) {
                    public object? All { get; } = jobs ?? (object)schedules;
                }
            }
            """).Result, ModuleFile);

        uses.Should().Contain("Handler = \"Imports\", Contract = typeof(global::Elarion.Abstractions.Jobs.ISchedules)")
            .And.Contain("Handler = \"Imports\", IsOptional = true, Contract = typeof(global::Elarion.Abstractions.Jobs.IJobs)");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Spec0155_FR002_OutsideEveryModule_AKernelServiceCounts_AndAClassOfTheHostOnly(bool isHost) {
        var (result, errors) = Run(Module + Outside, isHost);

        errors.Should().BeEmpty();
        var uses = Generated(result, HostFile);
        uses.Should().Contain("Module = global::Elarion.Abstractions.Hosting.ElarionCapabilityUse.Host, Handler = \"Clock\"");
        uses.Contains("ImportEndpoint", StringComparison.Ordinal).Should().Be(isHost, "nothing says which host registers a library's class");
        Generated(result, ModuleFile).Should().NotContain("Clock").And.NotContain("ImportEndpoint");
    }

    [Fact]
    public void Spec0155_FR002_AFilterWithShares_UsesTheResourceGrants_OnTheSqlTierOnly() {
        const string source =
            """
            using Elarion.Abstractions.Authorization;
            using Elarion.Sql;

            namespace Sample.Gateway {
                [Elarion.Abstractions.Modules.AppModule("Gateway")]
                public static class GatewayModule { }

                [SqlRecord] public sealed partial record Note { public required string Id { get; init; } }

                public sealed class Entity { public string Id { get; set; } = ""; }

                [ResourceFilter<Note>(ResourceTypeName = "note", Shared = true)] public sealed partial class SharedNotes;

                [ResourceFilter<Note>(ResourceTypeName = "note")] public sealed partial class OwnNotes;

                [ResourceFilter<Entity>(ResourceTypeName = "entity", Shared = true)] public sealed partial class SharedEntities;
            }
            """;

        var uses = Generated(Run(source).Result, ModuleFile);

        uses.Should().Contain("ElarionCapability.ResourceGrants, Module = \"Gateway\", Handler = \"SharedNotes\"");
        uses.Should().NotContain("OwnNotes").And.NotContain("SharedEntities");
    }

    [Fact]
    public void AModuleWithoutAnInjectingType_GetsNoUses() {
        var (result, _) = Run(
            """
            namespace Sample.Plain {
                [Elarion.Abstractions.Modules.AppModule("Plain")]
                public static class PlainModule { }

                public sealed class Service(string name) {
                    public string Name { get; } = name;
                }
            }
            """);

        result.GeneratedTrees.Should().NotContain(static tree => tree.FilePath.EndsWith(".ContractUses.g.cs", StringComparison.Ordinal)
                                                                 || tree.FilePath.EndsWith(HostFile, StringComparison.Ordinal));
    }

    [Fact]
    public void IrrelevantEditReusesPipeline() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(new ContractUseGenerator(), Module, "ContractUses", "ContractUseModules");
    }

    [Fact]
    public void UnrelatedFileEditDoesNotRerunDiscovery() {
        GeneratorCacheAssert.ReusesDiscoveryAfterUnrelatedFileEdit(new ContractUseGenerator(), Module, "ContractUses");
    }

    private static (GeneratorDriverRunResult Result, IReadOnlyList<Diagnostic> Errors) Run(string source, bool isHost = false) {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        Compilation compilation = CSharpCompilation.Create(
            "ContractUseGeneratorTests",
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: ct)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Select(static path => SharedMetadataReferences.FromFile(path))
                .ToArray(),
            new CSharpCompilationOptions(isHost ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));
        if (isHost)
            compilation = compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText("return;", parseOptions, cancellationToken: ct));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [
                new ModuleDefaultServicesGenerator().AsSourceGenerator(), new ModuleServiceRegistrationGenerator().AsSourceGenerator(),
                new ContractUseGenerator().AsSourceGenerator()
            ],
            parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, ct);
        var errors = output.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error).ToList();
        return (driver.GetRunResult(), errors);
    }

    private static string Generated(GeneratorDriverRunResult result, string fileName) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), fileName, StringComparison.Ordinal))
            .GetText()
            .ToString();
    }
}
