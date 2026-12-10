using Elarion.Abstractions.Auditing;
using Elarion.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Wires change capture for the audit trail over a host's EF Core context (ADR-0045): the field-level changes of
/// <c>[Audited]</c> entities, collected at every <c>SaveChanges</c> of an audited invocation. The trail that stores the
/// records is registered separately (<c>AddElarionPostgreSqlAuditing</c> in <c>Elarion.Auditing.PostgreSql</c>,
/// ADR-0145).
/// </summary>
public static class AuditingEntityFrameworkCoreServiceCollectionExtensions {
    /// <summary>
    /// Registers change capture for <typeparamref name="TDbContext"/>: the scoped interceptor, attached to the context
    /// without a manual <c>AddInterceptors</c>, and the default change-tracker contributor, which records the
    /// property changes of entities marked <c>[Audited]</c>.
    /// </summary>
    /// <remarks>
    /// The default contributor is an additive <c>TryAddEnumerable</c> registration: add specialists with
    /// <see cref="AddElarionAuditChangeContributor{TContributor}"/>, or remove the default's
    /// <see cref="IAuditChangeContributor"/> descriptor for action-records-only auditing — the composition levers are
    /// plain DI (ADR-0045). Call it once per context whose entities are audited.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionAuditChangeCapture<TDbContext>(this IServiceCollection services)
        where TDbContext : DbContext {
        ArgumentNullException.ThrowIfNull(services);

        // The scoped AuditScope the decorators and the interceptor share.
        services.AddElarionAuditing();

        services.TryAddScoped<AuditSaveChangesInterceptor>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDbContextOptionsConfiguration<TDbContext>,
            AuditingDbContextOptionsConfiguration<TDbContext>>());
        services.TryAddEnumerable(
            ServiceDescriptor.Scoped<IAuditChangeContributor, ChangeTrackerAuditChangeContributor>());
        return services;
    }

    /// <summary>
    /// Adds a custom <see cref="IAuditChangeContributor"/> alongside the default change-tracker contributor.
    /// Contributions are additive; registration order is deterministic but carries no semantics.
    /// </summary>
    public static IServiceCollection AddElarionAuditChangeContributor<TContributor>(this IServiceCollection services)
        where TContributor : class, IAuditChangeContributor {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAuditChangeContributor, TContributor>());
        return services;
    }
}
