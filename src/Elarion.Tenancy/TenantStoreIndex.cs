using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Stores;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Sql.Tenancy;

/// <summary>A name and the tenant whose store has it, a row of <c>elarion_store_names</c>.</summary>
[SqlRecord("elarion_store_names")]
internal sealed partial record StoreNameRow {
    [SqlKey]
    public required string Name { get; init; }

    public required string TenantId { get; init; }
}

/// <summary>The <see cref="IStoreIndex"/> of a store per tenant, in the tenant catalog.</summary>
internal sealed class TenantStoreIndex(IServiceProvider services, ISqlOwnStoreDatabase catalog, TenantDirectory directory,
    TenantPlan plan, TimeProvider time) : IStoreIndex {
    // Of one statement.
    private const int MostNames = 500;

    /// <inheritdoc />
    public async ValueTask<bool> ClaimAsync(IServiceProvider scope, string name, DateTimeOffset? expiresAt = null,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (scope.GetService(typeof(ITenantContext)) is not ITenantContext { IsSystemScope: false, TenantId: { } tenant })
            throw new TenantStoreUnavailableException(null, TenantStoreRefusal.NoTenant,
                "A name is claimed for the store of a tenant, and no tenant is in scope.");

        var now = time.GetUtcNow();
        await using var session = await catalog.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        await session.ExecuteAsync($"DELETE FROM elarion_store_names WHERE expires_at <= {now}", cancellationToken)
            .ConfigureAwait(false);
        return await session.ExecuteAsync(
                $"""
                 INSERT INTO elarion_store_names (name, tenant_id, expires_at) VALUES ({name}, {tenant}, {expiresAt})
                 ON CONFLICT (name) DO UPDATE SET expires_at = excluded.expires_at
                 WHERE elarion_store_names.tenant_id = excluded.tenant_id
                 """,
                cancellationToken)
            .ConfigureAwait(false) == 1;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<StoreNames>> FindAsync(IReadOnlyCollection<string> names,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(names);
        if (names.Count == 0) return [];

        await using var session = await catalog.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<StoreNameRow>();
        foreach (var some in names.Chunk(MostNames)) {
            // SQLite has no arrays, so each name is a parameter.
            var list = some.Skip(1).Aggregate(new SqlStatement($"{some[0]}"), static (all, name) => all + new SqlStatement($", {name}"));
            rows.AddRange(await session.QueryAsync<StoreNameRow>($"{StoreNameRow.Select} WHERE name IN ({list})", cancellationToken)
                .ConfigureAwait(false));
        }

        return [
            .. rows.GroupBy(static row => row.TenantId, StringComparer.Ordinal).Select(tenant => new StoreNames(
                tenant.Key, new TenantScopedServices(services, tenant.Key, null), IsOpen(tenant.Key),
                [.. tenant.Select(static row => row.Name)]))
        ];
    }

    private bool IsOpen(string tenantId) {
        return directory.Find(tenantId) is { State: TenantState.Active } entry && entry.Position.Covers(plan.Required);
    }
}
