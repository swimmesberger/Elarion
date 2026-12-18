using System.Collections.Immutable;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Analyzers;

/// <summary>Spec 0076 FR-004: the names an <c>[HttpApi]</c> may have, and the classes it may be on.</summary>
public sealed class HttpApiAnalyzerTests {
    [Theory]
    [InlineData("public")]
    [InlineData("public-v2")]
    [InlineData("partner_api.v1")]
    [InlineData("API2")]
    public async Task Spec0076_FR004_AValidName_IsNotReported(string name) {
        var diagnostics = await AnalyzeAsync(Module(name));

        diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("public api")]
    [InlineData("api/v1")]
    [InlineData("öffentlich")]
    public async Task Spec0076_FR004_ANameWithAnotherCharacter_IsAnError(string name) {
        var diagnostics = await AnalyzeAsync(Module(name));

        var diagnostic = diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELHTTP012");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain($"'{name}'").And.Contain("BillingModule");
    }

    [Fact]
    public async Task Spec0076_FR004_AnHttpApiOnAClassWithoutRoutes_IsReported() {
        const string source =
            """
            using Elarion.Abstractions;

            namespace App.Billing {
                [HttpApi("public")]
                public sealed class InvoiceFormatter;

                [HttpEndpoint("invoices")]
                [HttpApi("public")]
                public sealed class ListInvoices;
            }
            """;

        var diagnostics = await AnalyzeAsync(source);

        diagnostics.Should().ContainSingle().Which.GetMessage().Should().Contain("'InvoiceFormatter'");
        diagnostics.Single().Id.Should().Be("ELHTTP013");
    }

    private static string Module(string name) {
        return $$"""
                 using Elarion.Abstractions;
                 using Elarion.Abstractions.Modules;

                 namespace App.Billing {
                     [AppModule("Billing")]
                     [HttpApi({{SymbolDisplay.FormatLiteral(name, true)}})]
                     public static class BillingModule;
                 }
                 """;
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "HttpApiAnalyzerTests",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Select(static path => (MetadataReference)SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        return await compilation.WithAnalyzers([new HttpApiAnalyzer()])
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
    }
}
