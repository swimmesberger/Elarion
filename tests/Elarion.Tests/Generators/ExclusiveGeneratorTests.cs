using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// <c>[Exclusive]</c> (ADR-0156, spec 0029): the generator turns the declaration into a function over the request that
/// returns the keys, and attaches the exclusive stage directly inside the stage that owns the command's unit of work; a
/// misplaced or unusable declaration, and a lock in a handler without a unit of work of its own, are reported.
/// </summary>
public sealed class ExclusiveGeneratorTests {
    private const string Preamble =
        """
        using System;
        using System.Data;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Coordination;
        using Elarion.Abstractions.Idempotency;
        using Elarion.Abstractions.Messaging;
        using Elarion.Abstractions.Modules;
        using Elarion.Abstractions.Pipeline;

        #nullable enable
        [assembly: UseElarion]
        namespace Sample.App {
            [AppModule("App")]
            public static class AppModule { }

            public enum Region { North, South }
            public enum Flags : ulong { None = 0, All = ulong.MaxValue }
            public sealed record Money(decimal Amount);

            public record Base : ICommand { public Guid TenantId { get; init; } }
            public sealed record Place : Base {
                public Guid SettlementId { get; init; }
                public string Client { get; init; } = "";
                public string? Note { get; init; }
                public int Number { get; init; }
                public ulong Big { get; init; }
                public Region Region { get; init; }
                public Flags Flags { get; init; }
                public Guid? Maybe { get; init; }
                public DateTime When { get; init; }
                public Money Total { get; init; } = new(0);
                public long Field;
                private Guid Hidden { get; init; }
            }
            public sealed record Read(int Id) : IQuery;
            public sealed record Changed(int Id) : IDomainEvent;

        """;

    private const string HostLockTimeout =
        "(sp.GetService<global::Elarion.Pipeline.TransactionOptions>() ?? global::Elarion.Pipeline.TransactionOptions.Default).LockTimeout);";

    [Fact]
    public void AConstantScope_IsOneKey_TakenInsideTheTransactionStage() {
        var result = Run(Handler("[Exclusive(\"invoices.numbering\")]"));

        result.Diagnostics.Should().BeEmpty();
        var place = Generated(result);
        place.Should()
            .Contain("private static readonly string[] __exclusiveKeys = new[] { \"invoices.numbering:\" };")
            .And.Contain("__ExclusiveKeys(global::Sample.App.Place request) => __exclusiveKeys;")
            .And.Contain("new global::Elarion.Pipeline.ExclusiveDecorator<global::Sample.App.Place, global::Elarion.Abstractions.Result<int>>(")
            .And.Contain("PipelineStep(typeof(global::Elarion.Pipeline.ExclusiveDecorator<,>), false)");
        // Emitted innermost first: the exclusive stage wraps the handler before the transaction stage wraps it, so it
        // runs inside the transaction, and under the transaction's own lock timeout.
        place.IndexOf("ExclusiveDecorator<", StringComparison.Ordinal).Should()
            .BeLessThan(place.IndexOf("TransactionDecorator<", StringComparison.Ordinal));
        place.Should().Contain("                    __ExclusiveKeys,\n                    null);");
    }

