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
    public void GenerateServices_UseElarion_EmitsServiceAndModuleMethods() {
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
            """,
            "[assembly: Elarion.Abstractions.UseElarion]");

        var result = Generate(source);
        var moduleRegistrationSource = GetGeneratedSource(result, "BillingServiceExtensions.g.cs");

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
    public void GenerateServices_HostedSingleton_RegistersHostedServiceLookup() {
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
        serviceRegistrationSource.Should().Contain(
            "GetRequiredService<global::Sample.Modules.Billing.Services.IQueueRunner>()");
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

    private static string CreateSource(
        string testSource,
        string assemblyTrigger = "[assembly: Elarion.Abstractions.GenerateModuleServices]") {
        return $$"""
                 {{assemblyTrigger}}

                 namespace Elarion.Abstractions {
                     public enum ServiceScope {
                         Scoped = 0,
                         Singleton = 1,
                         Transient = 2
                     }

                     [System.AttributeUsage(System.AttributeTargets.Assembly)]
                     public sealed class GenerateModuleServicesAttribute : System.Attribute;

                     [System.AttributeUsage(System.AttributeTargets.Assembly)]
                     public sealed class UseElarionAttribute : System.Attribute;

                     [System.AttributeUsage(System.AttributeTargets.Method)]
                     public sealed class GenerateKernelServiceRegistrationAttribute : System.Attribute;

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

    private const string KernelServicesDeclaration =
        """
        namespace Sample.Composition {
            public static partial class KernelServices {
                [Elarion.Abstractions.GenerateKernelServiceRegistration]
                public static partial Microsoft.Extensions.DependencyInjection.IServiceCollection AddKernelServices(
                    this Microsoft.Extensions.DependencyInjection.IServiceCollection services);
            }
        }
        """;

    [Fact]
    public void KernelServices_ServiceOutsideEveryModule_IsRegisteredByTheDeclaredMethod_AndOnlyThere() {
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
            """ + KernelServicesDeclaration);

        var result = Generate(source);
        var kernel = GetGeneratedSource(result, "Sample_Composition_KernelServices_AddKernelServices.KernelServices.g.cs");
        var module = GetGeneratedSource(result, "BillingServiceExtensions.g.cs");

        kernel.Should().Contain("public static partial IServiceCollection AddKernelServices(this IServiceCollection services)");
        kernel.Should().Contain("global::Sample.Shared.SystemClockServiceRegistration.AddSystemClockService(services);");
        kernel.Should().NotContain("InvoiceService", "a module's service is registered by its module, never twice");
        module.Should().Contain("InvoiceServiceServiceRegistration.AddInvoiceServiceService(services);");
        module.Should().NotContain("SystemClock");
        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void KernelServices_RegistrationHonoursScopeContractsAndHostedServices() {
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
            """ + KernelServicesDeclaration);

        var result = Generate(source);
        var kernel = GetGeneratedSource(result, "Sample_Composition_KernelServices_AddKernelServices.KernelServices.g.cs");
        var pinned = GetGeneratedSource(result, "Sample_Shared_PinnedService.g.cs");
        var worker = GetGeneratedSource(result, "Sample_Shared_QueueWorker.g.cs");

        kernel.Should().Contain("global::Sample.Shared.PinnedServiceServiceRegistration.AddPinnedServiceService(services);");
        kernel.Should().Contain("global::Sample.Shared.QueueWorkerServiceRegistration.AddQueueWorkerService(services);");
        pinned.Should().Contain("typeof(global::Sample.Shared.IFirst)");
        pinned.Should().Contain("ServiceLifetime.Transient");
        pinned.Should().NotContain("ISecond");
        worker.Should().Contain("typeof(global::Microsoft.Extensions.Hosting.IHostedService)");
        worker.Should().Contain("GetRequiredService<global::Sample.Shared.IQueueRunner>()");
    }

    [Fact]
    public void KernelServices_ScopedHostedService_ReportsTheServiceDiagnostic_AndIsNotRegistered() {
        var source = CreateSource(
            """
            namespace Sample.Shared {
                [Elarion.Abstractions.Service]
                public sealed class QueueWorker : Microsoft.Extensions.Hosting.BackgroundService {
                    protected override System.Threading.Tasks.Task ExecuteAsync(System.Threading.CancellationToken stoppingToken) =>
                        System.Threading.Tasks.Task.CompletedTask;
                }
            }
            """ + KernelServicesDeclaration);

        var result = Generate(source);
        var kernel = GetGeneratedSource(result, "Sample_Composition_KernelServices_AddKernelServices.KernelServices.g.cs");

        result.Diagnostics.Should().ContainSingle(d => d.Id == "ELSG001");
        kernel.Should().NotContain("QueueWorker");
    }

    [Fact]
    public void KernelServices_WorkWithoutTheAssemblyTrigger() {
        var source = CreateSource(
            """
            namespace Sample.Shared {
                [Elarion.Abstractions.Service]
                public sealed class Clock {
                }
            }
            """ + KernelServicesDeclaration,
            assemblyTrigger: string.Empty);

        var result = Generate(source);
        var kernel = GetGeneratedSource(result, "Sample_Composition_KernelServices_AddKernelServices.KernelServices.g.cs");

        kernel.Should().Contain("global::Sample.Shared.ClockServiceRegistration.AddClockService(services);");
        GetGeneratedSource(result, "Sample_Shared_Clock.g.cs").Should().Contain("typeof(global::Sample.Shared.Clock)");
    }

    [Fact]
    public void KernelServices_NoServices_ImplementsTheMethodEmpty() {
        var result = Generate(CreateSource(KernelServicesDeclaration));
        var kernel = GetGeneratedSource(result, "Sample_Composition_KernelServices_AddKernelServices.KernelServices.g.cs");

        kernel.Should().Contain("return services;");
        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void KernelServices_NoDeclaredMethod_WarnsForEveryServiceOutsideEveryModule() {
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

            namespace Sample.Shared {
                [Elarion.Abstractions.Service]
                public sealed class Clock {
                }
            }
            """);

        var result = Generate(source);

        var warning = result.Diagnostics.Should().ContainSingle(d => d.Id == "ELSG021").Subject;
        warning.Severity.Should().Be(DiagnosticSeverity.Warning);
        warning.GetMessage().Should().Contain("global::Sample.Shared.Clock");
        var line = warning.Location.GetLineSpan().StartLinePosition.Line;
        source.Split('\n')[line].Should().Contain("class Clock", "the warning points at the service's declaration");
    }

    [Fact]
    public void KernelServices_NoTriggerAndNoMethod_ReportNothing() {
        var source = CreateSource(
            """
            namespace Sample.Shared {
                [Elarion.Abstractions.Service]
                public sealed class Clock {
                }
            }
            """,
            assemblyTrigger: string.Empty);

        Generate(source).Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void KernelServices_InvalidMethodShape_ReportsTheShapeError_AndNoUnregisteredWarning() {
        var source = CreateSource(
            """
            namespace Sample.Shared {
                [Elarion.Abstractions.Service]
                public sealed class Clock {
                }
            }

            namespace Sample.Composition {
                public static partial class KernelServices {
                    [Elarion.Abstractions.GenerateKernelServiceRegistration]
                    public static void AddKernelServices(this Microsoft.Extensions.DependencyInjection.IServiceCollection services) {
                    }
                }
            }
            """);

        var result = Generate(source);

        result.Diagnostics.Should().ContainSingle(d => d.Id == "ELSG022" && d.Severity == DiagnosticSeverity.Error);
        result.Diagnostics.Should().NotContain(d => d.Id == "ELSG021");
    }

    [Fact]
    public void KernelServices_SecondMethod_IsAnError_AndImplementedEmpty() {
        var source = CreateSource(
            """
            namespace Sample.Shared {
                [Elarion.Abstractions.Service]
                public sealed class Clock {
                }
            }

            namespace Sample.Composition {
                public static partial class MoreKernelServices {
                    [Elarion.Abstractions.GenerateKernelServiceRegistration]
                    public static partial Microsoft.Extensions.DependencyInjection.IServiceCollection AddMoreKernelServices(
                        this Microsoft.Extensions.DependencyInjection.IServiceCollection services);
                }
            }
            """ + KernelServicesDeclaration);

        var result = Generate(source);
        var first = GetGeneratedSource(result, "Sample_Composition_KernelServices_AddKernelServices.KernelServices.g.cs");
        var second = GetGeneratedSource(
            result,
            "Sample_Composition_MoreKernelServices_AddMoreKernelServices.KernelServices.g.cs");

        result.Diagnostics.Should().ContainSingle(d => d.Id == "ELSG023" && d.Severity == DiagnosticSeverity.Error);
        // The first declaration by file position registers; the source above puts MoreKernelServices first.
        second.Should().Contain("AddClockService(services);");
        first.Should().NotContain("AddClockService");
    }

    [Fact]
    public void KernelServices_IrrelevantEdit_ReusesPipeline() {
        var source = CreateSource(
            """
            namespace Sample.Shared {
                [Elarion.Abstractions.Service]
                public sealed class Clock {
                }
            }
            """ + KernelServicesDeclaration);

        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new ModuleServiceRegistrationGenerator(),
            source,
            "Services",
            "KernelServiceRegistrations",
            "ServicesCombined");
    }

    private static GeneratorDriverRunResult Generate(
        string source,
        bool assertGeneratedOutputCompiles = true) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var syntaxTree = CSharpSyntaxTree.ParseText(source, parseOptions);
        var compilation = CSharpCompilation.Create(
            "ModuleServiceRegistrationGeneratorTests",
            [syntaxTree],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        // CS8795 (partial method lacks an implementation) is expected pre-generation: the generator supplies the
        // implementation part of a [GenerateKernelServiceRegistration] method.
        compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error && diagnostic.Id != "CS8795")
            .Should().BeEmpty();

        // The ConfigureDefaultServices skeleton ships in the same generator assembly and supplies the partial-method
        // declarations the service generator's filler implements, so it must run alongside here.
        var driver = CSharpGeneratorDriver
            .Create(new ModuleServiceRegistrationGenerator(), new ModuleDefaultServicesGenerator())
            .WithUpdatedParseOptions(parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out var outputCompilation,
            out var generatorDiagnostics);
        var result = driver.GetRunResult();

        var nonGeneratorDiagnostics = generatorDiagnostics.Concat(result.Diagnostics)
            .Where(d => d.Severity == DiagnosticSeverity.Error &&
                        d.Id is not "ELSG001" and not "ELSG002" and not "ELSG003" and not "ELSG022" and not "ELSG023");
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
