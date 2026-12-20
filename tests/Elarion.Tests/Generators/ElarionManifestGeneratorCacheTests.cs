using Elarion.Generators;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// Incrementality contract for <see cref="ElarionManifestGenerator"/> (ADR-0006): every discovery is per-node,
/// diagnostics flow as value-equatable <c>DiagnosticInfo</c> (never raw <c>Diagnostic</c>s, which pin syntax
/// trees), and the fully-built manifest output is value-equatable — so an edit that changes no discovered
/// entry never rebuilds the emitted manifest.
/// </summary>
public sealed class ElarionManifestGeneratorCacheTests {
    private const string Source =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Modules;
        using Elarion.AspNetCore;
        using Microsoft.AspNetCore.Routing;

        namespace Sample.Manifest {
            [AppModule("Manifest")]
            public static class ManifestModule { }

            [ModuleEndpoints("Manifest")]
            public static class ManifestWebEndpoints {
                public static void MapEndpoints(IEndpointRouteBuilder endpoints) { }
            }

            [HttpEndpoint("manifest")]
            [Operation("manifest.get")]
            [RequirePermission("manifests", "read")]
            public sealed class GetManifest : IHandler<GetManifest.Query, Result<GetManifest.Response>> {
                public sealed record Query : IQuery { public required System.Guid Id { get; init; } }
                public sealed record Response(string Name);
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response("manifest"));
            }

            // Not an operation: its client contract (ADR-0219) runs through the same two stages.
            [HttpEndpoint("manifest/export")]
            public sealed class ExportManifest : IHandler<ExportManifest.Query, Result<GetManifest.Response>> {
                public sealed record Query : IQuery;
                public ValueTask<Result<GetManifest.Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<GetManifest.Response>>(new GetManifest.Response("export"));
            }

            public enum ManifestKind { [PermissionResource("manifests")] Manifest }

            // A member-scoped permission keeps the root-namespace input of the client metadata stage populated.
            [Operation("manifest.fields")]
            [RequirePermissionFor(nameof(ListFields.Query.Kind), Verbs.Read, AnyOf = [ElarionPermissions.Settings.Read])]
            public sealed class ListFields : IHandler<ListFields.Query, Result<GetManifest.Response>> {
                public sealed record Query(ManifestKind Kind) : IQuery;
                public ValueTask<Result<GetManifest.Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<GetManifest.Response>>(new GetManifest.Response("fields"));
            }
        }
        """;

    [Fact]
    public void ReusesOutputsAfterIrrelevantEdit() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new ElarionManifestGenerator(),
            Source,
            "ManifestModules",
            "ManifestModuleEndpoints",
            "ManifestHttpEndpoints",
            "ManifestRpcMethods",
            "ManifestHttpContractScopes",
            "ManifestResourceFilters",
            "ManifestPermissions",
            "ManifestRoles",
            "ManifestFeatureVariants",
            "ManifestConfigurationVariants",
            "Manifest");
    }

    [Fact]
    public void ManifestStaysCached_WhenAnUnrelatedFileChanges() {
        // The strict form: every discovery is per-node cached, so the collect + encode + emit stage must not
        // re-run at all for an unrelated-file edit.
        GeneratorCacheAssert.ReusesDiscoveryAfterUnrelatedFileEdit(
            new ElarionManifestGenerator(),
            Source,
            "ManifestModules",
            "ManifestModuleEndpoints",
            "ManifestHttpEndpoints",
            "ManifestRpcMethods",
            "Manifest");
    }
}
