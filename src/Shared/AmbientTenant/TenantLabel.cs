using Elarion.Abstractions.MultiTenancy;
using Elarion.Sql;

namespace Elarion.AmbientTenant;

/// <summary>
/// The label of a row that runs later (ADR-0224, point 7), compiled into each package that stores such rows (the
/// jobs): the ambient tenant is read when the row is written and entered when it runs, and a call that looks a row up
/// compares the label with its own. The column that holds it stays <c>tenant_id</c>.
/// </summary>
internal static class TenantLabel {
    /// <summary>
    /// The label a row written in the scope of <paramref name="services"/> gets: the tenant the scope is in; none in the
    /// system scope (ADR-0190), in no tenant, or without tenancy.
    /// </summary>
    public static string? Read(IServiceProvider services) {
        return services.GetService(typeof(ITenantContext)) is ITenantContext { IsSystemScope: false } tenant
            ? tenant.TenantId
            : null;
    }

    /// <summary>
    /// Whether each tenant has a store and the scope of <paramref name="services"/> is in none, so on the application's own store,
    /// which has no rows of a tenant.
    /// </summary>
    public static bool IsOutsideTenantStores(IServiceProvider services) {
        return services.GetService(typeof(IStoreLoop)) is not null && Read(services) is null;
    }

    /// <summary>
    /// Enters the tenant of <paramref name="label"/> in the scope of <paramref name="services"/>, where the row runs; nothing
    /// for a row without a label, without tenancy, or in a scope whose rows get that label already. The system scope is not
    /// one of them, even where the caller's own tenant is the label (ADR-0294). A call that writes in its caller's scope
    /// calls <see cref="SaveCallersRowsAsync"/> first.
    /// </summary>
    /// <returns>The handle that leaves the tenant again, or <see langword="null"/>.</returns>
    public static IDisposable? Enter(IServiceProvider services, string? label) {
        if (label is null || services.GetService(typeof(ITenantContext)) is not ITenantContext tenant || Read(services) == label)
            return null;

        return tenant.Scope(label);
    }

    /// <summary>
    /// Writes what the EF Core contexts of the caller's scope have not saved, where the caller is in the system scope and in a
    /// unit of work: the first thing of a call that enters the tenant of a row and commits there. Every commit on the session
    /// saves them, and saved inside that tenant they would be stamped with it, or refused as another one's.
    /// </summary>
    /// <remarks>
    /// It comes before the call begins a unit of work of its own, whose rollback after a refusal would take the rows back while
    /// their context holds them for saved. Without a unit of work of the caller nothing is written: it would stand on its own,
    /// also where the call then fails.
    /// </remarks>
    public static ValueTask SaveCallersRowsAsync(IServiceProvider services, CancellationToken ct) {
        return services.GetService(typeof(ITenantContext)) is ITenantContext { IsSystemScope: true }
               && services.GetService(typeof(ISqlSession)) is ISqlSession { CurrentTransaction: not null } and ISqlSessionEnlistment session
            ? session.FlushAsync(ct)
            : ValueTask.CompletedTask;
    }

    /// <summary>
    /// The condition that limits a statement to the rows of <paramref name="label"/>, the caller's (spec 0068, FR-051):
    /// none without a label, which sees every row of the store.
    /// </summary>
    public static SqlStatement Matches(string? label) {
        return label is null ? SqlStatement.Empty : new SqlStatement($" AND tenant_id = {label}");
    }
}
