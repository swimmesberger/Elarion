namespace Elarion.Abstractions.Hosting;

/// <summary>The kind of database a host names in the composition entry (ADR-0152).</summary>
public enum ElarionDatabaseKind {
    /// <summary>PostgreSQL, named with <c>UsePostgreSql</c> or <c>UsePostgreSqlTenantStores</c>.</summary>
    PostgreSql,

    /// <summary>SQLite, named with <c>UseSqlite</c> or <c>UseSqliteTenantStores</c>.</summary>
    Sqlite,

    /// <summary>
    /// No database: the host said so with <c>UseInMemory()</c>, and the in-memory stand-ins of the framework stores
    /// are registered. Nothing registers them as a side effect.
    /// </summary>
    InMemory
}

/// <summary>
/// The database a host named in the composition entry: its kind, its connection string, which may be missing while the
/// host only builds (the schema export) and refuses the start when it is, and whether it is the tenant catalog of a
/// store per tenant.
/// </summary>
public sealed record ElarionDatabase {
    /// <summary>No database: the in-memory stand-ins.</summary>
    public static ElarionDatabase InMemory { get; } = new() { Kind = ElarionDatabaseKind.InMemory };

    /// <summary>The kind of database.</summary>
    public required ElarionDatabaseKind Kind { get; init; }

    /// <summary>The connection string; <see langword="null"/> for <see cref="ElarionDatabaseKind.InMemory"/>, and while missing.</summary>
    public string? ConnectionString { get; init; }

    /// <summary>
    /// Whether the database is the <b>tenant catalog</b> of a store per tenant (ADR-0160), named with
    /// <c>UsePostgreSqlTenantStores</c> or <c>UseSqliteTenantStores</c>: the scope's SQL session is then its tenant's
    /// store, and only the stores that belong to no tenant live in this database. A package default whose store holds
    /// a tenant's data and does not run on the SQL session reads it, so as not to put that data in the catalog.
    /// </summary>
    /// <remarks>
    /// A flag beside <see cref="Kind"/>, not a kind of its own: the kind says which database's SQL a default writes,
    /// and a store per tenant is either database.
    /// </remarks>
    public bool IsTenantCatalog { get; init; }

    /// <summary>Whether the database is a SQL database (PostgreSQL or SQLite).</summary>
    public bool IsSql => Kind is ElarionDatabaseKind.PostgreSql or ElarionDatabaseKind.Sqlite;
}
