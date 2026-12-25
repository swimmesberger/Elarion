using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>The handler of a queue's message (ADR-0268): its transaction, its completion stage and its descriptor.</summary>
public sealed class QueueGeneratorTests {
    private const string Transaction = "new global::Elarion.Pipeline.TransactionDecorator<";
    private const string Completion = "new global::Elarion.Pipeline.MessageCompletionDecorator<";

    [Theory]
    [InlineData("Mail", 1)]
    [InlineData("Batch<Mail>", 100)]
    public void AMessage_AloneOrInABatch_RunsInATransactionThatEndsIt(string request, int batchSize) {
        var generated = Generate(request, "");

        Assert.Contains(Transaction, generated);
        Assert.True(generated.IndexOf(Completion, StringComparison.Ordinal) is var stage and > 0
                    && stage < generated.IndexOf(Transaction, StringComparison.Ordinal));
        Assert.Contains("Name = \"app.mail\",", generated);
        Assert.Contains($"BatchSize = {batchSize},", generated);
        Assert.Contains("MaxAttempts = 10,", generated);
    }

    [Fact]
    public void TheHandlersTuning_IsInTheDescriptor() {
        var generated = Generate("Batch<Mail>", "[ConsumeQueue(BatchSize = 500, MaxAttempts = 4)]");

        Assert.Contains("BatchSize = 500,", generated);
        Assert.Contains("MaxAttempts = 4,", generated);
    }

    [Fact]
    public void NoTransaction_LeavesBothStagesOut() {
        var generated = Generate("Mail", "[Elarion.Abstractions.Pipeline.NoTransaction]");

        Assert.DoesNotContain(Transaction, generated);
        Assert.DoesNotContain(Completion, generated);
        Assert.Contains("__QueueDescriptor()", generated);
    }

    [Fact]
    public void ARequestThatIsNoMessage_GetsNothingOfAQueue() {
        var generated = Generate("Plain", "");

        Assert.DoesNotContain("Queue", generated);
        Assert.DoesNotContain(Transaction, generated);
    }

    private static string Generate(string request, string attributes) {
        var ct = TestContext.Current.CancellationToken;
        var source =
            $$"""
              using System.Threading;
              using System.Threading.Tasks;
              using Elarion.Abstractions;
              using Elarion.Abstractions.Modules;
              using Elarion.Abstractions.Queues;

              namespace Sample.App {
                  [AppModule("App")]
                  public static partial class AppModule { }

                  [Queue("app.mail")]
                  public sealed record Mail(string To);

                  public sealed record Plain(string To);

                  {{attributes}}
                  public sealed class SubjectHandler : IHandler<{{request}}> {
                      public ValueTask<Result> HandleAsync({{request}} request, CancellationToken ct) => new(Result.Success());
                  }
              }
              """;
        var parse = new CSharpParseOptions(LanguageVersion.Preview);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(static path => Path.GetFileName(path) is not "Elarion.Tests.Fixtures.dll")
            .Select(static path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("QueueSample", [CSharpSyntaxTree.ParseText(source, parse, cancellationToken: ct)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var driver = CSharpGeneratorDriver.Create(
                [new HandlerRegistrationGenerator().AsSourceGenerator(), new ModuleDefaultServicesGenerator().AsSourceGenerator()],
                parseOptions: parse)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, ct);
        Assert.Empty(output.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error));
        return driver.GetRunResult().GeneratedTrees.Single(static tree => tree.FilePath.EndsWith("Sample_App_SubjectHandler.g.cs", StringComparison.Ordinal))
            .GetText(ct).ToString();
    }
}
