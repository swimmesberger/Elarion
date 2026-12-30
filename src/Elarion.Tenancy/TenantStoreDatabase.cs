using System.Data.Common;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Stores;
using Elarion.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Sql.Tenancy;

/// <summary>
/// A scope that works on one tenant's store whatever its state: the migration plan and provisioning, which run on a store
/// before it is active and before it is current; or a scope on the application's own store, the catalog, in no tenant
/// (<see cref="IStoreLoop.OwnStore"/>, spec 0070). Scoped; only <see cref="TenantScopedServices"/> and
/// <see cref="CatalogScopes"/> enter it.
/// </summary>
internal sealed class TenantStoreAccess {
    public string? TenantId { get; private set; }
    public string? Location { get; private set; }

    /// <summary>Whether the scope's <see cref="ISqlDatabase"/> is the catalog.</summary>
    public bool Catalog { get; private set; }

    public void Enter(string tenantId, string location) {
        if (Catalog || (TenantId is not null && TenantId != tenantId))
            throw new TenantScopeViolationException(
                $"The scope maintains {(Catalog ? "the catalog" : $"tenant '{TenantId}''s store")}; it cannot maintain "
                + $"'{tenantId}''s as well.");

        TenantId = tenantId;
        Location = location;
    }

    public void EnterCatalog() {
        if (TenantId is not null)
            throw new TenantScopeViolationException(
                $"The scope maintains tenant '{TenantId}''s store; it cannot work on the catalog as well.");

        Catalog = true;
    }
}

/// <summary>
/// The scopes of the application's own store under a store per tenant (spec 0070): each scope's
/// <see cref="ISqlDatabase"/>, and so its SQL session and unit of work, is the catalog, and the scope is in no tenant
/// unless its work enters one. What <see cref="IStoreLoop.OwnStore"/> hands out.
/// </summary>
internal sealed class CatalogScopes(IServiceProvider root) : IServiceScopeFactory {
    /// <inheritdoc />
    public IServiceScope CreateScope() {
        var scope = root.CreateAsyncScope();
        try {
            scope.ServiceProvider.GetRequiredService<TenantStoreAccess>().EnterCatalog();
            // Declared for the whole scope: what asks which store this is (IScopeStore) is answered with the application's own.
            _ = scope.ServiceProvider.GetRequiredService<ITenantContext>().SystemScope();
            return scope;
        }
        catch {
            scope.Dispose();
            throw;
        }
    }
}

/// <summary>
/// Where the tenant's steps of this node's migration plan bring a store: what a tenant's recorded position must cover
/// for this node to serve it (ADR-0160). Computed once, from the plan, without a database.
/// </summary>
internal sealed class TenantPlan(MigrationRunnerFactory factory) {
    private readonly Lazy<MigrationPosition> _required = new(() =>
        MigrationPosition.Of(factory.Create(NoDatabase.Instance, MigrationStore.Every).DescribePlan()));

    public MigrationPosition Required => _required.Value;

    private sealed class NoDatabase : IMigrationDatabase {
        public static readonly NoDatabase Instance = new();

        public Task<IMigrationSession> ConnectAsync(bool exclusive, CancellationToken cancellationToken) {
            throw new InvalidOperationException("The plan is described without a database.");
        }
    }
}

/// <summary>
/// The <see cref="ISqlDatabase"/> of a store per tenant (ADR-0160): the scope's tenant's store, and nothing without one;
/// in a scope of <see cref="CatalogScopes"/>, the catalog.
/// Scoped. It refuses a scope with no tenant, a system scope, a tenant the catalog does not know, a tenant that is not
/// active and a tenant whose store is behind this node's plan, each with a
/// <see cref="TenantStoreUnavailableException"/>; there is no fallback database. Once a scope has used a tenant's store,
/// the scope stays with that tenant: a scope that enters another one is refused with a
/// <see cref="TenantScopeViolationException"/>.
/// </summary>
internal sealed class TenantStoreDatabase(
    ITenantContext tenant,
    TenantStoreAccess access,
    TenantDirectory directory,
    TenantDataSources dataSources,
    TenantPlan plan,
    ISqlOwnStoreDatabase catalog) : ISqlDatabase, IDisposable {
    private string? _tenantId;
    private TenantDataSources.Lease? _lease;

    /// <inheritdoc />
    /// <remarks>The catalog's: every tenant's store is on the catalog's provider.</remarks>
    public ISqlBatchDriver? BatchDriver => catalog.BatchDriver;

    /// <inheritdoc />
    public bool HasDataSource =>
        access.TenantId is not null || access.Catalog || tenant is { IsSystemScope: false, TenantId: not null };

    /// <inheritdoc />
    public DbDataSource GetDataSource() {
        if (access.TenantId is { } maintained) return Pin(maintained, access.Location!);

        // The application's own store: a scope of CatalogScopes, which a tenant it enters later does not move.
        if (access.Catalog) return catalog.GetDataSource();

        if (tenant.IsSystemScope)
            throw new TenantStoreUnavailableException(tenant.TenantId, TenantStoreRefusal.SystemScope,
                "A system scope spans every tenant, and on a store per tenant no store holds them all: there is no SQL " +
                "across tenant stores. Enter each tenant in turn (ITenantLoop), or keep data that belongs to no tenant " +
                "in the catalog (ISqlOwnStoreSession).");

        var id = tenant.TenantId ?? throw new TenantStoreUnavailableException(null, TenantStoreRefusal.NoTenant,
            "No tenant is in scope, and on a store per tenant the SQL session has no database without one. Resolve the " +
            "tenant (ITenantResolver) or enter it (ITenantContext.Scope); data that belongs to no tenant is in the " +
            "catalog (ISqlOwnStoreSession).");

        if (_lease is not null && _tenantId == id) return _lease.DataSource;

        var entry = directory.Find(id) ?? throw new TenantStoreUnavailableException(id,
            TenantStoreRefusal.UnknownTenant, $"The tenant catalog knows no tenant '{id}'.");
        if (entry.State != TenantState.Active)
            throw new TenantStoreUnavailableException(id, TenantStoreRefusal.NotActive,
                $"Tenant '{id}' is {entry.State.ToString().ToLowerInvariant()}; only an active tenant's store is served.");
        if (!entry.Position.Covers(plan.Required))
            throw new TenantStoreUnavailableException(id, TenantStoreRefusal.Behind,
                $"Tenant '{id}''s store is behind the migration plan this node runs; it is served once the plan has run " +
                "on it (ITenantStores.MigrateAsync).");

        return Pin(id, entry.Location!);
    }

    /// <inheritdoc />
    public void Dispose() {
        _lease?.Dispose();
        _lease = null;
    }

    private DbDataSource Pin(string tenantId, string location) {
        if (_lease is not null) {
            if (_tenantId == tenantId) return _lease.DataSource;

            throw new TenantScopeViolationException(
                $"The scope used tenant '{_tenantId}''s store and now asks for tenant '{tenantId}''s; a scope is one " +
                "tenant's. Create a scope per tenant (ITenantLoop does).");
        }

        _lease = dataSources.Acquire(location);
        _tenantId = tenantId;
        return _lease.DataSource;
    }
}
