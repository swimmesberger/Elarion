using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Elarion.Generators;
using Xunit;

namespace Elarion.Tests.Generators;

public sealed class ModuleServiceRegistrationGeneratorTests {
    [Fact]
    public void GenerateServices_ImplicitContracts_EmitsServiceAndModuleMethods() {
        var source = CreateSource(
            """
            namespace Sample.Modules.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static partial class BillingModule {
                }
            }

            namespace Sample.Modules.Billing.Services {
                public interface IInvoiceNumberGenerator {
                }

                [Elarion.Abstractions.Service]
                public sealed class InvoiceNumberGenerator : IInvoiceNumberGenerator {
                }
            }
            """);

        var result = Generate(source);
        var serviceRegistrationSource = GetGeneratedSource(
            result,
            "Sample_Modules_Billing_Services_InvoiceNumberGenerator.g.cs");
        var moduleRegistrationSource = GetGeneratedSource(result, "BillingServiceExtensions.g.cs");

        serviceRegistrationSource.Should().Contain(
            "typeof(global::Sample.Modules.Billing.Services.IInvoiceNumberGenerator)");
        moduleRegistrationSource.Should().Contain("AddBillingServices");
        moduleRegistrationSource.Should().Contain(
            "global::Sample.Modules.Billing.Services.InvoiceNumberGeneratorServiceRegistration.AddInvoiceNumberGeneratorService(services);");
    }

    [Fact]
    public void GenerateServices_ExplicitContract_OverridesImplicitContracts() {
        var source = CreateSource(
            """
            namespace Sample.Modules.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static partial class BillingModule {
                }
            }

            namespace Sample.Modules.Billing.Services {
                public interface IFirst {
                }

                public interface ISecond {
                }

                [Elarion.Abstractions.Service(typeof(IFirst))]
                public sealed class MultiContractService : IFirst, ISecond {
                }
            }
            """);

        var result = Generate(source);
        var serviceRegistrationSource = GetGeneratedSource(
            result,
            "Sample_Modules_Billing_Services_MultiContractService.g.cs");

        serviceRegistrationSource.Should().Contain("typeof(global::Sample.Modules.Billing.Services.IFirst)");
        serviceRegistrationSource.Should().NotContain("ISecond");
    }

    [Fact]
    public void GenerateServices_AsSelf_RegistersTheClass_AndForwardsItsInterfacesToIt() {
        var source = CreateSource(
            """
            namespace Sample.Modules.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static partial class BillingModule {
                }
            }

            namespace Sample.Modules.Billing.Services {
                public interface IApprovalWorkflow {
                }

                [Elarion.Abstractions.Service(AsSelf = true)]
                public sealed class ApprovalWorkflow : IApprovalWorkflow {
                }
            }
            """);

        var result = Generate(source);
        var registration = GetGeneratedSource(result, "Sample_Modules_Billing_Services_ApprovalWorkflow.g.cs");

        // One registration creates the instance (the class); the interface resolves that same instance.
        registration.Should().Contain("""
                                                  typeof(global::Sample.Modules.Billing.Services.ApprovalWorkflow),
                                                  typeof(global::Sample.Modules.Billing.Services.ApprovalWorkflow),
                                      """.Replace("\r\n", "\n"));
        registration.Should().Contain("""
                                                  typeof(global::Sample.Modules.Billing.Services.IApprovalWorkflow),
                                                  sp => sp.GetRequiredService<global::Sample.Modules.Billing.Services.ApprovalWorkflow>(),
                                      """.Replace("\r\n", "\n"));
    }

    [Fact]
    public void AModulesBackgroundService_IsRegisteredAsItself() {
        var source = CreateSource(
            """
            namespace Sample.Modules.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static partial class BillingModule {
                }
            }

            namespace Sample.Modules.Billing.Services {
                public interface IQueueRunner {
                }

                [Elarion.Abstractions.Service(typeof(IQueueRunner), Scope = Elarion.Abstractions.ServiceScope.Singleton)]
                public sealed class QueueWorker : Microsoft.Extensions.Hosting.BackgroundService, IQueueRunner {
                    protected override System.Threading.Tasks.Task ExecuteAsync(System.Threading.CancellationToken stoppingToken) =>
                        System.Threading.Tasks.Task.CompletedTask;
                }
            }
            """);

        var result = Generate(source);
        var serviceRegistrationSource = GetGeneratedSource(
            result,
            "Sample_Modules_Billing_Services_QueueWorker.g.cs");

        serviceRegistrationSource.Should().Contain(
            "typeof(global::Microsoft.Extensions.Hosting.IHostedService)");
        // Spec 0089, FR-006: the host gets the one instance of the service, with nothing wrapped around it.
        serviceRegistrationSource.Should().Contain(
            "sp => (global::Microsoft.Extensions.Hosting.IHostedService)sp.GetRequiredService<global::Sample.Modules.Billing.Services.IQueueRunner>(),");
        serviceRegistrationSource.Should().NotContain("ModuleHostedService");
    }

