using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>The handler of a queue's message (ADR-0275): its transaction, its completion stage and its descriptor.</summary>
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

    [Fact]
    public void AKeyInOrder_IsInTheDescriptor() {
        var generated = Generate("Mail", "", ", Key = nameof(Mail.To), InOrder = true, ContinueAfterFailure = true");

        Assert.Contains("string.Concat(\"app.mail:\", global::Elarion.Pipeline.ExclusiveLocks.Key(request.@To, \"To\"))", generated);
        Assert.Contains("InOrder = true,", generated);
        Assert.Contains("ContinueAfterFailure = true,", generated);
        Assert.DoesNotContain("ExclusiveKeys", generated);
    }

    [Fact]
    public void AKeyWithoutAnOrder_IsExclusive_AndOneMayWait() {
        var generated = Generate("Mail", "", ", Key = nameof(Mail.To), OneWaiting = OneWaiting.Replace");

        Assert.Contains("ExclusiveKeys = true,", generated);
        Assert.Contains("OneWaiting = (global::Elarion.Abstractions.Queues.OneWaiting)2,", generated);
    }

    [Theory]
    [InlineData("DeadMessage<Mail>", 1)]
    [InlineData("Batch<DeadMessage<Mail>>", 100)]
    public void Spec0126_FR023_TheHandlerOfDeadMessages_HasAQueueOfItsOwn(string request, int batchSize) {
        var generated = Generate(request, "", ", Aliases = [\"app.post\"], Key = nameof(Mail.To), InOrder = true");

        Assert.Contains(Transaction, generated);
        Assert.Contains(Completion, generated);
        Assert.Contains("Name = \"app.mail.dead\",", generated);
        Assert.Contains("\"app.post.dead\"", generated);
        Assert.Contains("DeadOf = \"app.mail\",", generated);
        Assert.Contains($"BatchSize = {batchSize},", generated);
        Assert.Contains("global::Elarion.Abstractions.Queues.DeadMessageBody.Read(stored, typeInfo)", generated);
        Assert.DoesNotContain("InOrder", generated);
        Assert.DoesNotContain("KeyOf", generated);
        Assert.DoesNotContain("MessageType", generated);
    }

    [Theory]
    [InlineData("ELQUE001", "Mail", "", ", Aliases = [\"not a name\"]")]
    [InlineData("ELQUE003", "Mail", "", ", Key = \"Nobody\"")]
    [InlineData("ELQUE003", "Mail", "", ", Key = nameof(Mail.Weight)")]
    [InlineData("ELQUE003", "Mail", "", ", InOrder = true")]
    [InlineData("ELQUE003", "Mail", "", ", Key = nameof(Mail.To), ContinueAfterFailure = true")]
    [InlineData("ELQUE003", "Mail", "", ", Key = nameof(Mail.To), InOrder = true, OneWaiting = OneWaiting.Keep")]
    [InlineData("ELQUE004", "Mail", "[ConsumeQueue(BatchSize = 5)]", "")]
    [InlineData("ELQUE004", "Batch<Mail>", "[ConsumeQueue(BatchSize = 0)]", "")]
    [InlineData("ELQUE004", "Mail", "[ConsumeQueue(MaxAttempts = -1)]", "")]
    [InlineData("ELQUE004", "Plain", "[ConsumeQueue]", "")]
    [InlineData("ELQUE005", "Batch<Plain>", "", "")]
    [InlineData("ELQUE005", "DeadMessage<Plain>", "", "")]
    [InlineData("ELQUE003", "Mail", "", ", Expires = \"soon\"")]
    [InlineData("ELQUE003", "Mail", "", ", Expires = \"0s\"")]
    public void Spec0126_FR003_ADeclarationTheQueueCannotHonour_FailsTheBuild(string id, string request, string attributes, string queue) {
        Assert.Equal([id], Run(request, attributes, queue).Diagnostics.Select(static d => d.Id));
    }

    [Fact]
    public void Spec0126_FR003_TwoHandlersOfOneQueue_FailTheBuild() {
        var result = Run("Mail", "", "", """
            public sealed class SecondHandler : IHandler<Batch<Mail>> {
                public ValueTask<Result> HandleAsync(Batch<Mail> request, CancellationToken ct) => new(Result.Success());
            }
            """);

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("ELQUE002", diagnostic.Id);
        Assert.Contains("SecondHandler, SubjectHandler", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("15m", 9_000_000_000L)]
    [InlineData("01:00:00", 36_000_000_000L)]
    public void Spec0142_FR001_AnExpiry_IsInTheDescriptor(string expires, long ticks) {
        Assert.Contains($"Expires = new global::System.TimeSpan({ticks}L),", Generate("Mail", "", $", Expires = \"{expires}\""));
    }

    [Fact]
    public void Spec0142_FR008_AConsumerOutside_IsADescriptorOfItsModule_AndAUseOfTheQueues() {
        var result = Run("DeadMessage<Label>", "", "", """
            [Queue("app.labels", Aliases = ["app.tags"], Key = nameof(Label.Printer), InOrder = true, Expires = "1h")]
            [ConsumedOutside(MaxAttempts = 3, RunsAgainWhenLost = false)]
            public sealed record Label(string Printer, int Number);
            """);

        Assert.Empty(result.Diagnostics);
        var generated = result.GeneratedTrees.Single(static tree => tree.FilePath.EndsWith("AppOutsideConsumerExtensions.g.cs", StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken).ToString();
        foreach (var part in new[] {
                     "Name = \"app.labels\",", "Aliases = new[] { \"app.tags\" },", "Outside = true,", "MaxAttempts = 3,", "RunsAgainWhenLost = false,",
                     "InOrder = true,", "Expires = new global::System.TimeSpan(36000000000L),", "MessageType = typeof(global::Sample.App.Label),",
                     "string.Concat(\"app.labels:\", ", "Deserialize = static (stored, options) =>"
                 })
            Assert.Contains(part, generated);
        Assert.DoesNotContain("OpenAsync", generated);
        Assert.Contains("ElarionCapability.Queues, Module = \"App\", Handler = \"Sample.App.Label\"",
            result.GeneratedTrees.Single(static tree => tree.FilePath.EndsWith(".OutsideConsumerUses.g.cs", StringComparison.Ordinal))
                .GetText(TestContext.Current.CancellationToken).ToString());
    }

    [Theory]
    [InlineData("Plain", "", "[ConsumedOutside] public sealed record Label(string Printer);", "no message of a queue")]
    [InlineData("Plain", "", "[Queue(\"app.l\"), ConsumedOutside(MaxAttempts = 0)] public sealed record Label(string Printer);", "MaxAttempts is not above zero")]
    [InlineData("Label", "", "[Queue(\"app.l\"), ConsumedOutside] public sealed record Label(string Printer);", "SubjectHandler")]
    [InlineData("Batch<Label>", "", "[Queue(\"app.l\"), ConsumedOutside] public sealed record Label(string Printer);", "SubjectHandler")]
    [InlineData("Plain", "", "[Queue(\"app.l\"), ConsumedOutside] public sealed record Label<T>(T Printer);", "generic")]
    [InlineData("Plain", "", "[Queue(\"app.l\"), ConsumedOutside] public sealed record One(string A); [Queue(\"app.l\"), ConsumedOutside] public sealed record Two(string A);", "stored under 'app.l' too")]
    public void Spec0142_FR008_AConsumerOutsideThatCannotBe_FailsTheBuild(string request, string attributes, string more, string says) {
        var diagnostic = Assert.Single(Run(request, attributes, "", more).Diagnostics);

        Assert.Equal("ELQUE006", diagnostic.Id);
        Assert.Contains(says, diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Spec0142_FR008_AnIrrelevantEdit_ReusesTheOutputs() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(new OutsideConsumerGenerator(),
            Source("Plain", "", "", "[Queue(\"app.l\", Expires = \"1h\"), ConsumedOutside] public sealed record Label(string Printer);"), "OutsideConsumers",
            "OutsideConsumersCombined");
    }

    private static string Generate(string request, string attributes, string queue = "") {
        var result = Run(request, attributes, queue);
        Assert.Empty(result.Diagnostics);
        return result.GeneratedTrees.Single(static tree => tree.FilePath.EndsWith("Sample_App_SubjectHandler.g.cs", StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken).ToString();
    }

    private static GeneratorDriverRunResult Run(string request, string attributes, string queue, string more = "") {
        var ct = TestContext.Current.CancellationToken;
        var source = Source(request, attributes, queue, more);
        var parse = new CSharpParseOptions(LanguageVersion.Preview);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(static path => Path.GetFileName(path) is not "Elarion.Tests.Fixtures.dll")
            .Select(static path => SharedMetadataReferences.FromFile(path));
        var compilation = CSharpCompilation.Create("QueueSample", [CSharpSyntaxTree.ParseText(source, parse, cancellationToken: ct)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var driver = CSharpGeneratorDriver.Create(
                [
                    new HandlerRegistrationGenerator().AsSourceGenerator(), new OutsideConsumerGenerator().AsSourceGenerator(),
                    new ModuleDefaultServicesGenerator().AsSourceGenerator()
                ],
                parseOptions: parse)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, ct);
        Assert.Empty(output.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error));
        return driver.GetRunResult();
    }

    private static string Source(string request, string attributes, string queue, string more) {
        return
            $$"""
              using System.Threading;
              using System.Threading.Tasks;
              using Elarion.Abstractions;
              using Elarion.Abstractions.Modules;
              using Elarion.Abstractions.Queues;

              namespace Sample.App {
                  [AppModule("App")]
                  public static partial class AppModule { }

                  [Queue("app.mail"{{queue}})]
                  public sealed record Mail(string To, double Weight);

                  public sealed record Plain(string To);

                  {{attributes}}
                  public sealed class SubjectHandler : IHandler<{{request}}> {
                      public ValueTask<Result> HandleAsync({{request}} request, CancellationToken ct) => new(Result.Success());
                  }

                  {{more}}
              }
              """;
    }
}
