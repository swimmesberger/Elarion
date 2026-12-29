using AwesomeAssertions;
using Elarion.Abstractions.Generators;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Pipeline;

/// <summary>
/// The pipeline of a handler with declared errors carries the handler's own result (ADR-0210, spec 0038 FR-007): a
/// handler whose result declares an error is combined with one pipeline stage at a time and compiled with the real
/// generators. A stage whose generated code names <c>Result&lt;T&gt;</c> instead of the handler's result is a compile
/// error of the generated registration here.
/// </summary>
public sealed class ErrorUnionPipelineStagesTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("query", "", "IQuery")]
    [InlineData("command (transaction)", "", "ICommand")]
    [InlineData("idempotent", "[Idempotent]", "ICommand")]
    [InlineData("idempotent, failures stored", "[Idempotent(StoreFailures = IdempotencyFailureStorage.Definitive)]", "ICommand")]
    [InlineData("cacheable", "[Cacheable]", "IQuery")]
    [InlineData("auditable", "[Auditable]", "ICommand")]
    [InlineData("resilient", "[Resilient(\"retry-3x\")]", "ICommand")]
    [InlineData("feature gate", "[FeatureGate(\"new-things\")]", "IQuery")]
    [InlineData("exclusive", "[Exclusive(\"thing\", nameof(Do.Id))]", "ICommand")]
    [InlineData("visibility", "[DeclarePermission(\"things\", \"secret\")]", "IQuery", true)]
    [InlineData("preview", "", "ICommand, IPreviewableRequest")]
    [InlineData("preview with visibility", "[DeclarePermission(\"things\", \"secret\")]", "ICommand, IPreviewableRequest", true)]
    public void AStage_CompilesOverAResultWithADeclaredError(string stage, string attribute, string kind, bool hidden = false) {
        var secret = hidden ? "[property: VisibleWith(\"things\", \"secret\")] " : "";
        var source =
            $$"""
              using System;
              using System.Threading;
              using System.Threading.Tasks;
              using Elarion.Abstractions;
              using Elarion.Abstractions.Auditing;
              using Elarion.Abstractions.Authorization;
              using Elarion.Abstractions.Caching;
              using Elarion.Abstractions.Features;
              using Elarion.Abstractions.Idempotency;
              using Elarion.Abstractions.Modules;
              using Elarion.Abstractions.Pipeline;
              using Elarion.Abstractions.Previews;
              using Elarion.Abstractions.Resilience;
              using R = Elarion.Abstractions.Result<Sample.App.Thing, Sample.App.ThingNotFound>;

              namespace Sample.App {
                  [AppModule("App")]
                  public static class AppModule { }

                  [DeclaredError("things.not_found", ErrorKind.NotFound)]
                  public sealed partial record ThingNotFound(int Id);

                  public sealed record Thing(string Name, {{secret}}decimal? Secret) : IPreviewOutcome<Thing> {
                      public string? PreviewFingerprint { get; init; }
                      public Thing WithPreviewFingerprint(string? fingerprint) => this with { PreviewFingerprint = fingerprint };
                  }

                  public sealed record Do(int Id) : {{kind}} {
                      public bool Preview { get; init; }
                      public string? PreviewFingerprint { get; init; }
                  }

                  // An application's own decorator, written over TResponse: it is closed over the handler's result.
                  [HandlerDecorator(PipelineSlot.Outer)]
                  public sealed class Watch<TRequest, TResponse>(IHandler<TRequest, TResponse> inner) : IHandler<TRequest, TResponse>
                      where TResponse : IResultError {
                      public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) => inner.HandleAsync(request, ct);
                  }

                  [RequirePermission("things", "read")]
                  {{attribute}}
                  [Operation("things.do")]
                  public sealed class DoHandler : IHandler<Do, Result<Thing, ThingNotFound>> {
                      public ValueTask<Result<Thing, ThingNotFound>> HandleAsync(Do request, CancellationToken ct) =>
                          ValueTask.FromResult(R.IUnionMembers.Create(new ThingNotFound(request.Id)));
                  }
              }
              """;

        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "Elarion.Tests.ErrorUnionPipelineStages.Sample",
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: Ct)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var driver = CSharpGeneratorDriver.Create(
                new DeclaredErrorGenerator(),
                new HandlerRegistrationGenerator(),
                new ModuleServiceRegistrationGenerator(),
                new ModuleDefaultServicesGenerator())
            .WithUpdatedParseOptions(parseOptions);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics, Ct);

        var generated = string.Join("\n", output.SyntaxTrees.Skip(1).Select(tree => tree.GetText(Ct).ToString()));
        generated.Should().Contain("Sample.App.Watch<global::Sample.App.Do, global::Elarion.Abstractions.Result<global::Sample.App.Thing, global::Sample.App.ThingNotFound>>(");
        var errors = diagnostics.Concat(output.GetDiagnostics(Ct))
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
            .Select(static d => $"{d.Id}: {d.GetMessage()}")
            .Distinct()
            .ToArray();
        errors.Should().BeEmpty($"the '{stage}' stage should compile over the result with the declared error");
    }
}
