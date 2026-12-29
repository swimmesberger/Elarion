using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// Opt-in modules (ADR-0317, spec 0165, FR-001 to FR-006): a referenced module its author declares with
/// <c>OptIn = true</c> is in the application only when the host names it in <c>[assembly: OptInModules]</c>.
/// </summary>
public sealed partial class ModuleModelGeneratorTests {
    // A battery: a package that does its work without its module, which operates it.
    private const string BatteryModule =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Modules;

        namespace Acme.Battery.Operations {
            [AppModule("Battery", OptIn = true)]
            [PermissionSet("read", "Look at it", Description = "Looks.", Permissions = ["battery.list"])]
            public static partial class BatteryModule {
                public static void ConfigureServices(
                    Microsoft.Extensions.DependencyInjection.IServiceCollection services,
                    Microsoft.Extensions.Configuration.IConfiguration configuration) { }
            }

            [RequiredPort]
            public interface ICharger { }

            public interface IGauge { }

            [Operation("battery.list")]
            public sealed class ListBattery : IHandler<ListBattery.Query, Result<ListBattery.Response>> {
                public sealed record Query;
                public sealed record Response(string Level);
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response("full"));
            }
        }
        """;

    private const string BatteryPart =
        """
        [assembly: Elarion.Abstractions.Modules.ModulePart("Battery")]

        namespace Acme.Battery.Excel {
            [Elarion.Abstractions.Service]
            internal sealed class BatterySheet { }
        }
        """;

    private static string OptIn(params string[] names) {
        return "[assembly: Elarion.Abstractions.Modules.OptInModules("
               + string.Join(", ", names.Select(static name => "\"" + name + "\"")) + ")]";
    }

    [Fact]
    public void Spec0165_FR002_AnOptInModuleTheHostDoesNotName_ContributesNothing() {
        var battery = Image(BatteryModule, "Acme.Battery");
        var part = Image(BatteryPart, "Acme.Battery.Excel");

        var run = RunBootstrapper(Host(), battery, part);

        run.Diagnostics.Should().NotContain(d => d.Severity >= DiagnosticSeverity.Warning);
        run.Source.Should().NotContain("BatteryModule").And.NotContain("battery.list").And.NotContain("ListBattery")
            .And.NotContain("ICharger").And.NotContain("BatteryModulePart");
        run.Source.Should().Contain("return global::System.Array.Empty<string>();");
        run.AssertCompiles();
    }

    [Fact]
    public void Spec0165_FR001_AnOptInModuleTheHostNames_IsComposedLikeAnyOther() {
        var battery = Image(BatteryModule, "Acme.Battery");
        var part = Image(BatteryPart, "Acme.Battery.Excel");

        var run = RunBootstrapper(Host("Battery") + "\n" + OptIn("Battery"), battery, part);

        run.Diagnostics.Should().NotContain(d => d.Severity >= DiagnosticSeverity.Warning);
        run.Source.Should().Contain("return new string[] { \"Battery\" };")
            .And.Contain("battery.list")
            .And.Contain("BatteryModulePartElarionModuleServices.ConfigureDefaultServices(services);")
            .And.Contain("RequirePort(elarion, \"Battery\", typeof(global::Acme.Battery.Operations.ICharger));")
            .And.Contain("Name = \"Battery\", IsSwitchable = true", "opting in and switching off are two questions")
            .And.Contain("IsOptIn = true", "a host that lacks what the module needs is told that it may leave the module out")
            .And.NotContain("AvailableModules");
        run.AssertCompiles();
    }

    [Fact]
    public void Spec0165_FR003_ANameNoReferencedOptInModuleHas_FailsTheBuild_AndListsThoseThatExist() {
        var battery = Image(BatteryModule, "Acme.Battery");
        var tax = Image(TaxModule, "Acme.Tax");

        var misspelt = RunBootstrapper(OptIn("Batery"), battery).Diagnostics.Single(static d => d.Id == "ELMOD036");
        misspelt.Severity.Should().Be(DiagnosticSeverity.Error);
        misspelt.GetMessage().Should().Contain("'Batery'").And.Contain("'Battery'");

        RunBootstrapper(OptIn("Tax"), tax).Diagnostics.Single(static d => d.Id == "ELMOD036")
            .GetMessage().Should().Contain("composes without being named");
    }

    [Fact]
    public void Spec0165_FR004_AModuleThatDependsOnAnOptInModuleTheHostDoesNotName_FailsTheBuild_WithTheNameToAdd() {
        var battery = Image(BatteryModule, "Acme.Battery");
        var gauges = Image(
            """
            namespace Acme.Gauges {
                [Elarion.Abstractions.Modules.AppModule("Gauges")]
                public static partial class GaugesModule { }

                [Elarion.Abstractions.Service]
                internal sealed class Panel(Acme.Battery.Operations.IGauge gauge) {
                    public object Gauge => gauge;
                }
            }
            """, "Acme.Gauges", battery);

        var missing = RunBootstrapper(Host(), battery, gauges).Diagnostics.Single(static d => d.Id == "ELMOD012");
        missing.GetMessage().Should().Contain("""name it in [assembly: OptInModules("Battery")]""");

        RunBootstrapper(OptIn("Battery"), battery, gauges).Diagnostics
            .Should().NotContain(static d => d.Id == "ELMOD012");
    }

    [Fact]
    public void Spec0165_FR002_AnApplicationsOwnModule_MayHaveTheNameOfAnOptInModuleItDoesNotName() {
        var battery = Image(BatteryModule, "Acme.Battery");
        const string own =
            """
            namespace Host.Battery {
                [Elarion.Abstractions.Modules.AppModule("Battery")]
                public static partial class OwnBatteryModule { }
            }
            """;

        var run = RunBootstrapper(Host() + own, battery);

        run.Diagnostics.Should().NotContain(d => d.Severity >= DiagnosticSeverity.Warning);
        run.Source.Should().Contain("return new string[] { \"Battery\" };").And.NotContain("battery.list")
            .And.NotContain("ICharger");
        var described = Slice(run.Source, "new global::Elarion.Hosting.ElarionComposedModule\n");
        described.Should().Contain("Name = \"Host\"", "the module is the application's").And.NotContain("Acme.Battery")
            .And.NotContain("IsOptIn");

        // Naming it composes both, which is the collision it is for any two modules.
        RunBootstrapper(OptIn("Battery") + own, battery).Diagnostics.Should().Contain(static d => d.Id == "ELMOD006");
    }

    [Fact]
    public void Spec0165_FR006_TheDescriptionOfTheComposition_ListsTheModulesTheHostCouldName() {
        var battery = Image(BatteryModule, "Acme.Battery");

        var run = RunBootstrapper(Host(), battery);

        run.Source.Should().Contain("AvailableModules = new global::Elarion.Hosting.ElarionAvailableModule[]")
            .And.Contain("new global::Elarion.Hosting.ElarionAvailableModule { Name = \"Battery\", "
                         + "Assembly = new global::Elarion.Hosting.ElarionComposedAssembly { Name = \"Acme.Battery\"");
    }

    [Fact]
    public void Spec0165_FR005_AnOptInModuleWithASchema_FailsItsOwnBuild() {
        ManifestDiagnostics(
                "namespace Acme { [Elarion.Abstractions.Modules.AppModule(\"Battery\", OptIn = true, Schema = \"battery\")] "
                + "public static class BatteryModule { } }", "Acme.Battery")
            .Single(static d => d.Id == "ELMOD037").GetMessage()
            .Should().Contain("'Battery'").And.Contain("'battery'").And.Contain("migration stream");
    }

    [Fact]
    public void AModuleOfTheApplicationsOwnAssembly_CannotBeOptIn() {
        RunBootstrapper(
                """
                namespace Host.Battery {
                    [Elarion.Abstractions.Modules.AppModule("Battery", OptIn = true)]
                    public static partial class BatteryModule { }
                }
                """)
            .Diagnostics.Single(static d => d.Id == "ELMOD037").Severity.Should().Be(DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Spec0165_FR002_ThePermissionSetsOfTheHost_AreThoseOfTheModulesItComposes(bool named) {
        var battery = Image(BatteryModule, "Acme.Battery");
        var source = named ? OptIn("Battery") : "public static class Program { }";

        var host = PermissionStatics(source, RootNamespaceOptions.Host, battery);
        host.Contains("battery:read", StringComparison.Ordinal).Should().Be(named);
        host.Contains("battery.list", StringComparison.Ordinal).Should().Be(named);

        // A library composes nothing, so it sees what it references.
        PermissionStatics(source, null, battery).Should().Contain("battery:read");
    }

    private static string PermissionStatics(
        string source, Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptionsProvider? options, MetadataReference reference) {
        var compilation = CSharpCompilation.Create(
            "Host",
            [CSharpSyntaxTree.ParseText(source, ParseOptions, cancellationToken: TestContext.Current.CancellationToken)],
            CreateMetadataReferences().Append(reference),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = CSharpGeneratorDriver.Create(
            [new PermissionCatalogGenerator().AsSourceGenerator()], parseOptions: ParseOptions, optionsProvider: options);
        return string.Join("\n", driver.RunGenerators(compilation, TestContext.Current.CancellationToken).GetRunResult()
            .GeneratedTrees.Select(static tree => tree.ToString()));
    }
}
