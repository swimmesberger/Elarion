using System.Collections.Immutable;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Analyzers;

/// <summary>
/// ELREQ004: a plain <c>ICommand</c> sent as a command that answers nothing while the handler the build sees answers a
/// value, at every overload that takes a plain command, and at none that takes both type arguments.
/// </summary>
public sealed class PlainCommandSendAnalyzerTests {
    private const string Usings =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Results;
        using Elarion.Abstractions.Workflows;
        using Elarion.Testing.Sql;

        """;

    private const string Handlers =
        """
        namespace App.Clients {
            public sealed record Rename(string Name) : ICommand;
            public sealed class RenameHandler : IHandler<Rename, Result<string>> {
                public ValueTask<Result<string>> HandleAsync(Rename request, CancellationToken ct) => default;
            }

            public sealed record Archive : ICommand;
            public sealed class ArchiveHandler : IHandler<Archive> {
                public ValueTask<Result> HandleAsync(Archive request, CancellationToken ct) => default;
            }

            public sealed record Count : ICommand<Count, int>;
            public sealed class CountHandler : IHandler<Count, Result<int>> {
                public ValueTask<Result<int>> HandleAsync(Count request, CancellationToken ct) => default;
            }

            public sealed record Unhandled : ICommand;

            // A decorator is a generic handler; it must not silence the check.
            public sealed class Traced<TRequest, TResponse>(IHandler<TRequest, TResponse> inner) : IHandler<TRequest, TResponse> {
                public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) => inner.HandleAsync(request, ct);
            }
        }

        """;

    [Theory]
    [InlineData("IHandlerSender target", "target.SendAsync(new Rename(\"a\"), ct)")]
    [InlineData("IOperationSender target", "target.SendAsync(new Rename(\"a\"), ct)")]
    [InlineData("IWorkflowRun target", "target.StepAsync(\"rename\", new Rename(\"a\"))")]
    [InlineData("IWorkflowRun target", "target.StepAsync(\"archive\", new Archive(), undo: _ => new Rename(\"a\"))")]
    [InlineData("ElarionTestScope target", "target.SendAsync(new Rename(\"a\"), ct)")]
    [InlineData("ElarionTestScope target", "target.SendAsApplicationAsync(new Rename(\"a\"), ct)")]
    public async Task ACommandWhoseHandlerAnswersAValue_SentAsAPlainCommand_IsReported(string target, string send) {
        var diagnostics = await AnalyzeAsync(Usings + Handlers + Caller(target, send));

        var reported = diagnostics.Should().ContainSingle().Which;
        reported.Id.Should().Be("ELREQ004");
        reported.Severity.Should().Be(DiagnosticSeverity.Warning);
        reported.GetMessage().Should().Contain("Rename").And.Contain("Result<string>").And.Contain("ICommand<Rename, …>");
    }

    [Theory]
    [InlineData("IHandlerSender target", "target.SendAsync(new Archive(), ct)")]
    [InlineData("IHandlerSender target", "target.SendAsync(new Count(), ct)")]
    [InlineData("IHandlerSender target", "target.SendAsync<Rename, string>(new Rename(\"a\"), ct)")]
    [InlineData("IHandlerSender target", "target.SendAsync(new Unhandled(), ct)")]
    [InlineData("IOperationSender target", "target.SendAsync(new Archive(), ct)")]
    [InlineData("IWorkflowRun target", "target.StepAsync<Rename, string>(\"rename\", new Rename(\"a\"))")]
    [InlineData("Elarion.Abstractions.Jobs.IJobs target", "target.EnqueueAsync(new Rename(\"a\"), ct)")]
    public async Task ASendThatFindsItsHandler_OrOneTheBuildCannotJudge_ReportsNothing(string target, string send) {
        var diagnostics = await AnalyzeAsync(Usings + Handlers + Caller(target, send));

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task AHandlerInTheAssemblyThatDeclaresTheCommand_IsSeen() {
        var module = Compile("Clients", Usings + Handlers);
        var source = Usings + Caller("IHandlerSender target", "target.SendAsync(new Rename(\"a\"), ct)");

        var diagnostics = await AnalyzeAsync(source, module.ToMetadataReference());

        diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELREQ004");
    }

    private static string Caller(string target, string send) {
        return $$"""
                 namespace App.Orders {
                     using App.Clients;
                     public static class Caller {
                         public static async Task RunAsync({{target}}, CancellationToken ct) {
                             await {{send}};
                         }
                     }
                 }
                 """;
    }

    private static CSharpCompilation Compile(string name, string source, params MetadataReference[] references) {
        var compilation = CSharpCompilation.Create(name,
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview))],
            [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Select(static path => SharedMetadataReferences.FromFile(path)), .. references],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        return compilation;
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source, params MetadataReference[] references) {
        return await Compile("PlainCommandSendAnalyzerTests", source, references)
            .WithAnalyzers([new PlainCommandSendAnalyzer()])
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
    }
}
