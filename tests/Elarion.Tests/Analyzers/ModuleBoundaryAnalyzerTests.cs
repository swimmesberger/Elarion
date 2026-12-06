using System.Collections.Immutable;
using System.Globalization;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Analyzers;

public sealed class ModuleBoundaryAnalyzerTests {
    [Fact]
    public async Task InjectingForeignInternalService_IsReported() {
        const string source =
            """
            namespace App.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static class BillingModule { }

                [Elarion.Abstractions.Service]
                public sealed class BillingService { }
            }

            namespace App.Orders {
                [Elarion.Abstractions.Modules.AppModule("Orders")]
                public static class OrdersModule { }

                [Elarion.Abstractions.Service]
                public sealed class OrdersService {
                    public OrdersService(App.Billing.BillingService billing) { }
                }
            }
            """;

        var diagnostics = await AnalyzeAsync(source);

        diagnostics.Should().ContainSingle(d => d.Id == "ELMOD002");
    }

    [Fact]
    public async Task ReferencingAlwaysOnModuleInternal_IsStillReported() {
        // A foundation module the host keeps always on gets no exemption: whether a module is switchable is the
        // host's decision, and the analyzer reads only membership. Knowing what a module exports is valuable, so
        // even a foundation module publishes a [ModuleContract] (or a platform port outside every module).
        const string source =
            """
            namespace App.Core {
                [Elarion.Abstractions.Modules.AppModule("Core")]
                public static class CoreModule { }

                [Elarion.Abstractions.Service]
                public sealed class CoreService { }
            }

            namespace App.Orders {
                [Elarion.Abstractions.Modules.AppModule("Orders")]
                public static class OrdersModule { }

                [Elarion.Abstractions.Service]
                public sealed class OrdersService {
                    public OrdersService(App.Core.CoreService core) { }
                }
            }
            """;

        var diagnostics = await AnalyzeAsync(source);

        diagnostics.Should().Contain(d => d.Id == "ELMOD002");
    }

    [Fact]
    public async Task InjectingForeignModuleContract_IsAllowed() {
        const string source =
            """
            namespace App.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static class BillingModule { }

                [Elarion.Abstractions.Modules.ModuleContract]
                public interface IBillingApi { }
            }

            namespace App.Orders {
                [Elarion.Abstractions.Modules.AppModule("Orders")]
                public static class OrdersModule { }

                [Elarion.Abstractions.Service]
                public sealed class OrdersService {
                    public OrdersService(App.Billing.IBillingApi billing) { }
                }
            }
            """;

        var diagnostics = await AnalyzeAsync(source);

        diagnostics.Should().NotContain(d => d.Id == "ELMOD002");
    }

    [Fact]
    public async Task SameModuleReference_IsAllowed() {
        const string source =
            """
            namespace App.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static class BillingModule { }

                [Elarion.Abstractions.Service]
                public sealed class BillingRepository { }

                [Elarion.Abstractions.Service]
                public sealed class BillingService {
                    public BillingService(BillingRepository repository) { }
                }
            }

            namespace App.Orders {
                [Elarion.Abstractions.Modules.AppModule("Orders")]
                public static class OrdersModule { }
            }
            """;

        var diagnostics = await AnalyzeAsync(source);

        diagnostics.Should().NotContain(d => d.Id == "ELMOD002");
    }

    [Fact]
    public async Task ReferencingForeignModuleLocalEntity_IsReported() {
        // An entity placed *inside* a module's namespace is owned by that module (the way a mini bounded
        // context earns data ownership), so referencing it from another module trips ELMOD002. Contrast
        // ReferencingSharedKernelEntity_IsNotGated, where the entity lives outside every module.
        const string source =
            """
            namespace App.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static class BillingModule { }

                public sealed class Invoice { }
            }

            namespace App.Orders {
                [Elarion.Abstractions.Modules.AppModule("Orders")]
                public static class OrdersModule { }

                [Elarion.Abstractions.Service]
                public sealed class OrdersService {
                    public OrdersService(App.Billing.Invoice invoice) { }
                }
            }
            """;

        var diagnostics = await AnalyzeAsync(source);

        diagnostics.Should().Contain(d => d.Id == "ELMOD002");
    }

    [Fact]
    public async Task ReferencingSharedKernelEntity_IsNotGated() {
        // The rule is location-based: an entity outside every [AppModule] (the shared kernel, e.g.
        // App.Persistence) is shared data and freely referenceable from any module.
        const string source =
            """
            namespace App.Persistence {
                public sealed class Customer { }
            }

            namespace App.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static class BillingModule { }
            }

            namespace App.Orders {
                [Elarion.Abstractions.Modules.AppModule("Orders")]
                public static class OrdersModule { }

                [Elarion.Abstractions.Service]
                public sealed class OrdersService {
                    public OrdersService(App.Persistence.Customer customer) { }
                }
            }
            """;

        var diagnostics = await AnalyzeAsync(source);

        diagnostics.Should().NotContain(d => d.Id == "ELMOD002");
    }

