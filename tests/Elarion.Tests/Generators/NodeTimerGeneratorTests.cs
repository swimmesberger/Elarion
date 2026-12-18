using System.Globalization;
using AwesomeAssertions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Scheduling;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// <c>[NodeTimer]</c> (spec 0069, FR-025, FR-028, FR-029, FR-035, FR-036): a method with the attribute gets a descriptor
/// with a direct call in its module's registration, behind the module's switch, and a method the timer service could not
/// call or a value it could not read is <c>ELJOB011</c>, pointing to <c>[Schedule]</c> for a cron expression.
/// </summary>
public sealed class NodeTimerGeneratorTests {
    private const string Preamble =
        """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions.Modules;
        using Elarion.Abstractions.Scheduling;

        #nullable enable
        namespace Sample.Catalog {
            [AppModule("Catalog")]
            public static class CatalogModule { }

        """;

    [Fact]
    public void Spec0069_FR025_ATimer_IsRegisteredWithItsModule_WithADirectCallAndItsValuesAsWritten() {
        var result = Run(Service(
            """
            [NodeTimer("5m", InitialDelay = "${Catalog:Delay:-30s}", Enabled = "${Catalog:Refresh:-true}")]
            public ValueTask RefreshAsync(CancellationToken ct) => ValueTask.CompletedTask;

            [NodeTimer("00:01:00")]
            public Task WarmAsync() => Task.CompletedTask;
            """));

        var registration = File(result, "CatalogNodeTimerExtensions.g.cs");
        registration.Should().Contain("public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection AddCatalogNodeTimers(")
            .And.Contain("services.TryAddScoped<global::Sample.Catalog.PriceCache>();")
            .And.Contain("Name = \"Sample.Catalog.PriceCache.RefreshAsync\",")
            .And.Contain("DeclaringType = typeof(global::Sample.Catalog.PriceCache),")
            .And.Contain("Interval = \"5m\",")
            .And.Contain("InitialDelay = \"${Catalog:Delay:-30s}\",")
            .And.Contain("Enabled = \"${Catalog:Refresh:-true}\",")
            .And.Contain("InvokeAsync = static (provider, ct) => provider.GetRequiredService<global::Sample.Catalog.PriceCache>().RefreshAsync(ct),")
            .And.Contain("Name = \"Sample.Catalog.PriceCache.WarmAsync\",")
            .And.Contain("InitialDelay = null,")
            .And.Contain("InvokeAsync = static (provider, ct) => new global::System.Threading.Tasks.ValueTask(provider.GetRequiredService<global::Sample.Catalog.PriceCache>().WarmAsync()),")
            .And.NotContain("System.Reflection")
            .And.NotContain("IHostedService");
        registration.IndexOf("RefreshAsync", StringComparison.Ordinal)
            .Should().BeLessThan(registration.IndexOf("WarmAsync", StringComparison.Ordinal), "timers are emitted by name");

        // Module content: called from the module's default services, which the composition calls only for a module that
        // is switched on.
        Generated(result).Should().Contain(
                "static partial void AddNodeTimers(global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)")
            .And.Contain("global::Sample.Catalog.CatalogNodeTimerExtensions.AddCatalogNodeTimers(services);")
            .And.Contain("        AddNodeTimers(services);");
    }

    [Fact]
    public void Spec0069_FR025_AStaticMethod_IsCalledOnItsType() {
        var result = Run(Preamble +
                         """
                             public static class Warmers {
                                 [NodeTimer("1h")]
                                 public static ValueTask WarmAsync(CancellationToken ct) => ValueTask.CompletedTask;
                             }
                         }
                         """);

        File(result, "CatalogNodeTimerExtensions.g.cs")
            .Should().Contain("InvokeAsync = static (provider, ct) => global::Sample.Catalog.Warmers.WarmAsync(ct),")
            .And.NotContain("TryAddScoped");
    }

