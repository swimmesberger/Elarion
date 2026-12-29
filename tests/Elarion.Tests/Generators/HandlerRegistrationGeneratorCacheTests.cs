using Elarion.Generators;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// Incrementality contract for <see cref="HandlerRegistrationGenerator"/> (ADR-0006): the per-node candidate
/// stage must stay cached for untouched files, and an irrelevant edit must never re-emit.
/// </summary>
public sealed class HandlerRegistrationGeneratorCacheTests {
    private const string Source =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Modules;


        namespace Sample.App {
            [AppModule("App")]
            public static class AppModule { }

            public sealed record PingCommand(int Id, [property: UploadLimits(MaxBytes = 10)] UploadedFile? File = null)
                : ICommand;
            public sealed record PingResponse(string Name);

            public sealed class PingHandler : IHandler<PingCommand, Result<PingResponse>> {
                public ValueTask<Result<PingResponse>> HandleAsync(PingCommand request, CancellationToken ct) =>
                    ValueTask.FromResult(Result<PingResponse>.Success(new PingResponse("pong")));
            }

            public enum RecordKind { [Elarion.Abstractions.Authorization.PermissionResource("records")] Record }

            public sealed record FieldsQuery(RecordKind Kind) : IQuery;

            // A member-scoped permission keeps the binding discovery in the cached handler model.
            [Elarion.Abstractions.Authorization.RequirePermissionFor(nameof(FieldsQuery.Kind), "read")]
            public sealed class FieldsHandler : IHandler<FieldsQuery, Result<PingResponse>> {
                public ValueTask<Result<PingResponse>> HandleAsync(FieldsQuery request, CancellationToken ct) =>
                    ValueTask.FromResult(Result<PingResponse>.Success(new PingResponse("fields")));
            }

            // A queue's batch keeps the queue in the cached handler model.
            [Elarion.Abstractions.Queues.Queue("app.pings")]
            public sealed record PingMessage(int Id);

            public sealed class PingConsumer : IHandler<Elarion.Abstractions.Queues.Batch<PingMessage>, Result<PingResponse>> {
                public ValueTask<Result<PingResponse>> HandleAsync(Elarion.Abstractions.Queues.Batch<PingMessage> batch, CancellationToken ct) =>
                    ValueTask.FromResult(Result<PingResponse>.Success(new PingResponse("queue")));
            }

            public interface IPricingService { }

            // A [Service] with a declared scope keeps the ServiceScopeFacts provider (ELSG011/012 input,
            // ADR-0066) populated so the cache assertions exercise it.
            [Service(typeof(IPricingService), Scope = ServiceScope.Singleton)]
            public sealed class PricingService : IPricingService { }
        }
        """;

    [Fact]
    public void ReusesOutputsAfterIrrelevantEdit() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new HandlerRegistrationGenerator(),
            Source,
            "HandlerCandidateNodes",
            "HandlerCandidates",
            "VariantContracts",
            "NoRetryPolicies",
            "ServiceScopeFacts",
            "Handlers",
            "HandlerModuleAggregation",
            "CacheTags",
            "UploadLimitsSites",
            "UploadLimitsCheck");
    }

    [Fact]
    public void DiscoveryStaysCached_WhenAnUnrelatedFileChanges() {
        // The strict form: candidate discovery is per-node, so editing another file must not re-bind the
        // handler's file at all (reason Cached, not merely Unchanged). The "Handlers" resolution stage is
        // deliberately excluded — it combines the compilation to keep cross-file [HandlerDecorator]/[Require*]
        // state fresh, re-running (cheaply, over known handlers only) with an equal, emission-cached output.
        GeneratorCacheAssert.ReusesDiscoveryAfterUnrelatedFileEdit(
            new HandlerRegistrationGenerator(),
            Source,
            "HandlerCandidateNodes",
            "HandlerCandidates",
            "VariantContracts",
            "NoRetryPolicies",
            "ServiceScopeFacts");
    }
}
