using Elarion.Abstractions.MultiTenancy;
using Elarion.Sql;
using Elarion.StoreLoop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Auditing.PostgreSql;

/// <summary>
/// Registered when the application's own store has audit tables: the host keeps a store per tenant and the trail was
/// registered after the stores, or by the composition.
/// </summary>
internal sealed class AuditOwnStoreTables;

/// <summary>The store a scope's audit trail is in: the session its statements run on, and its tables there.</summary>
internal readonly record struct AuditStore(ISqlStatementSession Session, AuditTables Tables) {
    /// <summary>
    /// Whether the store is one tenant's own, so that everything in it is that tenant's, an entry from before the trail kept
    /// the tenant included.
    /// </summary>
    public bool IsOneTenants { get; init; }
}

/// <summary>
/// Which store the audit trail of a scope is in (spec 0164, FR-002). On a host with one database there is one. Under a
/// store per tenant it is the store of the scope's tenant; a scope that has none, in no tenant or in the system scope, uses
/// the application's own store, the tenant catalog, and so does a scope that works on that store itself, as a job of the
/// whole application does.
/// </summary>
/// <remarks>
/// The catalog session is not the scope's unit of work (ADR-0160), so a record in no tenant commits on its own, after what
/// the handler wrote there. A job of the whole application has its unit of work on the application's own store, and its
/// record commits with it.
/// </remarks>
internal sealed class AuditStores(
    ISqlSession session,
    ISqlDatabase database,
    ISqlCatalogSession catalogSession,
    ISqlCatalogDatabase catalog,
    IStoreLoop? stores = null,
    AuditOwnStoreTables? ownTables = null) {
    internal const string OwnTablesMissing =
        "The call is in no tenant and its audit record belongs in the application's own store, which has no audit tables: "
        + "the audit trail adds them when the host keeps a store per tenant, and it was added before the stores. Add the "
        + "stores first (UsePostgreSqlTenantStores or AddElarionPostgreSqlTenantStores), then the trail "
        + "(AddElarionPostgreSqlAuditing) and its sealing.";

    /// <summary>The store of the scope's trail.</summary>
    /// <exception cref="InvalidOperationException">It is the application's own, which has no audit tables.</exception>
    public AuditStore Current() {
        return OnScopesDatabase(out var tables)
            ? new AuditStore(session, tables) { IsOneTenants = stores is not null && tables == AuditTables.Default }
            : new AuditStore(catalogSession, tables);
    }

    /// <summary>
    /// Opens a session of its own on the store of the scope's trail, beside the scope's unit of work. A tenant whose store is
    /// refused, since nobody knows it or it is suspended, has its records in the application's own store: a call that was
    /// refused there is one somebody has to see.
    /// </summary>
    public async ValueTask<(ISqlOwnedSession Session, AuditTables Tables)> OpenAsync(CancellationToken cancellationToken) {
        bool onScopes;
        AuditTables tables;
        try {
            onScopes = OnScopesDatabase(out tables);
        }
        // Naming the data source reads what this node knows of its tenants, and no database.
        catch (InvalidOperationException) when (ownTables is not null) {
            (onScopes, tables) = (false, AuditTables.Own);
        }

        var opened = onScopes
            ? await database.OpenSessionAsync(cancellationToken).ConfigureAwait(false)
            : await catalog.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        return (opened, tables);
    }

    /// <summary>
    /// Runs one unit of a worker's work on every trail: that of the one database, or under a store per tenant those of the
    /// tenant stores this node serves and that of the application's own store. A store's failure is logged and does not
    /// stop the others; that of the one database reaches the caller.
    /// </summary>
    public static async Task RunInEachAsync(IStoreLoop? stores, AuditOwnStoreTables? ownTables,
        IServiceScopeFactory scopeFactory, Func<IServiceScopeFactory, CancellationToken, Task> work, ILogger logger, string what,
        CancellationToken cancellationToken) {
        if (stores is not null && ownTables is not null)
            try {
                await work(stores.OwnStore, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                logger.LogError(ex, "{Work} failed in the application's own store.", what);
            }

        await EveryStore.RunAsync(stores, scopeFactory, work, logger, what, cancellationToken).ConfigureAwait(false);
    }

    // Whether the trail is on the database of the scope's session, and its tables.
    private bool OnScopesDatabase(out AuditTables tables) {
        tables = AuditTables.Default;
        if (stores is null) return true;

        var has = database.HasDataSource;
        // A scope on the application's own store stays there, whatever tenant its work enters.
        if (has && !ReferenceEquals(database.GetDataSource(), catalog.GetDataSource())) return true;

        if (ownTables is null) throw new InvalidOperationException(OwnTablesMissing);

        tables = AuditTables.Own;
        return has;
    }
}
