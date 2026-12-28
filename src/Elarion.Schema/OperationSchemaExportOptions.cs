using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Features;
using Elarion.Abstractions.Modules;

namespace Elarion.Schema;

/// <summary>
/// Optional inputs for <see cref="OperationSchemaExporter.Generate(Elarion.Abstractions.Dispatch.OperationDispatcher, System.Text.Json.JsonSerializerOptions?, OperationSchemaExportOptions?)"/> beyond the operations — the
/// application's <b>capability vocabulary</b> (module names, the client-exposed feature flags each declares, and the
/// permission/role catalog), exported as the schema's <c>capabilities</c> block so client generators can emit
/// typed constants instead of stringly-typed lookups. See <c>ADR-0032</c>.
/// </summary>
/// <remarks>
/// Every input is optional and resolved from the host's DI container by the schema-generation tool: the manifest
/// when the host calls <c>AddElarionSession</c>; the feature-flag catalog when any enabled module declares a flag;
/// the permission catalog when the host calls <c>AddElarionAuthorization</c>. When neither is present the exported schema is
/// byte-identical to one generated without options. Only <b>enabled</b> modules contribute (the same gating the
/// exported methods already follow), and the catalog aggregates only enabled modules by construction.
/// </remarks>
public sealed record OperationSchemaExportOptions {
    /// <summary>The module map (<c>GetClientCapabilityManifest()</c>).</summary>
    public ClientCapabilityManifest? ClientCapabilities { get; init; }

    /// <summary>
    /// The declared feature flags; each enabled module's <c>ExposeToClient</c> flags become that module's
    /// <c>features</c> in the capability vocabulary. The catalog already holds only enabled modules' flags.
    /// </summary>
    public IFeatureFlagCatalog? FeatureFlags { get; init; }

    /// <summary>The aggregated permission/role catalog declared by handler attributes.</summary>
    public IPermissionCatalog? PermissionCatalog { get; init; }

    /// <summary>
    /// The sections the registered contributors add to the capability snapshot, exported with the JSON schema of their
    /// payloads as the vocabulary's <c>sections</c> (ADR-0274). They belong to the host, so the schema of one module lists
    /// none. Absent or empty, the member is omitted.
    /// </summary>
    public IReadOnlyList<ClientSnapshotSection>? SnapshotSections { get; init; }

    /// <summary>
    /// The declared client-event topics (<c>AddElarionClientEvents</c>), exported as the schema's
    /// <c>events</c> block so the TypeScript generator can emit a typed subscription client (ADR-0043).
    /// Absent or empty, the block is omitted and the schema stays byte-identical.
    /// </summary>
    public ClientEventTopicManifest? ClientEventTopics { get; init; }

    /// <summary>
    /// The constants the enabled modules export (<c>[ClientConstants]</c>, registered by each module's generated
    /// services), written as the schema's <c>constants</c> block (ADR-0100). Absent or empty, the block is omitted.
    /// </summary>
    public IReadOnlyList<ModuleClientConstants>? ClientConstants { get; init; }

    /// <summary>
    /// The handler type of each method, keyed by its request type (the registered <c>HandlerMetadata</c>). The export
    /// reads a method's <c>[RequestPreset]</c> fields and the sort keys of the sort map (<c>SortMap</c> or
    /// <c>SqlSortMap</c>) its handler declares from it (ADR-0100). Absent, or without an entry for a method, the method
    /// exports neither.
    /// </summary>
    public IReadOnlyDictionary<Type, Type>? HandlerTypes { get; init; }

    /// <summary>
    /// The <c>[HttpEndpoint]</c> operations the operation wire does not carry, carried by their route alone (ADR-0219,
    /// ADR-0245), read off the routes the host mapped with
    /// <c>HttpEndpointContracts.Read</c> of <c>Elarion.AspNetCore</c>: this package does not reference ASP.NET. They are
    /// written as the schema's <c>endpoints</c> block, from which the TypeScript generator emits <c>http-client.ts</c>.
    /// Absent or empty, the block is omitted.
    /// </summary>
    public IReadOnlyList<HttpEndpointContract>? HttpEndpoints { get; init; }

    /// <summary>
    /// The path the host mapped the operations at (<c>MapElarionOperations</c>, ADR-0161), written as the schema's
    /// <c>prefix</c>: the generated client's default URL. <see langword="null"/> omits it, and the client assumes
    /// <c>/rpc</c>.
    /// </summary>
    public string? Prefix { get; init; }

    /// <summary>
    /// The composed modules that come in a package, each with the package's id, written as the schema's <c>packages</c>
    /// (ADR-0315). Absent or empty, or in the schema of one module, the member is omitted.
    /// </summary>
    public IReadOnlyDictionary<string, string>? ModulePackages { get; init; }

    /// <summary>
    /// The module to export alone (ADR-0162): its operations and HTTP endpoints, its feature flags, its permissions and roles and its
    /// constants, and the schema's <c>module</c> naming it. <see langword="null"/> exports every module. The client-event
    /// topics carry no module and are exported whole.
    /// </summary>
    public string? Module { get; init; }
}
