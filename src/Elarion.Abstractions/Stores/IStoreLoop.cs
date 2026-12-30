using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Abstractions.Stores;

/// <summary>
/// The stores of a host that has several (ADR-0164, ADR-0327): how the framework's background workers reach each of them. A worker
/// whose rows are written on the scope's SQL session (the purge of idempotency keys, the retention of the audit trail, the sweeps of
/// blobs and staged uploads) runs each unit of its work through it.
/// </summary>
/// <remarks>
/// <para>
/// A host with one database registers none: a worker then runs its work once, on the application's own scopes, and pays nothing for the
/// seam. A store per tenant (<c>Elarion.Tenancy</c>) registers it: the work runs once in each store this node serves, a few at a time,
/// and every store gets a result.
/// </para>
/// <para>
/// The work is handed a scope factory, not a scope: every scope it creates is in the store, so a worker that opens one scope to find its
/// work and another for each piece of it stays there too.
/// </para>
/// <para>
/// Jobs of an application do not use it; a job that works across tenants uses <c>ITenantLoop</c>.
/// </para>
/// </remarks>
public interface IStoreLoop {
    /// <summary>
    /// Runs <paramref name="work"/> once in every store except the application's own, each with a scope factory whose scopes are in that
    /// store. A failure in one store is that store's result; the others go on.
    /// </summary>
    /// <param name="work">The work, given the store's scope factory.</param>
    /// <param name="cancellationToken">Cancels the loop: no further store starts, and the call throws.</param>
    /// <returns>One result per store, by its key.</returns>
    Task<IReadOnlyList<StoreRunResult>> ForEachStoreAsync(Func<IServiceScopeFactory, CancellationToken, Task> work,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The application's own store, as a scope factory whose scopes are in it: their SQL session, their unit of work and their database
    /// are that store's. A worker whose work also belongs to the application, as the job worker's does for the jobs kept there
    /// (ADR-0224), runs it here once more, beside <see cref="ForEachStoreAsync"/>.
    /// </summary>
    IServiceScopeFactory OwnStore { get; }

    /// <summary>
    /// The store named <paramref name="key"/> (<see cref="StoreScope.Key"/>), as a scope factory whose scopes are in it. A store that is not
    /// served is refused when a scope of it opens its database, as it is for a request.
    /// </summary>
    IServiceScopeFactory Store(string key);
}

/// <summary>What the turn of one store in a <see cref="IStoreLoop"/> came to (ADR-0164).</summary>
public sealed record StoreRunResult {
    /// <summary>The key of the store.</summary>
    public required string Store { get; init; }

    /// <summary>The exception the work ended with; <see langword="null"/> when it completed.</summary>
    public Exception? Error { get; init; }

    /// <summary>Whether the work completed in the store.</summary>
    public bool Succeeded => Error is null;
}
