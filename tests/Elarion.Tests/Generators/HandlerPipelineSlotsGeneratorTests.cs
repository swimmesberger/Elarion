using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// The fixed stages and named slots of the handler pipeline (ADR-0146, spec 0019): which handlers get the transaction
/// stage, where host-wide decorators attach in the host and in the assemblies it references, and the decorator
/// diagnostics.
/// </summary>
public sealed class HandlerPipelineSlotsGeneratorTests {
    private const string Preamble =
        """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Idempotency;
        using Elarion.Abstractions.Messaging;
        using Elarion.Abstractions.Modules;
        using Elarion.Abstractions.Pipeline;

        """;

    private const string Handlers =
        """
            [AppModule("App")]
            public static class AppModule { }

            public sealed record Place(int Id) : ICommand;
            public sealed class PlaceHandler : IHandler<Place, Result<int>> {
                public ValueTask<Result<int>> HandleAsync(Place request, CancellationToken ct) => ValueTask.FromResult(Result<int>.Success(1));
            }

            public sealed record Read(int Id) : IQuery;
            public sealed class ReadHandler : IHandler<Read, Result<int>> {
                public ValueTask<Result<int>> HandleAsync(Read request, CancellationToken ct) => ValueTask.FromResult(Result<int>.Success(1));
            }

            public sealed record Notify(int Id) : ICommand;
            [NoTransaction]
            public sealed class NotifyHandler : IHandler<Notify, Result<int>> {
                public ValueTask<Result<int>> HandleAsync(Notify request, CancellationToken ct) => ValueTask.FromResult(Result<int>.Success(1));
            }

            public sealed record Pay(int Id) : ICommand;
            [Idempotent]
            public sealed class PayHandler : IHandler<Pay, Result<int>> {
                public ValueTask<Result<int>> HandleAsync(Pay request, CancellationToken ct) => ValueTask.FromResult(Result<int>.Success(1));
            }

            public sealed record Shipped(int Id) : IIntegrationEvent;
            public sealed class OnShipped : IHandler<Shipped> {
                public ValueTask<Result> HandleAsync(Shipped request, CancellationToken ct) => ValueTask.FromResult(Result.Success());
            }

            [AllowDuplicates]
            public sealed class OnShippedAgain : IHandler<Shipped> {
                public ValueTask<Result> HandleAsync(Shipped request, CancellationToken ct) => ValueTask.FromResult(Result.Success());
            }

            public sealed record Changed(int Id) : IDomainEvent;
            public sealed class OnChanged : IHandler<Changed> {
                public ValueTask<Result> HandleAsync(Changed request, CancellationToken ct) => ValueTask.FromResult(Result.Success());
            }
        """;

    private const string TransactionStage = "new global::Elarion.Pipeline.TransactionDecorator<";

    [Fact]
    public void TheTransactionStage_WrapsACommand_AndAnInboxFreeConsumer_ButNoOtherHandler() {
        var result = Run(Preamble + "namespace Sample.App {\n" + Handlers + "\n}");

        Generated(result, "PlaceHandler").Should().Contain(TransactionStage)
            // Soft: a host without a unit of work still runs the command (decision 7 adds the start check).
            .And.Contain("if (sp.GetService<global::Elarion.Abstractions.Pipeline.IUnitOfWork>() is { } __unitOfWork)")
            .And.Contain("PipelineStep(typeof(global::Elarion.Pipeline.TransactionDecorator<,>), true)");
        Generated(result, "OnShippedAgain").Should().Contain(TransactionStage);
        // A query owns no unit of work, [NoTransaction] opts out, idempotency owns its own, and a domain consumer runs
        // inside its publisher's.
        Generated(result, "ReadHandler").Should().NotContain("TransactionDecorator");
        Generated(result, "NotifyHandler").Should().NotContain("TransactionDecorator");
        Generated(result, "PayHandler").Should().NotContain("TransactionDecorator");
        Generated(result, "OnChanged").Should().NotContain("TransactionDecorator");
    }