    [Fact]
    public async Task InjectingForeignEntityConfiguration_IsReported() {
        // The configuration class itself is module-internal infrastructure.
        const string source =
            """
            namespace Elarion.EntityFrameworkCore {
                [System.AttributeUsage(System.AttributeTargets.Class)]
                public sealed class EntityConfigurationAttribute : System.Attribute {
                    public EntityConfigurationAttribute(params string[] scopes) { }
                }
            }

            namespace App.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static class BillingModule { }

                public sealed class Invoice { }

                [Elarion.EntityFrameworkCore.EntityConfiguration]
                public sealed class InvoiceConfiguration
                    : Microsoft.EntityFrameworkCore.IEntityTypeConfiguration<Invoice> {
                    public void Configure(
                        Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<Invoice> builder) { }
                }
            }

            namespace App.Orders {
                [Elarion.Abstractions.Modules.AppModule("Orders")]
                public static class OrdersModule { }

                [Elarion.Abstractions.Service]
                public sealed class OrdersService {
                    public OrdersService(App.Billing.InvoiceConfiguration configuration) { }
                }
            }
            """;

        var diagnostics = await AnalyzeAsync(source);

        diagnostics.Should().Contain(d => d.Id == "ELMOD002");
    }

    [Fact]
    public async Task ReferencingForeignModuleLocalPlainType_IsReported() {
        // A plain type owned by another module is module-internal too — sharing it means moving it out of
        // the module (to the shared kernel) or publishing a [ModuleContract], not depending on it directly.
        const string source =
            """
            namespace App.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static class BillingModule { }

                public sealed record Money(decimal Amount);
            }

            namespace App.Orders {
                [Elarion.Abstractions.Modules.AppModule("Orders")]
                public static class OrdersModule { }

                [Elarion.Abstractions.Service]
                public sealed class OrdersService {
                    public OrdersService(App.Billing.Money price) { }
                }
            }
            """;

        var diagnostics = await AnalyzeAsync(source);

        diagnostics.Should().Contain(d => d.Id == "ELMOD002");
    }

    [Fact]
    public async Task ReferencingSharedKernelPlainType_IsNotGated() {
        // A platform-capability port (or any value type) outside every module is shareable by location —
        // this is the adapter/port pattern's home, distinct from a [ModuleContract].
        const string source =
            """
            namespace App.Abstractions {
                public interface IClock { }
            }

            namespace App.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static class BillingModule { }
            }

            namespace App.Orders {
                [Elarion.Abstractions.Modules.AppModule("Orders")]
                public static class OrdersModule { }

                [Elarion.Abstractions.Service]
                public sealed class OrdersService {
                    public OrdersService(App.Abstractions.IClock clock) { }
                }
            }
            """;

        var diagnostics = await AnalyzeAsync(source);

        diagnostics.Should().NotContain(d => d.Id == "ELMOD002");
    }

    private const string BillingContractSource =
        """
        [assembly: Elarion.Abstractions.Modules.ModuleContracts("Billing")]

        namespace Acme.Billing.Contract {
            public interface IBillingApi { }
        }
        """;

