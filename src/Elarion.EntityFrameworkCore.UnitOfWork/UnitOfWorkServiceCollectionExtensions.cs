using Elarion.Abstractions.Pipeline;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Elarion.EntityFrameworkCore.UnitOfWork;

/// <summary>
/// Registers the EF Core <see cref="IUnitOfWork"/> over the host's <c>DbContext</c>, replacing any
/// default (in-memory) unit of work so the framework transaction and idempotency decorators use a real
/// database transaction.
/// </summary>
public static class UnitOfWorkServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="EfUnitOfWork{TDbContext}"/> as the scoped <see cref="IUnitOfWork"/>, and the classifier
    /// that answers EF Core's <c>DbUpdateConcurrencyException</c> as a stale row (<c>concurrency.conflict</c>,
    /// ADR-0138). On SQLite, call <c>AddElarionSqliteUnitOfWork</c> of <c>Elarion.EntityFrameworkCore.Sqlite</c>
    /// instead, which also recognises a busy database.
    /// </summary>
    public static IServiceCollection AddElarionUnitOfWork<TDbContext>(this IServiceCollection services)
        where TDbContext : DbContext {
        ArgumentNullException.ThrowIfNull(services);

        services.RemoveAll<IUnitOfWork>();
        services.AddScoped<IUnitOfWork, EfUnitOfWork<TDbContext>>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IConcurrencyFailureClassifier, StaleRowConcurrencyFailureClassifier>());

        return services;
    }
}