    [Fact]
    public void GenerateServices_HostedScoped_EmitsScopeDiagnostic() {
        var source = CreateSource(
            """
            namespace Sample.Modules.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static partial class BillingModule {
                }
            }

            namespace Sample.Modules.Billing.Services {
                public interface IQueueRunner {
                }

                [Elarion.Abstractions.Service(typeof(IQueueRunner), Scope = Elarion.Abstractions.ServiceScope.Scoped)]
                public sealed class QueueWorker : Microsoft.Extensions.Hosting.BackgroundService, IQueueRunner {
                    protected override System.Threading.Tasks.Task ExecuteAsync(System.Threading.CancellationToken stoppingToken) =>
                        System.Threading.Tasks.Task.CompletedTask;
                }
            }
            """);

        var result = Generate(source);

        result.Diagnostics.Any(d => d.Id == "ELSG001" && d.Severity == DiagnosticSeverity.Error)
            .Should().BeTrue();
    }

    [Fact]
    public void GenerateServices_InvalidExplicitContract_EmitsContractDiagnostic() {
        var source = CreateSource(
            """
            namespace Sample.Modules.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static partial class BillingModule {
                }
            }

            namespace Sample.Modules.Billing.Services {
                public interface IFoo {
                }

                public interface IBar {
                }

                [Elarion.Abstractions.Service(typeof(IBar))]
                public sealed class ContractMismatchService : IFoo {
                }
            }
            """);

        var result = Generate(source);

        result.Diagnostics.Any(d => d.Id == "ELSG002" && d.Severity == DiagnosticSeverity.Error)
            .Should().BeTrue();
    }

    [Fact]
    public void GenerateServices_NoInterfaces_FallsBackToSelfRegistration() {
        var source = CreateSource(
            """
            namespace Sample.Modules.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static partial class BillingModule {
                }
            }

            namespace Sample.Modules.Billing.Services {
                [Elarion.Abstractions.Service]
                public sealed class PlainUtility {
                }
            }
            """);

        var result = Generate(source);
        var serviceRegistrationSource = GetGeneratedSource(
            result,
            "Sample_Modules_Billing_Services_PlainUtility.g.cs");

        serviceRegistrationSource.Should().Contain(
            "typeof(global::Sample.Modules.Billing.Services.PlainUtility)");
    }

    [Fact]
    public void GenerateServices_PartialDeclarations_DeduplicatesModulesAndServices() {
        var source = CreateSource(
            """
            namespace Sample.Modules.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static partial class BillingModule {
                }

                public static partial class BillingModule {
                }
            }

            namespace Sample.Modules.Billing.Services {
                public interface IInvoiceNumberGenerator {
                }

                [Elarion.Abstractions.Service]
                public sealed partial class InvoiceNumberGenerator : IInvoiceNumberGenerator {
                }

                public sealed partial class InvoiceNumberGenerator {
                }
            }
            """);

        var result = Generate(source);
        var generatedFileCount = result.GeneratedTrees.Count(tree => string.Equals(
            Path.GetFileName(tree.FilePath),
            "Sample_Modules_Billing_Services_InvoiceNumberGenerator.g.cs",
            StringComparison.Ordinal));
        var moduleRegistrationSource = GetGeneratedSource(result, "BillingServiceExtensions.g.cs");

        generatedFileCount.Should().Be(1);
        moduleRegistrationSource.Should().Contain(
            "global::Sample.Modules.Billing.Services.InvoiceNumberGeneratorServiceRegistration.AddInvoiceNumberGeneratorService(services);");
    }

    [Fact]
    public void GenerateServices_GenericImplementation_EmitsUnsupportedDiagnostic() {
        var source = CreateSource(
            """
            namespace Sample.Modules.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static partial class BillingModule {
                }
            }

            namespace Sample.Modules.Billing.Services {
                public interface IRepository<T> {
                }

                [Elarion.Abstractions.Service]
                public sealed class Repository<T> : IRepository<T> {
                }
            }
            """);

        var result = Generate(source, false);

        result.Diagnostics.Any(d => d.Id == "ELSG003" && d.Severity == DiagnosticSeverity.Error)
            .Should().BeTrue();
    }