    [Fact]
    public void KeyMembers_AreKeysOfTheScope_EachAsItsText_InOneStableOrder() {
        var result = Run(Handler(
            "[Exclusive(\"settlement\", nameof(Place.SettlementId), nameof(Place.TenantId))]\n"
            + "    [Exclusive(\"client\", nameof(Place.Client), nameof(Place.Number), nameof(Place.Big))]\n"
            + "    [Exclusive(\"region\", nameof(Place.Region), nameof(Place.Flags), nameof(Place.Field))]\n"
            + "    [Exclusive(\"ledger\")]"));

        result.Diagnostics.Should().BeEmpty();
        Generated(result).Should()
            .Contain("global::Elarion.Pipeline.ExclusiveLocks.Order(new string[]")
            .And.Contain("            \"ledger:\",\n")
            .And.Contain("string.Concat(\"settlement:\", global::Elarion.Pipeline.ExclusiveLocks.Key(request.@SettlementId)),")
            .And.Contain("string.Concat(\"settlement:\", global::Elarion.Pipeline.ExclusiveLocks.Key(request.@TenantId)),")
            .And.Contain("string.Concat(\"client:\", global::Elarion.Pipeline.ExclusiveLocks.Key(request.@Client, \"Client\")),")
            .And.Contain("string.Concat(\"client:\", global::Elarion.Pipeline.ExclusiveLocks.Key((long)request.@Number)),")
            .And.Contain("string.Concat(\"client:\", global::Elarion.Pipeline.ExclusiveLocks.Key((ulong)request.@Big)),")
            .And.Contain("string.Concat(\"region:\", global::Elarion.Pipeline.ExclusiveLocks.Key((long)request.@Region)),")
            .And.Contain("string.Concat(\"region:\", global::Elarion.Pipeline.ExclusiveLocks.Key((ulong)request.@Flags)),")
            .And.Contain("string.Concat(\"region:\", global::Elarion.Pipeline.ExclusiveLocks.Key((long)request.@Field)),");
    }

    [Fact]
    public void OnAnIdempotentCommand_TheStageIsInsideIdempotency_AndBoundedByTheHostsLockTimeout() {
        var result = Run(Handler("[Idempotent, Exclusive(\"settlement\", nameof(Place.SettlementId))]"));

        result.Diagnostics.Should().BeEmpty();
        var place = Generated(result);
        place.Should().Contain(HostLockTimeout).And.NotContain("TransactionDecorator<");
        place.IndexOf("ExclusiveDecorator<", StringComparison.Ordinal).Should()
            .BeLessThan(place.IndexOf("IdempotencyDecorator<", StringComparison.Ordinal));
    }

    [Fact]
    public void OnAnIdempotentCommand_ADeclaredLockTimeout_BoundsTheExclusiveWait_WithoutAWarning() {
        var result = Run(Handler(
            "[Idempotent, Transaction(LockTimeout = \"2s\"), Exclusive(\"settlement\", nameof(Place.SettlementId))]"));

        result.Diagnostics.Should().BeEmpty();
        Generated(result).Should().Contain("                    global::System.TimeSpan.FromMilliseconds(2000));");
    }

