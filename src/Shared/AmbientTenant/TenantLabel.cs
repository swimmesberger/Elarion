using Elarion.Abstractions.MultiTenancy;
using Elarion.Sql;

namespace Elarion.AmbientTenant;

/// <summary>
/// The label of a row that runs later (ADR-0224, point 7), compiled into each package that stores such rows (the jobs, the
/// outbox): the ambient tenant is read when the row is written and entered when it runs, and a call that looks a row up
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
    /// Enters the tenant of <paramref name="label"/> in the scope of <paramref name="services"/>, where the row runs; nothing
    /// for a row without a label, without tenancy, or in a scope already inside that tenant.
    /// </summary>
    /// <returns>The handle that leaves the tenant again, or <see langword="null"/>.</returns>
    public static IDisposable? Enter(IServiceProvider services, string? label) {
        if (label is null || services.GetService(typeof(ITenantContext)) is not ITenantContext tenant
                          || tenant.TenantId == label)
            return null;

        return tenant.Scope(label);
    }

    /// <summary>
    /// The condition that limits a statement to the rows of <paramref name="label"/>, the caller's (spec 0068, FR-051):
    /// none without a label, which sees every row of the store.
    /// </summary>
    public static SqlStatement Matches(string? label) {
        return label is null ? SqlStatement.Empty : new SqlStatement($" AND tenant_id = {label}");
    }
}
