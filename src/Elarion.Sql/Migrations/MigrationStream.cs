using System.Reflection;

namespace Elarion.Migrations;

/// <summary>
/// A migration stream (ADR-0143): steps with a version sequence and a history of their own, kept in the stream's
/// schema. A module that declares its schema (<c>[AppModule("TimeTracking", Schema = "time_tracking")]</c>) gets one;
/// the generated bootstrapper registers it, so a host composes the module's migrations by referencing the module.
/// Every step that belongs to no stream is in the application's stream, whose history is the table of
/// <see cref="MigrationOptions.HistoryTableName"/> where the connection points, as before streams existed.
/// </summary>
/// <remarks>
/// <para>
/// All streams run on the plan's one connection under its one lock: those with <see cref="RunsFirst"/>, then the others in
/// dependency order (<see cref="DependsOn"/>, ties by ordinal name), the application's stream last, each stream's steps in
/// its own version order. Versions are compared only within a stream, so two streams may use the same version.
/// </para>
/// <para>
/// A step belongs to the stream whose <see cref="Scopes"/> contain where it comes from: a SQL script by its assembly
/// and resource name, a code step by its type, an EF Core step by its <c>DbContext</c>. The embedded <c>.sql</c>
/// resources inside a stream's scopes are discovered without an <see cref="MigrationOptions.AddScripts"/> call.
/// </para>
/// </remarks>
public sealed record MigrationStream {
    /// <summary>The stream's name: the module's name for a module stream. Unique in the plan.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// The schema the stream's history lives in (<c>time_tracking.elarion_schema_history</c> on PostgreSQL), created
    /// when missing. SQLite has no schemas: there the history table is named <c>{schema}_{table}</c>.
    /// <see langword="null"/> keeps the history where the connection points, which needs a
    /// <see cref="HistoryTableName"/> of its own. A plain identifier.
    /// </summary>
    public string? Schema { get; init; }

    /// <summary>
    /// The name of the stream's history table; <see langword="null"/> takes
    /// <see cref="MigrationOptions.HistoryTableName"/>. Every stream's history needs a place of its own: a schema of
    /// its own, or a table name of its own.
    /// </summary>
    public string? HistoryTableName { get; init; }

    /// <summary>
    /// The streams that run before this one: for a module, the modules it depends on that have a stream, as the
    /// generators derived them (ADR-0140). A name no stream of the plan carries is ignored.
    /// </summary>
    public IReadOnlyList<string> DependsOn { get; init; } = [];

    /// <summary>
    /// Whether the stream runs before every stream that does not say so: for one that creates what the steps of any module
    /// may use, such as a function, so that no module has to name it in <see cref="DependsOn"/>. Several of them run in
    /// dependency order among themselves. The default is <see langword="false"/>.
    /// </summary>
    public bool RunsFirst { get; init; }

    /// <summary>
    /// The relations of the stream's schema that the module publishes as its read surface (ADR-0171), each
    /// <c>schema.name</c>, as its <c>[ReadSurface]</c> declares them; other modules may read them and nothing else of the
    /// schema. Empty for a module that publishes none and for the application's stream.
    /// </summary>
    public IReadOnlyList<string> ReadSurface { get; init; } = [];

    /// <summary>
    /// Where the stream's steps come from. For a module: its own assembly under its namespace, and each of its
    /// parts as a whole.
    /// </summary>
    public IReadOnlyList<MigrationStreamScope> Scopes { get; init; } = [];

    /// <summary>
    /// The set of steps the stream belongs to (ADR-0160): <see cref="MigrationStore.Tenant"/>, the default, runs on the
    /// store the application's data lives in; <see cref="MigrationStore.Catalog"/> runs on the catalog, the store that
    /// belongs to no tenant. On a host with one database both sets run there; on a store per tenant the catalog's set
    /// runs on the catalog first, then the tenant's on every tenant store. The application's own stream is in the
    /// tenant's set.
    /// </summary>
    public MigrationStore Store { get; init; } = MigrationStore.Tenant;
}

/// <summary>
/// The two sets of steps of a migration plan (ADR-0160): which store a <see cref="MigrationStream"/> runs on when the host
/// keeps a store per tenant. On a host with one database both run on it.
/// </summary>
public enum MigrationStore {
    /// <summary>The store the application's data lives in: the one database, or every tenant's store.</summary>
    Tenant,

    /// <summary>The catalog, the store that belongs to no tenant.</summary>
    Catalog
}

/// <summary>
/// A part of the code a <see cref="MigrationStream"/> owns: an assembly, or the types and resources of an assembly
/// under a namespace. A step belongs to the stream whose scope contains it, the scope with the longest namespace
/// winning (ADR-0140's membership rule, applied to steps).
/// </summary>
/// <param name="Assembly">The assembly.</param>
/// <param name="Namespace">
/// The namespace that a type's full name or a resource's name must start with (followed by a dot);
/// <see langword="null"/> takes the whole assembly. Embedded resources are named by the project's root namespace and
/// folder, so a module's scripts belong to it when they sit in a folder under the module's namespace.
/// </param>
public sealed record MigrationStreamScope(Assembly Assembly, string? Namespace = null);
