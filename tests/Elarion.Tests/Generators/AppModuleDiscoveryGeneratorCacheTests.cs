using Elarion.Generators;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// Incrementality contract for <see cref="AppModuleDiscoveryGenerator"/> (ADR-0006): module discovery is
/// per-node, and the fully-built bootstrapper output is value-equatable — so an edit that changes no module,
/// manifest, trigger, or sibling probe never rebuilds (or re-parses) the emitted bootstrapper.
/// </summary>
public sealed class AppModuleDiscoveryGeneratorCacheTests {
    private const string Source =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Modules;
        using Elarion.AspNetCore;
        using Microsoft.AspNetCore.Routing;


        namespace Sample.App {
            [AppModule("App")]
            public static class AppModule { }

            [ModuleEndpoints("App")]
            public static class AppWebEndpoints {
                public static void MapEndpoints(IEndpointRouteBuilder endpoints) { }
            }

            public sealed record PingCommand(int Id) : ICommand;
            public sealed record PingResponse(string Name);

            [HttpEndpoint("ping")]
            [Operation("app.ping")]
            public sealed class PingHandler : IHandler<PingCommand, Result<PingResponse>> {
                public ValueTask<Result<PingResponse>> HandleAsync(PingCommand request, CancellationToken ct) =>
                    ValueTask.FromResult(Result<PingResponse>.Success(new PingResponse("pong")));
            }

            // Not an operation: its client contract (ADR-0219) runs through the same two stages.
            public sealed record ExportQuery(int Id) : IQuery;

            [HttpEndpoint("export")]
            public sealed class ExportHandler : IHandler<ExportQuery, Result<PingResponse>> {
                public ValueTask<Result<PingResponse>> HandleAsync(ExportQuery request, CancellationToken ct) =>
                    ValueTask.FromResult(Result<PingResponse>.Success(new PingResponse("export")));
            }

            public enum RecordKind { [Elarion.Abstractions.Authorization.PermissionResource("records")] Record }

            public sealed record FieldsQuery(RecordKind Kind) : IQuery;

            // A member-scoped permission keeps the root-namespace input of the client metadata stage populated.
            [Operation("app.fields")]
            [Elarion.Abstractions.Authorization.RequirePermissionFor(nameof(FieldsQuery.Kind), "read", AnyOf = ["settings.read"])]
            public sealed class FieldsHandler : IHandler<FieldsQuery, Result<PingResponse>> {
                public ValueTask<Result<PingResponse>> HandleAsync(FieldsQuery request, CancellationToken ct) =>
                    ValueTask.FromResult(Result<PingResponse>.Success(new PingResponse("fields")));
            }
        }
        """;

    [Fact]
    public void ReusesOutputsAfterIrrelevantEdit() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new AppModuleDiscoveryGenerator(),
            Source,
            "BootstrapperModules",
            "BootstrapperModuleEndpoints",
            "BootstrapperHttpEndpoints",
            "BootstrapperRpcMethods",
            "BootstrapperRpcErrorScopes",
            "BootstrapperHttpContractScopes",
            "BootstrapperResourceFilters",
            "BootstrapperSiblings",
            "BootstrapperModuleReads",
            "Bootstrapper");
    }

    [Fact]
    public void BootstrapperStaysCached_WhenAnUnrelatedFileChanges() {
        // The strict form: every input of the final model either is per-node cached (modules, manifests,
        // [ModuleEndpoints] contributors, transport handlers, resource filters) or projects to an equal small
        // value (trigger, sibling probes, root namespace), so the expensive collect + topological-sort +
        // BuildSource stage must not re-run at all for an unrelated-file edit.
        GeneratorCacheAssert.ReusesDiscoveryAfterUnrelatedFileEdit(
            new AppModuleDiscoveryGenerator(),
            Source,
            "BootstrapperModules",
            "BootstrapperModuleEndpoints",
            "BootstrapperHttpEndpoints",
            "BootstrapperRpcMethods",
            "BootstrapperResourceFilters",
            "Bootstrapper");
    }
}
