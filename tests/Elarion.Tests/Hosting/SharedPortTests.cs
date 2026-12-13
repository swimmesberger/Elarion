using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Identity;
using Elarion.Generators;
using Elarion.Hosting;
using Elarion.Testing;
using Elarion.Tests.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Hosting;

/// <summary>
/// Shared ports (ADR-0204, spec 0053): a <c>[RequiredPort]</c> no module owns, such as <see cref="IPeopleDirectory"/>,
/// is a required port of every module that injects it. The generator records it in the injecting module's ports, so
/// the host declares it inside the module's gate, the start check names the module, and the composition document
/// lists it.
/// </summary>
public sealed class SharedPortTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string PeopleDirectory = "global::Elarion.Abstractions.Identity.IPeopleDirectory";

    private const string TwoModules =
        """
        [assembly: Elarion.Abstractions.Modules.SwitchableModules("Budgets")]

        namespace Sample.Budgets {
            [Elarion.Abstractions.Modules.AppModule("Budgets")]
            public static partial class BudgetsModule;

            internal sealed class BudgetNames(Elarion.Abstractions.Identity.IPeopleDirectory people);
        }

        namespace Sample.Reports {
            [Elarion.Abstractions.Modules.AppModule("Reports")]
            public static partial class ReportsModule;

            internal sealed class UsageReport(System.Lazy<Elarion.Abstractions.Identity.IPeopleDirectory> people);
        }

        namespace Sample.Orders {
            [Elarion.Abstractions.Modules.AppModule("Orders")]
            public static partial class OrdersModule;

            internal sealed class OrderTotals(System.TimeProvider time);
        }
        """;

    [Fact]
    public void AModuleThatInjectsTheDirectory_RequiresIt_InTheManifest() {
        var (result, _) = Run(TwoModules, new PortManifestGenerator());

        var manifest = Generated(result, "ElarionPorts.g.cs");
        manifest.Should().Contain($"\"Elarion.Manifest.Port.v1\", \"Budgets|R|{PeopleDirectory}\"");
        manifest.Should().Contain($"\"Elarion.Manifest.Port.v1\", \"Reports|R|{PeopleDirectory}\"",
            "a generic argument counts as an injection");
        manifest.Should().NotContain("Orders|", "a module that does not inject it requires nothing");
        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void TheBootstrapper_RequiresTheDirectory_PerModule_InsideItsGate_AndDescribesIt() {
        var (result, output) = Run(TwoModules, new AppModuleDiscoveryGenerator(), new ModuleDefaultServicesGenerator(),
            new ModuleServiceRegistrationGenerator());

        var bootstrapper = Generated(result, "ElarionBootstrapper.g.cs");
        var budgets = bootstrapper.IndexOf(
            $"RequirePort(elarion, \"Budgets\", typeof({PeopleDirectory}));", StringComparison.Ordinal);
        budgets.Should().BePositive();
        bootstrapper[..budgets].Should().Contain("\"Budgets\"", "a switched-off module requires nothing");
        bootstrapper.Should().Contain($"RequirePort(elarion, \"Reports\", typeof({PeopleDirectory}));");
        bootstrapper.Should().NotContain($"RequirePort(elarion, \"Orders\"");
        bootstrapper.Should().Contain($"RequiredPorts = new global::System.Type[] {{ typeof({PeopleDirectory}) }},");
        output.GetDiagnostics(Ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact]
    public void AModulePart_ThatInjectsTheDirectory_RequiresItForItsModule() {
        var (result, _) = Run(
            """
            [assembly: Elarion.Abstractions.Modules.ModulePart("Budgets")]

            namespace Sample.Budgets.Reports {
                internal sealed class BudgetReport(Elarion.Abstractions.Identity.IPeopleDirectory people);
            }
            """, new PortManifestGenerator());

        Generated(result, "ElarionPorts.g.cs").Should()
            .Contain($"\"Elarion.Manifest.Port.v1\", \"Budgets|R|{PeopleDirectory}\"");
    }

    [Fact]
    public void APortTheModuleOwns_StaysItsOwnPort_AndIsNotShared() {
        var (result, _) = Run(
            """
            namespace Sample.Orders {
                [Elarion.Abstractions.Modules.AppModule("Orders")]
                public static partial class OrdersModule;

                [Elarion.Abstractions.Modules.RequiredPort]
                public interface IClock;

                internal sealed class Stamps(IClock clock);
            }
            """, new PortManifestGenerator());

        var manifest = Generated(result, "ElarionPorts.g.cs");
        manifest.Split("Orders|R|global::Sample.Orders.IClock").Should().HaveCount(2, "the port is recorded once");
    }

    [Fact]
    public void TheManifest_IsReused_AfterAnIrrelevantEdit() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(new PortManifestGenerator(), TwoModules, "ModuleSharedPorts");
    }

    [Fact]
    public void AHostWithoutADirectory_RefusesToStart_NamingEachModule() {
        var builder = Builder();
        Compose(builder, elarion => {
            elarion.RequirePort("Budgets", typeof(IPeopleDirectory));
            elarion.RequirePort("Reports", typeof(IPeopleDirectory));
        });

        var act = () => builder.Build();

        var message = act.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().Contain("Module Budgets requires IPeopleDirectory, and no implementation is registered.");
        message.Should().Contain("Module Reports requires IPeopleDirectory, and no implementation is registered.");
    }

    [Fact]
    public void AHostWithTwoDirectories_RefusesToStart_NamingThem() {
        var builder = Builder();
        builder.Services.AddSingleton<IPeopleDirectory>(new InMemoryPeopleDirectory());
        builder.Services.AddScoped<IPeopleDirectory, InMemoryPeopleDirectory>();
        Compose(builder, elarion => elarion.RequirePort("Budgets", typeof(IPeopleDirectory)));

        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>().WithMessage(
            "*Module Budgets requires exactly one IPeopleDirectory, and 2 implementations are registered: InMemoryPeopleDirectory, InMemoryPeopleDirectory.");
    }

    [Fact]
    public async Task AHostWithADirectory_Starts_AndTheModuleGetsIt() {
        var builder = Builder();
        var people = new InMemoryPeopleDirectory().AddPerson("jane", "Jane Doe");
        builder.Services.AddSingleton<IPeopleDirectory>(people);
        Compose(builder, elarion => elarion.RequirePort("Budgets", typeof(IPeopleDirectory)));

        using var host = builder.Build();
        await host.StartAsync(Ct);

        (await host.Services.GetRequiredService<IPeopleDirectory>().FindPersonAsync("jane", Ct))!.Name
            .Should().Be("Jane Doe");
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task AHostWhoseModulesDoNotInjectIt_StartsWithoutADirectory() {
        var builder = Builder();
        Compose(builder, static _ => { });

        using var host = builder.Build();
        await host.StartAsync(Ct);

        host.Services.GetService<IPeopleDirectory>().Should().BeNull("Elarion registers no directory by default");
        await host.StopAsync(Ct);
    }

    private static HostApplicationBuilder Builder() {
        return Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings {
            EnvironmentName = Environments.Production
        });
    }

    private static void Compose(IHostApplicationBuilder builder, Action<IElarionBuilder> compose) {
        ElarionComposition.Compose(builder, static elarion => elarion.UseInMemory(), compose, static (services, validate) =>
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
    }

    private static (GeneratorDriverRunResult Result, Compilation Output) Run(
        string source, params IIncrementalGenerator[] generators) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "SharedPortTests",
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: Ct)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(static path => SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators.Select(static generator => generator.AsSourceGenerator()),
            parseOptions: parseOptions,
            optionsProvider: new RootNamespaceOptions("Sample", bootstrapperHost: true));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, Ct);
        return (driver.GetRunResult(), output);
    }

    private static string Generated(GeneratorDriverRunResult result, string fileName) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), fileName, StringComparison.Ordinal))
            .GetText(Ct)
            .ToString();
    }
}