    [Theory]
    [InlineData("public void Refresh() { }", "it returns 'void'; a node timer returns Task or ValueTask")]
    [InlineData("public Task<int> RefreshAsync() => Task.FromResult(1);", "Task<int>'; a node timer returns Task or ValueTask")]
    [InlineData("public ValueTask RefreshAsync(int count) => default;", "it takes 'int'; a node timer takes nothing or a CancellationToken")]
    [InlineData("public ValueTask RefreshAsync(CancellationToken ct, CancellationToken other) => default;", "takes nothing or a CancellationToken")]
    [InlineData("public ValueTask RefreshAsync<T>() => default;", "it is generic")]
    [InlineData("private ValueTask RefreshAsync() => default;", "private or protected")]
    public void Spec0069_FR029_AMethodTheTimerCannotCall_IsReported_SayingWhy(string method, string reason) {
        var result = Run(Service($"[NodeTimer(\"5m\")]\n{method}"), expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELJOB011");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture)
            .Should().Contain("Sample.Catalog.PriceCache.Refresh").And.Contain(reason);
        result.GeneratedTrees.Should().NotContain(static tree => tree.FilePath.EndsWith("CatalogNodeTimerExtensions.g.cs"));
    }

    [Fact]
    public void Spec0069_FR029_AMethodOfAGenericType_IsReported() {
        var result = Run(Preamble +
                         """
                             public sealed class Cache<T> {
                                 [NodeTimer("5m")]
                                 public ValueTask RefreshAsync() => default;
                             }
                         }
                         """, expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.GetMessage(CultureInfo.InvariantCulture)
            .Should().Contain("its type is generic");
    }

    [Theory]
    [InlineData("\"soon\"", "the interval 'soon' cannot be read")]
    [InlineData("\"0s\"", "the interval '0s' is not greater than zero")]
    [InlineData("\"-5m\"", "is not greater than zero")]
    [InlineData("\"\"", "declares no interval")]
    [InlineData("\"5m\", InitialDelay = \"later\"", "InitialDelay 'later' cannot be read")]
    [InlineData("\"5m\", InitialDelay = \"-1s\"", "InitialDelay '-1s' is negative")]
    [InlineData("\"5m\", Enabled = \"yes\"", "Enabled 'yes' is neither true nor false")]
    public void Spec0069_FR029_AValueThatCannotBeRead_IsReported_SayingWhy(string arguments, string reason) {
        var result = Run(Service($"[NodeTimer({arguments})]\npublic ValueTask RefreshAsync() => default;"),
            expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELJOB011");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain(reason);
    }

    [Theory]
    [InlineData("0 0 8 * * *")]
    [InlineData("*/5 * * * *")]
    public void Spec0069_FR036_ACronExpression_IsReported_PointingToASchedule(string cron) {
        var result = Run(Service($"[NodeTimer(\"{cron}\")]\npublic ValueTask RefreshAsync() => default;"),
            expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELJOB011");
        diagnostic.GetMessage(CultureInfo.InvariantCulture)
            .Should().Contain("is a cron expression")
            .And.Contain("[Job]")
            .And.Contain($"[Schedule(Cron = \"{cron}\")]");
    }

    [Theory]
    [InlineData("\"${Catalog:Interval}\"")]
    [InlineData("\"${Catalog:Interval:-0 0 8 * * *}\", InitialDelay = \"${Catalog:Delay}\", Enabled = \"${Catalog:On}\"")]
    [InlineData("\"500ms\", InitialDelay = \"0s\", Enabled = \"false\"")]
    [InlineData("\"1d\"")]
    public void Spec0069_FR028_APlaceholder_IsLeftToTheHostsStart_AndAReadableValueIsNotReported(string arguments) {
        Run(Service($"[NodeTimer({arguments})]\npublic ValueTask RefreshAsync() => default;")).Diagnostics
            .Should().BeEmpty();
    }

    [Fact]
    public void Spec0069_FR029_ATimerInNoModule_IsReported_BecauseNothingWouldRunIt() {
        var result = Run(Preamble +
                         """
                         }

                         namespace Sample.Elsewhere {
                             using System.Threading.Tasks;
                             using Elarion.Abstractions.Scheduling;

                             public sealed class Stray {
                                 [NodeTimer("5m")]
                                 public ValueTask RefreshAsync() => default;
                             }
                         }
                         """, expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELJOB011");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("Sample.Elsewhere.Stray.RefreshAsync")
            .And.Contain("under no [AppModule]");
        diagnostic.Location.GetLineSpan().StartLinePosition.Line.Should().BeGreaterThan(0, "it points to the method");
    }

    [Fact]
    public void Spec0069_FR035_EachAttributesDocumentation_SaysHowManyNodesRunIt_WhetherARunSurvivesACrash_AndNamesTheOther() {
        // The editor's tooltip is the summary the compiler writes into the package's documentation file.
        var documentation = System.Xml.Linq.XDocument.Load(
            Path.ChangeExtension(typeof(NodeTimerAttribute).Assembly.Location, ".xml"));
        string Summary(Type type) {
            return documentation.Descendants("member")
                .Single(member => (string?)member.Attribute("name") == "T:" + type.FullName)
                .Element("summary")!.ToString();
        }

        Summary(typeof(NodeTimerAttribute)).Should().Contain("on every node").And.Contain("a run cut")
            .And.Contain("off by a crash is lost").And.Contain("T:Elarion.Abstractions.Jobs.ScheduleAttribute");
        Summary(typeof(ScheduleAttribute)).Should().Contain("once for the whole application")
            .And.Contain("A run survives a crash").And.Contain("T:Elarion.Abstractions.Scheduling.NodeTimerAttribute");
    }

    [Fact]
    public void Spec0069_FR029_NodeTimer_MarksMethodsOnly() {
        typeof(NodeTimerAttribute).GetCustomAttributes(typeof(AttributeUsageAttribute), false)
            .Cast<AttributeUsageAttribute>().Single().ValidOn.Should().Be(AttributeTargets.Method);
    }

    [Fact]
    public void IrrelevantEdit_ReusesTimerOutputs() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new NodeTimerGenerator(),
            Service("[NodeTimer(\"5m\", InitialDelay = \"30s\")]\npublic ValueTask RefreshAsync(CancellationToken ct) => default;"),
            "NodeTimers", "NodeTimersCombined");
    }

    private static string Service(string members) {
        return Preamble + $"    public sealed class PriceCache {{\n{members}\n    }}\n}}\n";
    }

    // Runs the generator, with the module skeleton the module services generator adds in a real build, and asserts that
    // the source and everything generated compile, unless the test expects an error.
    private static GeneratorDriverRunResult Run(string source, bool expectErrors = false) {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "NodeTimerGeneratorTests",
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: ct)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new NodeTimerGenerator().AsSourceGenerator(), new ModuleDefaultServicesGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, ct);
        var result = driver.GetRunResult();
        if (!expectErrors) {
            result.Diagnostics.Should().BeEmpty();
            output.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        }

        return result;
    }

    private static string Generated(GeneratorDriverRunResult result) {
        return string.Concat(result.GeneratedTrees.Select(static tree => tree.GetText().ToString()));
    }

    private static string File(GeneratorDriverRunResult result, string name) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), name, StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();
    }
}