    [Fact]
    public void Spec0127_FR004_AConsumer_RunsInTheTransactionOfItsMessage_AndInTheInboxOtherwise() {
        var consumer = Generated(Run(Preamble + "namespace Sample.App {\n" + Handlers + "\n}"), "OnShipped");

        const string message = "if (sp.GetService<global::Elarion.Abstractions.Queues.IMessageContext>() is { MessageId: not null })";
        const string completion = "new global::Elarion.Pipeline.MessageCompletionDecorator<";
        const string inbox = "else if (sp.GetService<global::Elarion.Abstractions.Idempotency.IIdempotencyStore>() is { } __inboxStore)";
        consumer.Should().Contain(message).And.Contain(completion).And.Contain(inbox);
        var order = new[] { message, completion, TransactionStage, inbox }
            .Select(part => consumer.IndexOf(part, StringComparison.Ordinal));
        order.Should().BeInAscendingOrder();
    }

    [Fact]
    public void Spec0127_FR004_AConsumerWithoutATransaction_HasNoTransactionStage_AndKeepsItsInbox() {
        var result = Run(Preamble + "namespace Sample.App {\n" + Handlers + """

            [NoTransaction]
            public sealed class CallCarrier : IHandler<Shipped> {
                public ValueTask<Result> HandleAsync(Shipped request, CancellationToken ct) => ValueTask.FromResult(Result.Success());
            }
        }
        """);

        Generated(result, "CallCarrier").Should().NotContain("TransactionDecorator").And.NotContain("MessageCompletionDecorator")
            .And.Contain("IdempotencyDecorator");
    }

    [Fact]
    public void Spec0088_FR024_TheStagesThatOwnAUnitOfWork_AreGivenTheScopesAfterCommitQueue() {
        // The queue is a field of the scoped AfterCommitWork (ADR-0247): resolved once per chain, before the stages,
        // and handed to every stage that discards what a rolled-back run enqueued.
        const string queue = "var __afterCommitWork = sp.GetService<global::Elarion.Pipeline.AfterCommitWork>();";
        var result = Run(Preamble + "namespace Sample.App {\n" + Handlers + "\n}");

        var place = Generated(result, "PlaceHandler");
        place.Should().Contain(queue).And.Contain(
            "sp.GetService<global::Elarion.Pipeline.TransactionOptions>(),\n                        __afterCommitWork);");
        place.IndexOf(queue, StringComparison.Ordinal)
            .Should().BeLessThan(place.IndexOf(TransactionStage, StringComparison.Ordinal));
        Generated(result, "PayHandler").Should().Contain(queue).And.Contain(
            "sp.GetService<global::Elarion.Pipeline.TransactionOptions>(),\n                    __afterCommitWork);");
    }

    [Fact]
    public void TheInnerSlot_IsInsideTheTransaction_AndTheAdmittedSlotOutsideIt() {
        var result = Run(Preamble + "namespace Sample.App {\n" + Handlers + """

                                                                                                 [HandlerDecorator(PipelineSlot.Inner)]
                                                                                                 public sealed class InnerDecorator<TRequest, TResponse>(IHandler<TRequest, TResponse> inner) : IHandler<TRequest, TResponse> {
                                                                                                     public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) => inner.HandleAsync(request, ct);
                                                                                                 }

                                                                                                 [HandlerDecorator(PipelineSlot.Admitted)]
                                                                                                 public sealed class AdmittedDecorator<TRequest, TResponse>(IHandler<TRequest, TResponse> inner) : IHandler<TRequest, TResponse> {
                                                                                                     public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) => inner.HandleAsync(request, ct);
                                                                                                 }
                                                                                             }
                                                                                             """);
        var place = Generated(result, "PlaceHandler");

        var inner = place.IndexOf("new global::Sample.App.InnerDecorator<", StringComparison.Ordinal);
        var transaction = place.IndexOf(TransactionStage, StringComparison.Ordinal);
        var admitted = place.IndexOf("new global::Sample.App.AdmittedDecorator<", StringComparison.Ordinal);
        inner.Should().BePositive();
        transaction.Should().BeGreaterThan(inner);
        admitted.Should().BeGreaterThan(transaction);
    }