    [Fact]
    public void GenerateServices_NestedServices_UseUniqueRegistrationIdentifiers() {
        var source = CreateSource(
            """
            namespace Sample.Modules.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static partial class BillingModule {
                }
            }

            namespace Sample.Modules.Billing.Services {
                public interface IWorkerA {
                }

                public interface IWorkerB {
                }

                public static class OuterA {
                    [Elarion.Abstractions.Service]
                    public sealed class Worker : IWorkerA {
                    }
                }

                public static class OuterB {
                    [Elarion.Abstractions.Service]
                    public sealed class Worker : IWorkerB {
                    }
                }
            }
            """);

        var result = Generate(source);
        var moduleRegistrationSource = GetGeneratedSource(result, "BillingServiceExtensions.g.cs");
        var outerARegistrationSource = GetGeneratedSource(
            result,
            "Sample_Modules_Billing_Services_OuterA_Worker.g.cs");
        var outerBRegistrationSource = GetGeneratedSource(
            result,
            "Sample_Modules_Billing_Services_OuterB_Worker.g.cs");

        outerARegistrationSource.Should().Contain("public static class OuterA_WorkerServiceRegistration");
        outerARegistrationSource.Should().Contain("typeof(global::Sample.Modules.Billing.Services.OuterA.Worker)");
        outerBRegistrationSource.Should().Contain("public static class OuterB_WorkerServiceRegistration");
        outerBRegistrationSource.Should().Contain("typeof(global::Sample.Modules.Billing.Services.OuterB.Worker)");
        moduleRegistrationSource.Should().Contain(
            "global::Sample.Modules.Billing.Services.OuterA_WorkerServiceRegistration.AddOuterA_WorkerService(services);");
        moduleRegistrationSource.Should().Contain(
            "global::Sample.Modules.Billing.Services.OuterB_WorkerServiceRegistration.AddOuterB_WorkerService(services);");
    }

    [Fact]
    public void GenerateServices_ServiceSuffixSiblings_KeepUniqueRegistrationIdentifiers() {
        var source = CreateSource(
            """
            namespace Sample.Modules.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static partial class BillingModule {
                }
            }

            namespace Sample.Modules.Billing.Services {
                public interface IFoo {
                }

                public interface IFooService {
                }

                [Elarion.Abstractions.Service]
                public sealed class Foo : IFoo {
                }

                [Elarion.Abstractions.Service]
                public sealed class FooService : IFooService {
                }
            }
            """);

        var result = Generate(source);
        var moduleRegistrationSource = GetGeneratedSource(result, "BillingServiceExtensions.g.cs");

        moduleRegistrationSource.Should().Contain(
            "global::Sample.Modules.Billing.Services.FooServiceRegistration.AddFooService(services);");
        moduleRegistrationSource.Should().Contain(
            "global::Sample.Modules.Billing.Services.FooServiceServiceRegistration.AddFooServiceService(services);");
    }

    [Fact]
    public void GenerateServices_GlobalNamespaceModule_EmitsCompilableRegistration() {
        var source = CreateSource(
            """
            [Elarion.Abstractions.Modules.AppModule("Root")]
            public static partial class RootModule {
            }

            public interface IRootService {
            }

            [Elarion.Abstractions.Service]
            public sealed class RootService : IRootService {
            }
            """);

        var result = Generate(source);
        var serviceRegistrationSource = GetGeneratedSource(result, "RootService.g.cs");
        var moduleRegistrationSource = GetGeneratedSource(result, "RootServiceExtensions.g.cs");

        serviceRegistrationSource.Should().NotContain("namespace ;");
        moduleRegistrationSource.Should().NotContain("namespace ;");
        moduleRegistrationSource.Should().Contain(
            "RootServiceServiceRegistration.AddRootServiceService(services);");
    }

    private static string CreateSource(string testSource) {
        return $$"""
                 namespace Elarion.Abstractions {
                     public enum ServiceScope {
                         Scoped = 0,
                         Singleton = 1,
                         Transient = 2
                     }

                     [System.AttributeUsage(System.AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
                     public sealed class ServiceAttribute : System.Attribute {
                         public ServiceAttribute(params System.Type[] serviceTypes) {
                         }

                         public ServiceScope Scope { get; init; } = ServiceScope.Scoped;
                         public bool AsSelf { get; init; }
                     }
                 }

                 namespace Elarion.Abstractions.Modules {
                     [System.AttributeUsage(System.AttributeTargets.Class)]
                     public sealed class AppModuleAttribute : System.Attribute {
                         public AppModuleAttribute(string name) {
                             Name = name;
                         }

                         public string Name { get; }
                         public string? DependsOn { get; init; }
                     }
                 }

                 {{testSource}}
                 """;
    }