    [Theory]
    [InlineData("Read", "[Exclusive(\"x\")]")]
    [InlineData("Place", "[NoTransaction, Exclusive(\"x\")]")]
    [InlineData("Changed", "[ConsumeEvent, Exclusive(\"x\")]")]
    public void OnAHandlerWithoutAUnitOfWorkOfItsOwn_ItIsReported(string request, string attributes) {
        var result = Run(Handler(attributes, request), expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELTX004");
        Generated(result).Should().NotContain("ExclusiveDecorator<");
    }

    [Theory]
    [InlineData("")]
    [InlineData("settlement:open")]
    [InlineData("elarion.scheduler.job")]
    public void AnUnusableScope_IsReported(string scope) {
        var result = Run(Handler($"[Exclusive(\"{scope}\", nameof(Place.SettlementId))]"), expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELTX005");
    }

    [Theory]
    [InlineData("\"SettlementNumber\"")]
    [InlineData("\"Hidden\"")]
    [InlineData("\"EqualityContract\"")]
    public void AMemberTheRequestDoesNotHave_IsReported(string member) {
        var result = Run(Handler($"[Exclusive(\"settlement\", {member})]"), expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELTX006");
    }

    [Theory]
    [InlineData(nameof(Place.Note))]
    [InlineData(nameof(Place.Maybe))]
    [InlineData(nameof(Place.When))]
    [InlineData(nameof(Place.Total))]
    public void AMemberThatCannotBeAKey_IsReported(string member) {
        var result = Run(Handler($"[Exclusive(\"settlement\", \"{member}\")]"), expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELTX007");
    }

    [Fact]
    public void AScopeThatNamesAMemberOfTheRequest_IsAWarning_AndStillOneConstantKey() {
        var result = Run(Handler("[Exclusive(nameof(Place.SettlementId))]"));

        result.Diagnostics.Should().ContainSingle().Which.Should().Match<Diagnostic>(d =>
            d.Id == "ELTX008" && d.Severity == DiagnosticSeverity.Warning);
        Generated(result).Should().Contain("new[] { \"SettlementId:\" }");
    }

    [Theory]
    [InlineData("Read", "", "locks.AdvisoryLockAsync(\"report\", \"1\", ct)")]
    [InlineData("Read", "", "locks.Find(1, RowLockMode.NoKeyUpdate)")]
    [InlineData("Place", "[NoTransaction]", "locks.AdvisoryLockAllAsync(\"report\", new[] { \"1\" }, ct)")]
    public void ALockInAHandlerWithoutAUnitOfWorkOfItsOwn_IsAWarning(string request, string attributes, string call) {
        var result = Run(LockingHandler(attributes, request, call));

        result.Diagnostics.Should().ContainSingle().Which.Should().Match<Diagnostic>(d =>
            d.Id == "ELTX009" && d.Severity == DiagnosticSeverity.Warning);
    }

    [Theory]
    [InlineData("Place", "", "locks.AdvisoryLockAsync(\"report\", \"1\", ct)")]
    [InlineData("Place", "[Idempotent]", "locks.Find(1, RowLockMode.NoKeyUpdate)")]
    [InlineData("Changed", "[ConsumeEvent]", "locks.AdvisoryLockAsync(\"report\", \"1\", ct)")]
    [InlineData("Place", "[NoTransaction]", "locks.BeginAsync(); locks.AdvisoryLockAsync(\"report\", \"1\", ct)")]
    [InlineData("Read", "", "locks.Lock(\"report\")")]
    public void ALockWhereATransactionHoldsIt_IsNotReported(string request, string attributes, string call) {
        var result = Run(LockingHandler(attributes, request, call));

        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void IrrelevantEdit_ReusesHandlerOutputs() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new HandlerRegistrationGenerator(),
            Handler("[Exclusive(\"settlement\", nameof(Place.SettlementId)), Exclusive(\"ledger\")]"),
            "Handlers");
    }

    private static string Handler(string attributes, string request = "Place") {
        var signature = request == "Changed"
            ? "IHandler<Changed> { public ValueTask<Result> HandleAsync(Changed request, CancellationToken ct) => ValueTask.FromResult(Result.Success()); }"
            : $"IHandler<{request}, Result<int>> {{ public ValueTask<Result<int>> HandleAsync({request} request, CancellationToken ct) => ValueTask.FromResult(Result<int>.Success(1)); }}";
        return Preamble + $"    {attributes}\n    public sealed class SubjectHandler : {signature}\n}}\n";
    }

    // A handler that calls a lock API on a stand-in with the names and shapes of the session's.
    private static string LockingHandler(string attributes, string request, string call) {
        var (signature, success) = request == "Changed"
            ? ($"IHandler<Changed>", "Result.Success()")
            : ($"IHandler<{request}, Result<int>>", "Result<int>.Success(1)");
        var resultType = request == "Changed" ? "Result" : "Result<int>";
        return Preamble +
               $$"""
                     public sealed class Locks {
                         public ValueTask AdvisoryLockAsync(string scope, string key, CancellationToken ct) => default;
                         public ValueTask AdvisoryLockAllAsync(string scope, string[] keys, CancellationToken ct) => default;
                         public ValueTask BeginAsync() => default;
                         public int? Find(int id, RowLockMode mode) => id;
                         public void Lock(string name) { }
                     }

                     {{attributes}}
                     public sealed class SubjectHandler(Locks locks) : {{signature}} {
                         public async ValueTask<{{resultType}}> HandleAsync({{request}} request, CancellationToken ct) {
                             {{call}};
                             await Task.Yield();
                             return {{success}};
                         }
                     }
                 }

                 """;
    }

    // Runs the handler generator (with the module skeleton the module services generator adds in a real build) and
    // asserts the source and everything generated compile, unless the test expects an error.
    private static GeneratorDriverRunResult Run(string source, bool expectErrors = false) {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "ExclusiveGeneratorTests",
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

    // The test's own copy of the request's member names, for nameof in the inline data.
    private sealed record Place(string? Note, Guid? Maybe, DateTime When, object Total);
}