    [Fact]
    public void AHandlerOutsideTheHost_AsksTheHostsContributor_AtEverySlot() {
        var result = Run(Preamble + "namespace Sample.App {\n" + Handlers + "\n}");
        var place = Generated(result, "PlaceHandler");

        place.Should().Contain(
            "private static global::Elarion.Pipeline.HandlerPipelineContributionCache<global::Sample.App.Place, global::Elarion.Abstractions.Result<int>>? __hostContribution;");
        place.Should().Contain(
            "var __host = global::Elarion.Pipeline.HandlerPipelineContributions.Resolve(sp, __handlerMetadata, ref __hostContribution);");
        foreach (var slot in new[] { "Inner", "Admitted", "Outer" })
            place.Should().Contain(
                $"if (__host is not null) handler = __host.Decorate(global::Elarion.Abstractions.Pipeline.PipelineSlot.{slot}, handler, sp, __steps);");
    }

    [Fact]
    public void InTheHost_AHostWideDecorator_AttachesDirectly_OutsideTheAssemblysOwnInItsSlot() {
        var result = Run(Preamble + """
                                    namespace Sample.App {
                                    """ + Handlers + """

                                                         [HandlerDecorator(PipelineSlot.Outer, Order = -5)]
                                                         public sealed class OwnDecorator<TRequest, TResponse>(IHandler<TRequest, TResponse> inner) : IHandler<TRequest, TResponse> {
                                                             public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) => inner.HandleAsync(request, ct);
                                                         }
                                                     }

                                                     namespace Sample.Host {
                                                         [HandlerDecorator(PipelineSlot.Outer, HostWide = true, Order = 10)]
                                                         public sealed class HostDecorator<TRequest, TResponse>(IHandler<TRequest, TResponse> inner) : IHandler<TRequest, TResponse> {
                                                             public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) => inner.HandleAsync(request, ct);
                                                         }
                                                     }
                                                     """, host: true);
        var place = Generated(result, "PlaceHandler");

        // The host asks no contributor: its own host-wide decorators are among the handler's decorators.
        place.Should().NotContain("__host");
        // A host-wide decorator runs outside the assembly's own of its slot, whatever their orders.
        var own = place.IndexOf("new global::Sample.App.OwnDecorator<", StringComparison.Ordinal);
        var host = place.IndexOf("new global::Sample.Host.HostDecorator<", StringComparison.Ordinal);
        own.Should().BePositive();
        host.Should().BeGreaterThan(own);
        result.Diagnostics.Should().NotContain(d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void AHostWideDecorator_OutsideTheHost_IsReported() {
        var result = Run(Preamble + """
                                    namespace Sample.App {
                                        [HandlerDecorator(PipelineSlot.Outer, HostWide = true)]
                                        public sealed class HostDecorator<TRequest, TResponse>(IHandler<TRequest, TResponse> inner) : IHandler<TRequest, TResponse> {
                                            public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) => inner.HandleAsync(request, ct);
                                        }
                                    """ + Handlers + "\n}");

        result.Diagnostics.Should().ContainSingle(d => d.Id == "ELPIPE007" && d.Severity == DiagnosticSeverity.Error);
        Generated(result, "PlaceHandler").Should().NotContain("HostDecorator");
    }

    [Fact]
    public void AConstrainedHostWideDecorator_IsReported_AndNeverAttached() {
        var result = Run(Preamble + """
                                    namespace Sample.App {
                                        [HandlerDecorator(PipelineSlot.Outer, HostWide = true)]
                                        public sealed class CommandsOnlyDecorator<TRequest, TResponse>(IHandler<TRequest, TResponse> inner)
                                            : IHandler<TRequest, TResponse> where TRequest : ICommand {
                                            public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) => inner.HandleAsync(request, ct);
                                        }
                                    """ + Handlers + "\n}", host: true);

        result.Diagnostics.Should().ContainSingle(d => d.Id == "ELPIPE006" && d.Severity == DiagnosticSeverity.Error);
        Generated(result, "PlaceHandler").Should().NotContain("CommandsOnlyDecorator");
    }

    [Theory]
    [InlineData("public abstract class Bad<TRequest, TResponse> : IHandler<TRequest, TResponse> { public abstract ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct); }")]
    [InlineData("public sealed class Bad<TRequest> : IHandler<TRequest, int> { public ValueTask<int> HandleAsync(TRequest request, CancellationToken ct) => default; }")]
    [InlineData("public sealed class Bad<TRequest, TResponse> { }")]
    [InlineData("public sealed class Bad<TRequest, TResponse> : IHandler<TRequest, Result<TResponse>> { public ValueTask<Result<TResponse>> HandleAsync(TRequest request, CancellationToken ct) => default; }")]
    public void AClassThatIsNoDecorator_IsReported(string declaration) {
        var result = Run(Preamble + "namespace Sample.App {\n[HandlerDecorator(PipelineSlot.Outer)]\n"
                         + declaration + "\n" + Handlers + "\n}");

        result.Diagnostics.Should().ContainSingle(d => d.Id == "ELPIPE005" && d.Severity == DiagnosticSeverity.Error);
        Generated(result, "PlaceHandler").Should().NotContain("Bad<");
    }

    [Fact]
    public void AHostWideStreamDecorator_IsReported() {
        var result = Run(Preamble + """
                                    namespace Sample.App {
                                        [HandlerDecorator(PipelineSlot.Outer, HostWide = true)]
                                        public sealed class StreamTap<TRequest, TItem>(IStreamHandler<TRequest, TItem> inner) : IStreamHandler<TRequest, TItem> {
                                            public ValueTask<Result<System.Collections.Generic.IAsyncEnumerable<TItem>>> HandleAsync(TRequest request, CancellationToken ct) =>
                                                inner.HandleAsync(request, ct);
                                        }
                                    """ + Handlers + "\n}", host: true);

        result.Diagnostics.Should().ContainSingle(d => d.Id == "ELPIPE005" && d.GetMessage().Contains("not streams"));
    }

    [Fact]
    public void ASingletonCommand_WithATransaction_IsReported() {
        var result = Run(Preamble + """
                                    namespace Sample.App {
                                        [AppModule("App")]
                                        public static class AppModule { }

                                        public sealed record Place(int Id) : ICommand;
                                        [Operation, HandlerScope(ServiceScope.Singleton)]
                                        [Elarion.Abstractions.Authorization.AllowAnonymous]
                                        public sealed class PlaceHandler : IHandler<Place, Result<int>> {
                                            public ValueTask<Result<int>> HandleAsync(Place request, CancellationToken ct) => ValueTask.FromResult(Result<int>.Success(1));
                                        }
                                    }
                                    """);

        result.Diagnostics.Should().ContainSingle(d => d.Id == "ELSG013" && d.GetMessage().Contains("[NoTransaction]"));
    }

    [Fact]
    public void Decorators_AreCachedAfterAnIrrelevantEdit() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new HandlerRegistrationGenerator(),
            Preamble + "namespace Sample.App {\n" + Handlers + """

                                                                                    [HandlerDecorator(PipelineSlot.Admitted)]
                                                                                    public sealed class AdmittedDecorator<TRequest, TResponse>(IHandler<TRequest, TResponse> inner) : IHandler<TRequest, TResponse> {
                                                                                        public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) => inner.HandleAsync(request, ct);
                                                                                    }
                                                                                }
                                                                                """,
            "HandlerDecorators", "Handlers");
    }

    // Runs the handler generator (with the module skeleton the module services generator adds in a real build) and
    // asserts the source and everything generated compile, unless a test expects a diagnostic.
    // A host is the application assembly (ADR-0152); the test compilation, a library, is one when the test says so.
    private static GeneratorDriverRunResult Run(string source, bool host = false) {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "HandlerPipelineSlotsGeneratorTests",
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: ct)],
            References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics(ct).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new HandlerRegistrationGenerator().AsSourceGenerator(), new ModuleDefaultServicesGenerator().AsSourceGenerator()],
            parseOptions: parseOptions,
            optionsProvider: host ? RootNamespaceOptions.Host : null);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, ct);
        var result = driver.GetRunResult();
        if (!result.Diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
            output.GetDiagnostics(ct).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .Should().BeEmpty();

        return result;
    }

    private static MetadataReference[] References() {
        return ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path))
            .ToArray();
    }

    private static string Generated(GeneratorDriverRunResult result, string handler) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), $"Sample_App_{handler}.g.cs",
                StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();
    }
}
