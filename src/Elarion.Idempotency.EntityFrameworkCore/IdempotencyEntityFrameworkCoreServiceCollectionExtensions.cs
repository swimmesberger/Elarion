using Elarion.Abstractions.Idempotency;
using Elarion.Idempotency;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Elarion.Idempotency.EntityFrameworkCore;

/// <summary>
/// Wires the durable EF Core idempotency store over the host's <c>DbContext</c>: it replaces the in-memory store
/// with the transactional one and runs the retention purge worker. The claim commits with the command because the
/// context is registered on the SQL session with <c>AddElarionDbContext</c>, whose transaction is the unit of work
/// (ADR-0142). The host maps the table in <c>OnModelCreating</c> (via <c>[GenerateElarionIdempotencyKeys]</c> or
/// <c>ApplyElarionIdempotencyKeys</c>) and owns the migration.
/// </summary>
public static class IdempotencyEntityFrameworkCoreServiceCollectionExtensions {
    /// <summary>
    /// Registers the EF Core idempotency store and its purge worker. Register <typeparamref name="TDbContext"/> with
    /// <c>AddElarionDbContext</c>, so the store's claim runs in the session's transaction.
    /// </summary>
    public static IServiceCollection AddElarionIdempotencyEntityFrameworkCore<TDbContext>(
        this IServiceCollection services,
        Action<IdempotencyPurgeOptions>? configure = null)
        where TDbContext : DbContext {
        ArgumentNullException.ThrowIfNull(services);

        // Core defaults (scoped key accessor, dispatch-scope initializer, TimeProvider); then swap the store for the
        // transactional EF one. The unit of work is the SQL session the host registered with its database.
        services.AddElarionIdempotency();

        var options = new IdempotencyPurgeOptions();
        configure?.Invoke(options);
        services.TryAddSingleton(options);

        services.RemoveAll<IIdempotencyStore>();
        services.AddScoped<IIdempotencyStore, EfCoreIdempotencyStore<TDbContext>>();

        services.AddHostedService<IdempotencyKeyPurgeService>();

        return services;
    }
}
