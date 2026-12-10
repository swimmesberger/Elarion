using Elarion.Abstractions.Auditing;
using Elarion.Auditing;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the audit scope building blocks (ADR-0045).</summary>
public static class AuditingServiceCollectionExtensions {
    /// <summary>
    /// Registers the scoped <see cref="AuditScope"/>/<see cref="IAuditScope"/>. Idempotent, and safe to call in
    /// a host without an <see cref="IAuditTrail"/>: the audit decorators only attach when a trail is registered,
    /// so the scope simply stays inactive and handler writes into it are ignored. The trail and change-capture
    /// registrations (<c>AddElarionPostgreSqlAuditing</c>, <c>AddElarionAuditChangeCapture</c>) call this for you.
    /// </summary>
    public static IServiceCollection AddElarionAuditing(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<AuditScope>();
        services.TryAddScoped<IAuditScope>(static sp => sp.GetRequiredService<AuditScope>());
        return services;
    }
}
