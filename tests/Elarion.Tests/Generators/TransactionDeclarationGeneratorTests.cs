using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// <c>[Transaction]</c> (ADR-0147, spec 0020): the generator reads the declaration at build time and passes it, with
/// the host's options, to the stage that owns the command's unit of work; a misplaced or unreadable one is reported.
/// </summary>
public sealed class TransactionDeclarationGeneratorTests {
    private const string Preamble =
        """
        using System;
        using System.Data;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Idempotency;
        using Elarion.Abstractions.Messaging;
        using Elarion.Abstractions.Modules;
        using Elarion.Abstractions.Pipeline;

        namespace Sample.App {
            [AppModule("App")]
            public static class AppModule { }

            public sealed record Place(int Id) : ICommand;
            public sealed record Read(int Id) : IQuery;
            public sealed record Changed(int Id) : IDomainEvent;
            public sealed record Announced(int Id) : IIntegrationEvent;

        """;

    private const string HostOptions = "sp.GetService<global::Elarion.Pipeline.TransactionOptions>()";

    [Fact]
    public void ADeclaration_ReachesTheTransactionStage_AsAConstant() {
        var result = Run(Handler("[Transaction(IsolationLevel.Serializable, LockTimeout = \"2s\", Retries = 5)]"));

        Generated(result).Should()
            .Contain("new global::Elarion.Pipeline.TransactionDeclaration((global::System.Data.IsolationLevel)1048576, "
                     + "global::System.TimeSpan.FromMilliseconds(2000), 5),")
            .And.Contain(HostOptions);
        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void WithoutADeclaration_TheStageTakesTheHostsDefaults() {
        var place = Generated(Run(Handler("")));

        place.Should().Contain("                        default,\n").And.Contain(HostOptions);
    }

    [Fact]
    public void ADeclarationWithoutALevel_KeepsTheProvidersLevel() {
        var place = Generated(Run(Handler("[Transaction(Retries = 0)]")));

        place.Should().Contain("new global::Elarion.Pipeline.TransactionDeclaration(null, null, 0),");
    }

    [Fact]
    public void OnAnIdempotentCommand_TheIdempotencyStageTakesTheLevelAndTheRuns_ButNotTheLockTimeout() {
        var result = Run(Handler("[Idempotent, Transaction(IsolationLevel.Serializable, LockTimeout = \"2s\", Retries = 1)]"));

        result.Diagnostics.Should().ContainSingle().Which.Should().Match<Diagnostic>(d =>
            d.Id == "ELTX003" && d.Severity == DiagnosticSeverity.Warning);
        var place = Generated(result);
        place.Should().Contain("new global::Elarion.Pipeline.IdempotencyDecorator<")
            .And.Contain("new global::Elarion.Pipeline.TransactionDeclaration((global::System.Data.IsolationLevel)1048576, null, 1),")
            .And.NotContain("TransactionDecorator<");
    }

    [Fact]
    public void Spec0104_FR003_AConsumerOfAnIntegrationEvent_KeepsItsLockTimeout_ForTheTransactionThatEndsItsDelivery() {
        var result = Run(Handler("[ConsumeEvent, Transaction(LockTimeout = \"2s\")]", "Announced"));

        result.Diagnostics.Should().BeEmpty();
        Generated(result).Should()
            .Contain("new global::Elarion.Pipeline.TransactionDeclaration(null, global::System.TimeSpan.FromMilliseconds(2000), null),");
    }

    [Theory]
    [InlineData("Read", "[Transaction]")]
    [InlineData("Place", "[NoTransaction, Transaction]")]
    [InlineData("Changed", "[ConsumeEvent, Transaction]")]
    public void OnAHandlerWithoutAUnitOfWorkOfItsOwn_ItIsReported(string request, string attributes) {
        var result = Run(Handler(attributes, request), expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELTX001");
    }

    [Theory]
    [InlineData("two seconds")]
    [InlineData("2")]
    [InlineData("1.5s")]
    [InlineData("-1s")]
    [InlineData("99999999999ms")]
    public void AnUnreadableLockTimeout_IsReported(string lockTimeout) {
        var result = Run(Handler($"[Transaction(LockTimeout = \"{lockTimeout}\")]"), expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELTX002");
    }

    [Theory]
    [InlineData("0", 0L)]
    [InlineData("500ms", 500L)]
    [InlineData("2s", 2_000L)]
    [InlineData("1min", 60_000L)]
    public void ALockTimeout_IsReadAsMilliseconds(string text, long expected) {
        var place = Generated(Run(Handler($"[Transaction(LockTimeout = \"{text}\")]")));

        place.Should().Contain($"global::System.TimeSpan.FromMilliseconds({expected})");
    }

    private static string Handler(string attributes, string request = "Place") {
        var signature = request is "Changed" or "Announced"
            ? $"IHandler<{request}> {{ public ValueTask<Result> HandleAsync({request} request, CancellationToken ct) => ValueTask.FromResult(Result.Success()); }}"
            : $"IHandler<{request}, Result<int>> {{ public ValueTask<Result<int>> HandleAsync({request} request, CancellationToken ct) => ValueTask.FromResult(Result<int>.Success(1)); }}";
        return Preamble + $"    {attributes}\n    public sealed class SubjectHandler : {signature}\n}}\n";
    }

    // Runs the handler generator (with the module skeleton the module services generator adds in a real build) and
    // asserts the source and everything generated compile, unless the test expects an error.
    private static GeneratorDriverRunResult Run(string source, bool expectErrors = false) {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "TransactionDeclarationGeneratorTests",
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: ct)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics(ct).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new HandlerRegistrationGenerator().AsSourceGenerator(), new ModuleDefaultServicesGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, ct);
        var result = driver.GetRunResult();
        if (!expectErrors)
            output.GetDiagnostics(ct).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .Should().BeEmpty();

        return result;
    }

    private static string Generated(GeneratorDriverRunResult result) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), "Sample_App_SubjectHandler.g.cs",
                StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();
    }
}
