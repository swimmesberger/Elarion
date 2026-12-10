using System.ComponentModel;
using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Hosting;

/// <summary>
/// The calls a host made before the composition entry (ADR-0152) fail the build with the call that replaced them,
/// instead of a conversion error about their argument, and do not stand in the way of the entry itself.
/// </summary>
public sealed class ReplacedEntryTests {
    // What the generated composition entry declares in the host.
    private const string GeneratedEntry =
        """
        namespace Microsoft.Extensions.Hosting
        {
            internal static class ElarionHostApplicationBuilderExtensions
            {
                public static TBuilder AddElarion<TBuilder>(this TBuilder builder,
                    System.Action<Elarion.Abstractions.Hosting.IElarionBuilder>? configure = null)
                    where TBuilder : IHostApplicationBuilder => builder;
            }
        }
        """;

    [Theory]
    [InlineData("builder.Services.AddElarion(builder.Configuration);", "builder.AddElarion(elarion =>")]
    [InlineData("builder.Services.AddElarionCurrentUser();", "elarion.UseCurrentUser(")]
    [InlineData("builder.Build().UseElarionCurrentUser();", "app.UseElarion()")]
    public void TheOldCall_FailsTheBuild_NamingItsReplacementAndTheDocs(string call, string replacement) {
        var errors = Compile(call);

        var error = errors.Should().ContainSingle().Which;
        error.Id.Should().Be("CS0619");
        var message = error.GetMessage();
        message.Should().Contain(replacement).And.Contain("https://elarion.wimmesberger.dev/docs/capabilities/hosting");
    }

    [Fact]
    public void TheCompositionEntry_IsNotAmbiguousWithTheReplacedCall() {
        Compile("builder.AddElarion(elarion => elarion.UseInMemory());").Should().BeEmpty();
    }

    [Fact]
    public void TheReplacedCalls_AreHiddenFromCompletion() {
        var method = typeof(ElarionReplacedEntryServiceCollectionExtensions).GetMethod("AddElarion")!;

        method.GetCustomAttributes(typeof(EditorBrowsableAttribute), false).Cast<EditorBrowsableAttribute>()
            .Should().ContainSingle().Which.State.Should().Be(EditorBrowsableState.Never);
        method.GetCustomAttributes(typeof(ObsoleteAttribute), false).Cast<ObsoleteAttribute>()
            .Should().ContainSingle().Which.IsError.Should().BeTrue();
    }

    // A host's Program.cs, with the usings the web SDK adds implicitly.
    private static IReadOnlyList<Diagnostic> Compile(string call) {
        var program =
            $$"""
              using Microsoft.AspNetCore.Builder;
              using Microsoft.Extensions.DependencyInjection;
              using Microsoft.Extensions.Hosting;

              var builder = WebApplication.CreateBuilder(args);
              {{call}}
              """;
        var options = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "ReplacedEntryHost",
            [CSharpSyntaxTree.ParseText(program, options), CSharpSyntaxTree.ParseText(GeneratedEntry, options)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(SharedMetadataReferences.FromFile),
            new CSharpCompilationOptions(OutputKind.ConsoleApplication, nullableContextOptions: NullableContextOptions.Enable));

        return compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToList();
    }
}
