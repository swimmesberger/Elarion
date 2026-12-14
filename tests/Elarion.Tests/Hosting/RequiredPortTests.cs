using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.Generators;
using Elarion.Hosting;
using Elarion.Tests.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Hosting;

/// <summary>
/// Required ports and extension points (ADR-0153, spec 0026): a required port of a composed module needs exactly one
/// implementation, or the host refuses to start with one sentence per gap; an extension point takes any number of
/// contributions, none included. The generator records the ports of every module and declares them in the host's
/// composition, gated with their module.
/// </summary>
public sealed class RequiredPortTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public interface IWorkerDirectory;

    public interface ITimeEntryRule;

    private sealed class StaffDirectory : IWorkerDirectory;

    private sealed class LdapDirectory : IWorkerDirectory;

    [Fact]
    public void ARequiredPortWithoutAnImplementation_RefusesToBuild_InOneSentence() {
        var builder = Builder();
        Compose(builder, elarion => elarion.RequirePort("TimeTracking", typeof(IWorkerDirectory)));

        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>().WithMessage(
            "The host cannot start:*- Module TimeTracking requires IWorkerDirectory, and no implementation is registered.");
    }

    [Fact]
    public void ARequiredPortWithTwoImplementations_RefusesToBuild_NamingThem() {
        var builder = Builder();
        builder.Services.AddSingleton<IWorkerDirectory, StaffDirectory>();
        builder.Services.AddSingleton<IWorkerDirectory, LdapDirectory>();
        Compose(builder, elarion => elarion.RequirePort("TimeTracking", typeof(IWorkerDirectory)));

        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>().WithMessage(
            "*Module TimeTracking requires exactly one IWorkerDirectory, and 2 implementations are registered: StaffDirectory, LdapDirectory.");
    }

    [Fact]
    public async Task ARequiredPortWithItsImplementation_Starts() {
        var builder = Builder();
        builder.Services.AddSingleton<IWorkerDirectory, StaffDirectory>();
        Compose(builder, elarion => elarion.RequirePort("TimeTracking", typeof(IWorkerDirectory)));

        using var host = builder.Build();
        await host.StartAsync(Ct);

        host.Services.GetRequiredService<IWorkerDirectory>().Should().BeOfType<StaffDirectory>();
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task AnEmptyExtensionPoint_IsNoGap() {
        var builder = Builder();
        Compose(builder, elarion => elarion.DeclareExtensionPoint("TimeTracking", typeof(ITimeEntryRule)));

        using var host = builder.Build();
        await host.StartAsync(Ct);

        host.Services.GetServices<ITimeEntryRule>().Should().BeEmpty();
        await host.StopAsync(Ct);
    }

    [Fact]
    public void EveryGap_IsOneSentence_AndAllAreSaidTogether() {
        var builder = Builder();
        Compose(builder, elarion => {
            elarion.RequirePort("TimeTracking", typeof(IWorkerDirectory));
            elarion.RequirePort("Payroll", typeof(ITimeEntryRule));
        });

        var act = () => builder.Build();

        var message = act.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().Contain("Module TimeTracking requires IWorkerDirectory, and no implementation is registered.");
        message.Should().Contain("Module Payroll requires ITimeEntryRule, and no implementation is registered.");
    }

    private const string Ports =
        """
        [assembly: Elarion.Abstractions.Modules.SwitchableModules("Orders")]

        namespace Sample.Orders {
            [Elarion.Abstractions.Modules.AppModule("Orders")]
            public static partial class OrdersModule;

            [Elarion.Abstractions.Modules.RequiredPort]
            public interface IClock;

            [Elarion.Abstractions.Modules.ExtensionPoint]
            public interface IOrderRule;
        }
        """;

    [Fact]
    public void TheGenerator_RecordsThePortsInTheManifest() {
        var (result, _) = Run(Ports, new PortManifestGenerator());

        var manifest = Generated(result, "ElarionPorts.g.cs");
        manifest.Should().Contain("\"Elarion.Manifest.Port.v1\", \"Orders|R|global::Sample.Orders.IClock\"");
        manifest.Should().Contain("\"Elarion.Manifest.Port.v1\", \"Orders|E|global::Sample.Orders.IOrderRule\"");
    }

    [Fact]
    public void TheBootstrapper_DeclaresThePortsOfAComposedModule_InsideItsGate() {
        var (result, output) = Run(Ports, new AppModuleDiscoveryGenerator(), new ModuleDefaultServicesGenerator(),
            new ModuleServiceRegistrationGenerator());

        var bootstrapper = Generated(result, "ElarionBootstrapper.g.cs");
        var require = bootstrapper.IndexOf(
            "RequirePort(elarion, \"Orders\", typeof(global::Sample.Orders.IClock));", StringComparison.Ordinal);
        require.Should().BePositive();
        bootstrapper.Should().Contain(
            "DeclareExtensionPoint(elarion, \"Orders\", typeof(global::Sample.Orders.IOrderRule));");
        bootstrapper[..require].Should().Contain("\"Orders\"", "a switched-off module requires nothing");
        output.GetDiagnostics(Ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact]
    public void APortInNoModule_IsAnError() {
        var (result, _) = Run(
            """
            namespace Sample.Elsewhere {
                [Elarion.Abstractions.Modules.RequiredPort]
                public interface IClock;
            }
            """, new PortManifestGenerator());

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "ELMOD016")
            .Which.Severity.Should().Be(DiagnosticSeverity.Error);
    }

    [Theory]
    // In a module part: the part's assembly is not the module's, so only the host could require the port.
    [InlineData("[assembly: Elarion.Abstractions.Modules.ModulePart(\"Orders\")]", "internal")]
    // Nested in a private type: not even the module's parts could see it.
    [InlineData("", "private")]
    public void APortThatIsNotPublic_OutsideItsModulesAssembly_IsAnError(string assemblyAttribute, string accessibility) {
        var nested = accessibility == "private";
        var (result, _) = Run(
            $$"""
              {{assemblyAttribute}}

              namespace Sample.Orders {
                  {{(assemblyAttribute.Length == 0 ? "[Elarion.Abstractions.Modules.AppModule(\"Orders\")] public static partial class OrdersModule;" : string.Empty)}}

                  {{(nested ? "internal static class Outer {" : string.Empty)}}
                  [Elarion.Abstractions.Modules.ExtensionPoint]
                  {{accessibility}} interface IOrderRule;
                  {{(nested ? "}" : string.Empty)}}
              }
              """, new PortManifestGenerator());

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "ELMOD017")
            .Which.Severity.Should().Be(DiagnosticSeverity.Error);
    }

    // ADR-0209: an internal port in the assembly of its [AppModule] is the seam its parts implement through
    // InternalsVisibleTo. The host cannot name it, so the module's own registrations declare it, inside its switch.
    [Fact]
    public void AnInternalPortInItsModulesAssembly_IsDeclaredByTheModule_NotByTheManifest() {
        var (result, output) = Run(
            """
            namespace Sample.Orders {
                [Elarion.Abstractions.Modules.AppModule("Orders")]
                public static partial class OrdersModule;

                [Elarion.Abstractions.Modules.RequiredPort]
                internal interface IOrderStore;

                [Elarion.Abstractions.Modules.ExtensionPoint]
                internal interface IOrderRule;
            }
            """, new ModuleDefaultServicesGenerator(), new PortManifestGenerator());

        result.Diagnostics.Should().NotContain(static d => d.Id == "ELMOD017");
        result.GeneratedTrees.Should().NotContain(tree => Path.GetFileName(tree.FilePath) == "ElarionPorts.g.cs",
            "the host cannot name an internal port");
        var ports = Generated(result, "Sample_Orders_OrdersModuleElarionModuleServices.Ports.g.cs");
        ports.Should().Contain("static partial void AddPorts(global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)")
            .And.Contain("new global::Elarion.Hosting.ElarionPort { Module = \"Orders\", Type = typeof(global::Sample.Orders.IOrderRule), IsRequired = false }")
            .And.Contain("new global::Elarion.Hosting.ElarionPort { Module = \"Orders\", Type = typeof(global::Sample.Orders.IOrderStore), IsRequired = true }");
        output.GetDiagnostics(Ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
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
            "RequiredPortTests",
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