    [Fact]
    public async Task InjectingATypeOfAnotherModulesContractAssembly_IsAllowed() {
        // Across assemblies the [assembly: ModuleContracts] assembly is the export: every public type there is a
        // contract, with or without [ModuleContract].
        var contract = CompileToImage(BillingContractSource, "Acme.Billing.Contract");
        const string source =
            """
            namespace Acme.Orders {
                [Elarion.Abstractions.Modules.AppModule("Orders")]
                public static class OrdersModule { }

                internal sealed class OrdersService(Acme.Billing.Contract.IBillingApi billing) {
                    public Acme.Billing.Contract.IBillingApi Billing { get; } = billing;
                }
            }
            """;

        var diagnostics = await AnalyzeAsync(source, contract);

        diagnostics.Should().NotContain(d => d.Id == "ELMOD002" || d.Id == "ELMOD011");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InjectingATypeOfAnotherModulesImplementationAssembly_IsReported(bool asPart) {
        // The implementation assembly is not an export: its module is known either from the assembly attribute of a
        // part, or from the Elarion manifest of the assembly that declares the [AppModule].
        var implementation = asPart
            ? CompileToImage(
                """
                [assembly: Elarion.Abstractions.Modules.ModulePart("Billing")]

                namespace Acme.Billing.Excel {
                    public sealed class InvoiceSheet { }
                }
                """,
                "Acme.Billing.Excel")
            : CompileToImage(
                """
                namespace Acme.Billing.Excel {
                    [Elarion.Abstractions.Modules.AppModule("Billing")]
                    public static class BillingModule { }

                    public sealed class InvoiceSheet { }
                }
                """,
                "Acme.Billing",
                withManifest: true);
        const string source =
            """
            namespace Acme.Orders {
                [Elarion.Abstractions.Modules.AppModule("Orders")]
                public static class OrdersModule { }

                internal sealed class OrdersService(Acme.Billing.Excel.InvoiceSheet sheet) {
                    public Acme.Billing.Excel.InvoiceSheet Sheet { get; } = sheet;
                }
            }
            """;

        var diagnostics = await AnalyzeAsync(source, implementation);

        var reported = diagnostics.Where(d => d.Id == "ELMOD002").ToArray();
        reported.Should().NotBeEmpty();
        reported[0].GetMessage(CultureInfo.InvariantCulture).Should().Contain("'InvoiceSheet' belongs to module 'Billing'")
            .And.Contain("module 'Orders'");
    }

    [Fact]
    public async Task APublicTypeInTheImplementationAssemblyOfAModuleWithAContractAssembly_IsReported() {
        var contract = CompileToImage(BillingContractSource, "Acme.Billing.Contract");
        const string source =
            """
            namespace Acme.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static class BillingModule { }

                public sealed class InvoiceNumbers { }

                internal sealed class BillingApi : Acme.Billing.Contract.IBillingApi { }

                public static class Outer {
                    public sealed class Nested { }
                }
            }
            """;

        var diagnostics = await AnalyzeAsync(source, contract);

        // The module class stays public (the host's bootstrapper calls it); a nested type is reported through its
        // container only.
        diagnostics.Where(d => d.Id == "ELMOD011")
            .Select(d => d.GetMessage(CultureInfo.InvariantCulture))
            .Should().HaveCount(2)
            .And.Contain(m => m.Contains("'InvoiceNumbers'", StringComparison.Ordinal)
                              && m.Contains("module 'Billing'", StringComparison.Ordinal))
            .And.Contain(m => m.Contains("'Outer'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task APublicTypeInAModulePart_IsReported() {
        const string source =
            """
            [assembly: Elarion.Abstractions.Modules.ModulePart("Billing")]

            namespace Acme.Billing.Excel {
                public sealed class InvoiceSheet { }

                internal sealed class InvoiceExporter { }
            }
            """;

        var diagnostics = await AnalyzeAsync(source);

        diagnostics.Should().ContainSingle(d => d.Id == "ELMOD011")
            .Which.GetMessage(CultureInfo.InvariantCulture).Should().Contain("'InvoiceSheet'");
    }

    [Fact]
    public async Task APublicTypeOfAModuleWithoutAContractAssembly_IsNotReported() {
        // A module in one assembly keeps the in-assembly rule ([ModuleContract] and ELMOD002), so the one-project
        // layout stays as convenient as before: its handlers and request types stay public for the host.
        const string source =
            """
            namespace Acme.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static class BillingModule { }

                public sealed class InvoiceNumbers { }
            }
            """;

        var diagnostics = await AnalyzeAsync(source);

        diagnostics.Should().NotContain(d => d.Id == "ELMOD011");
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(
        string source, params MetadataReference[] references) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var syntaxTree = CSharpSyntaxTree.ParseText(source, parseOptions);
        var compilation = CSharpCompilation.Create(
            "ModuleBoundaryAnalyzerTests",
            [syntaxTree],
            CreateMetadataReferences().Concat(references),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        var withAnalyzers = compilation.WithAnalyzers(
            ImmutableArray.Create<DiagnosticAnalyzer>(new ModuleBoundaryAnalyzer()));
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }

    // Compiles another assembly of the application; withManifest runs the manifest generator, as the build of an
    // assembly that declares an [AppModule] does.
    private static MetadataReference CompileToImage(string source, string assemblyName, bool withManifest = false) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        Compilation compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        if (withManifest)
            CSharpGeneratorDriver.Create([new ElarionManifestGenerator().AsSourceGenerator()], parseOptions: parseOptions)
                .RunGeneratorsAndUpdateCompilation(compilation, out compilation, out _);

        using var stream = new MemoryStream();
        compilation.Emit(stream).Success.Should().BeTrue();
        return MetadataReference.CreateFromImage(stream.ToArray());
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