    [Fact]
    public void GenerateModuleServices_IrrelevantEdit_ReusesPipeline() {
        var source = CreateSource(
            """
            namespace Sample.Modules.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static partial class BillingModule {
                }

                [Elarion.Abstractions.Service]
                public sealed class InvoiceService {
                }
            }
            """);

        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new ModuleServiceRegistrationGenerator(),
            source,
            "Services",
            "ServicesCombined");
    }

    // The assembly's services (ADR-0152): every [Service] outside every module is registered by the generated
    // ElarionAssemblyServices.Register, which the composition entry of each referencing host calls. Nothing to declare.
    [Fact]
    public void AssemblyServices_ServiceOutsideEveryModule_IsRegisteredByTheAssembly_AndOnlyThere() {
        var source = CreateSource(
            """
            namespace Sample.Modules.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static partial class BillingModule {
                }
            }

            namespace Sample.Modules.Billing.Services {
                [Elarion.Abstractions.Service]
                public sealed class InvoiceService {
                }
            }

            namespace Sample.Shared {
                public interface IClock {
                }

                [Elarion.Abstractions.Service(Scope = Elarion.Abstractions.ServiceScope.Singleton)]
                internal sealed class SystemClock : IClock {
                }
            }
            """);

        var result = Generate(source);
        var assembly = GetGeneratedSource(result, "ElarionAssemblyServices.g.cs");
        var module = GetGeneratedSource(result, "BillingServiceExtensions.g.cs");

        assembly.Should().Contain("public static void Register(global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)");
        assembly.Should().Contain("global::Sample.Shared.SystemClockServiceRegistration.AddSystemClockService(services);");
        assembly.Should().NotContain("InvoiceService", "a module's service is registered by its module, never twice");
        module.Should().Contain("InvoiceServiceServiceRegistration.AddInvoiceServiceService(services);");
        module.Should().NotContain("SystemClock");
        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void AssemblyServices_AreAnnouncedInTheManifest_InTheRootNamespace() {
        var result = Generate(CreateSource(""), rootNamespace: "Sample.Composition");
        var assembly = GetGeneratedSource(result, "ElarionAssemblyServices.g.cs");

        assembly.Should().Contain(
            "[assembly: global::System.Reflection.AssemblyMetadata(\"Elarion.Manifest.AssemblyServices.v1\", \"global::Sample.Composition.ElarionAssemblyServices\")]");
        assembly.Should().Contain("namespace Sample.Composition;");
        assembly.Should().Contain("AddResiliencePolicies(services);", "the resilience generator fills the hook");
        assembly.Should().Contain("AddCacheTags(services);", "the handler generator fills the hook");
        assembly.Should().Contain("new global::Elarion.Abstractions.Caching.HandlerCacheTags()", "an assembly that caches nothing says so");
    }

    [Fact]
    public void AssemblyServices_RegistrationHonoursScopeContractsAndHostedServices() {
        var source = CreateSource(
            """
            namespace Sample.Shared {
                public interface IFirst {
                }

                public interface ISecond {
                }

                public interface IQueueRunner {
                }

                [Elarion.Abstractions.Service(typeof(IFirst), Scope = Elarion.Abstractions.ServiceScope.Transient)]
                public sealed class PinnedService : IFirst, ISecond {
                }

                [Elarion.Abstractions.Service(typeof(IQueueRunner), Scope = Elarion.Abstractions.ServiceScope.Singleton)]
                public sealed class QueueWorker : Microsoft.Extensions.Hosting.BackgroundService, IQueueRunner {
                    protected override System.Threading.Tasks.Task ExecuteAsync(System.Threading.CancellationToken stoppingToken) =>
                        System.Threading.Tasks.Task.CompletedTask;
                }
            }
            """);

        var result = Generate(source);
        var assembly = GetGeneratedSource(result, "ElarionAssemblyServices.g.cs");
        var pinned = GetGeneratedSource(result, "Sample_Shared_PinnedService.g.cs");
        var worker = GetGeneratedSource(result, "Sample_Shared_QueueWorker.g.cs");

        assembly.Should().Contain("global::Sample.Shared.PinnedServiceServiceRegistration.AddPinnedServiceService(services);");
        assembly.Should().Contain("global::Sample.Shared.QueueWorkerServiceRegistration.AddQueueWorkerService(services);");
        pinned.Should().Contain("typeof(global::Sample.Shared.IFirst)");
        pinned.Should().Contain("ServiceLifetime.Transient");
        pinned.Should().NotContain("ISecond");
        worker.Should().Contain("typeof(global::Microsoft.Extensions.Hosting.IHostedService)");
        worker.Should().Contain("GetRequiredService<global::Sample.Shared.IQueueRunner>()");
    }

    [Fact]
    public void AssemblyServices_ScopedHostedService_ReportsTheServiceDiagnostic_AndIsNotRegistered() {
        var source = CreateSource(
            """
            namespace Sample.Shared {
                [Elarion.Abstractions.Service]
                public sealed class QueueWorker : Microsoft.Extensions.Hosting.BackgroundService {
                    protected override System.Threading.Tasks.Task ExecuteAsync(System.Threading.CancellationToken stoppingToken) =>
                        System.Threading.Tasks.Task.CompletedTask;
                }
            }
            """);

        var result = Generate(source);
        var assembly = GetGeneratedSource(result, "ElarionAssemblyServices.g.cs");

        result.Diagnostics.Should().ContainSingle(d => d.Id == "ELSG001");
        assembly.Should().NotContain("QueueWorker");
    }

    [Fact]
    public void AssemblyServices_NoServices_RegistersOnlyTheHooks() {
        var result = Generate(CreateSource(""));
        var assembly = GetGeneratedSource(result, "ElarionAssemblyServices.g.cs");

        assembly.Should().NotContain("ServiceRegistration.");
        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void GenerationOff_EmitsNothing() {
        var source = CreateSource(
            """
            namespace Sample.Shared {
                [Elarion.Abstractions.Service]
                public sealed class Clock {
                }
            }
            """);

        var result = Generate(source, properties: new Dictionary<string, string> { ["ElarionGeneration"] = "false" });

        result.GeneratedTrees.Should().BeEmpty("ElarionGeneration=false turns every Elarion generator off");
    }

    [Fact]
    public void AssemblyServices_IrrelevantEdit_ReusesPipeline() {
        var source = CreateSource(
            """
            namespace Sample.Shared {
                [Elarion.Abstractions.Service]
                public sealed class Clock {
                }
            }
            """);

        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new ModuleServiceRegistrationGenerator(),
            source,
            "Services",
            "ServicesCombined");
    }

    private static GeneratorDriverRunResult Generate(
        string source,
        bool assertGeneratedOutputCompiles = true,
        string? rootNamespace = null,
        IReadOnlyDictionary<string, string>? properties = null) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var syntaxTree = CSharpSyntaxTree.ParseText(source, parseOptions);
        var compilation = CSharpCompilation.Create(
            "ModuleServiceRegistrationGeneratorTests",
            [syntaxTree],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        // The ConfigureDefaultServices skeleton ships in the same generator assembly and supplies the partial-method
        // declarations the service generator's filler implements, so it must run alongside here.
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new ModuleServiceRegistrationGenerator().AsSourceGenerator(), new ModuleDefaultServicesGenerator().AsSourceGenerator()],
            parseOptions: parseOptions,
            optionsProvider: new RootNamespaceOptions(rootNamespace, properties: properties));
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out var outputCompilation,
            out var generatorDiagnostics);
        var result = driver.GetRunResult();

        var nonGeneratorDiagnostics = generatorDiagnostics.Concat(result.Diagnostics)
            .Where(d => d.Severity == DiagnosticSeverity.Error &&
                        d.Id is not "ELSG001" and not "ELSG002" and not "ELSG003");
        nonGeneratorDiagnostics.Should().BeEmpty();

        if (assertGeneratedOutputCompiles)
            outputCompilation.GetDiagnostics()
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .Should().BeEmpty();

        return result;
    }

    private static string GetGeneratedSource(GeneratorDriverRunResult result, string fileName) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), fileName, StringComparison.Ordinal))
            .GetText()
            .ToString();
    }

    private static IReadOnlyList<MetadataReference> CreateMetadataReferences() {
        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        trustedPlatformAssemblies.Should().NotBeNull();

        return trustedPlatformAssemblies!
            .Split(Path.PathSeparator)
            .Select(path => SharedMetadataReferences.FromFile(path))
            .ToArray();
    }
}
