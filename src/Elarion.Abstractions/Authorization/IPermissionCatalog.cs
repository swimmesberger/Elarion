namespace Elarion.Abstractions.Authorization;

/// <summary>
/// The runtime view of the compile-time-discovered catalog of authorization requirements declared across the
/// application's handlers — the permission every operation requires by its name (ADR-0141), every
/// <c>[RequirePermission(resource, verb)]</c>/<c>[DeclarePermission]</c> and every <c>[RequireRole("…")]</c> —
/// grouped by owning <c>[AppModule]</c>, by <c>resource</c>, by <c>verb</c>, and by query or command. It lets
/// startup code enumerate the full set instead of hand-maintaining a central list, so adding a guarded handler
/// contributes its permission to seeding and policy automatically, with no central edit.
/// </summary>
/// <remarks>
/// Populated by the Elarion source generators: each module registers one <see cref="PermissionCatalogModule"/>
/// (gated by module enablement) through its generated <c>ConfigureDefaultServices</c>, and this catalog aggregates
/// every registered instance — so it spans referenced module assemblies, not just the host. Resolve it from DI.
/// For compile-time use (e.g. static role-policy declarations) reference the generated <c>ElarionPermissions</c>
/// static instead.
/// </remarks>
/// <example>
/// <code>
/// // Seed permission claims onto roles without a hand-kept Permissions.All list:
/// foreach (var permission in catalog.Permissions)
///     await EnsureRoleClaimAsync(adminRole, "permission", permission);
/// </code>
/// </example>
public interface IPermissionCatalog {
    /// <summary>All distinct composed permission strings (<c>{resource}.{verb}</c>), ordinally sorted.</summary>
    IReadOnlyList<string> Permissions { get; }

    /// <summary>All distinct role names across enabled modules, ordinally sorted.</summary>
    IReadOnlyList<string> Roles { get; }

    /// <summary>Permission strings grouped by their <c>resource</c> (Kubernetes "all verbs on a resource").</summary>
    IReadOnlyDictionary<string, IReadOnlyList<string>> ByResource { get; }

    /// <summary>Permission strings grouped by their <c>verb</c> (Kubernetes "this verb across all resources").</summary>
    IReadOnlyDictionary<string, IReadOnlyList<string>> ByVerb { get; }

    /// <summary>The permissions a query requires (its request is an <c>IQuery</c>): "may read everything".</summary>
    IReadOnlyList<string> Queries { get; }

    /// <summary>The permissions any other operation requires: "may write everything".</summary>
    IReadOnlyList<string> Commands { get; }

    /// <summary>The per-module breakdown, ordered by module name.</summary>
    IReadOnlyList<PermissionCatalogModule> Modules { get; }

    /// <summary>
    /// The permission sets the enabled modules declare (<see cref="PermissionSetAttribute"/>, ADR-0217), ordered by id:
    /// what an administration screen offers to grant, with each set's label, description and permissions.
    /// </summary>
    IReadOnlyList<PermissionSetEntry> PermissionSets { get; }
}

/// <summary>
/// A single module's contribution to the <see cref="IPermissionCatalog"/>: the permissions (each with its
/// <c>resource</c>/<c>verb</c>) and role names its handlers declare. The Elarion generator registers one instance
/// per module (gated by module enablement); <see cref="IPermissionCatalog"/> aggregates every registered instance.
/// </summary>
public sealed record PermissionCatalogModule {
    /// <summary>The owning module name (the <c>[AppModule]</c> name).</summary>
    public required string Module { get; init; }

    /// <summary>The distinct permissions declared by this module's handlers, ordered by composed value.</summary>
    public required IReadOnlyList<PermissionCatalogEntry> Permissions { get; init; }

    /// <summary>The distinct role names declared by this module's handlers, ordinally sorted.</summary>
    public required IReadOnlyList<string> Roles { get; init; }

    /// <summary>The permissions this module's queries require, ordinally sorted.</summary>
    public IReadOnlyList<string> Queries { get; init; } = [];

    /// <summary>The permissions this module's other operations (commands) require, ordinally sorted.</summary>
    public IReadOnlyList<string> Commands { get; init; } = [];

    /// <summary>The permission sets this module declares, ordered by id.</summary>
    public IReadOnlyList<PermissionSetEntry> PermissionSets { get; init; } = [];
}

/// <summary>A permission set a module declares (<see cref="PermissionSetAttribute"/>), as the catalog lists it.</summary>
public sealed record PermissionSetEntry {
    /// <summary>The set's id, <c>{module}:{name}</c> (<c>timeTracking:bookTime</c>): the value a grant names.</summary>
    public required string Id { get; init; }

    /// <summary>The declaring module's name (<c>TimeTracking</c>).</summary>
    public required string Module { get; init; }

    /// <summary>The set's name within its module (<c>bookTime</c>).</summary>
    public required string Name { get; init; }

    /// <summary>What an administrator reads ("Book time").</summary>
    public required string Label { get; init; }

    /// <summary>What the set lets a caller do; <see langword="null"/> for none.</summary>
    public string? Description { get; init; }

    /// <summary>The permissions the set holds, ordinally sorted.</summary>
    public required IReadOnlyList<string> Permissions { get; init; }
}

/// <summary>A permission decomposed into its <c>resource</c> and <c>verb</c>, with the composed claim string.</summary>
public sealed record PermissionCatalogEntry {
    /// <summary>
    /// The composed permission string (e.g. <c>"properties.read"</c>, or an operation's name such as
    /// <c>"invoices.create"</c>) — the value seeded as a claim.
    /// </summary>
    public required string Permission { get; init; }

    /// <summary>
    /// The resource part (e.g. <c>"properties"</c>): the prefix up to the last dot, empty for an operation name
    /// without a dot.
    /// </summary>
    public required string Resource { get; init; }

    /// <summary>The verb part (e.g. <c>"read"</c>).</summary>
    public required string Verb { get; init; }
}
