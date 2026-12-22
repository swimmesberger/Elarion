using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Abstractions.MultiTenancy;

/// <summary>
/// The loop across stores (ADR-0164): how the framework's background workers reach the store their data lives in. A
/// worker whose store is written on the scope's SQL session (the outbox's delivery, the idempotency keys' purge, the audit
/// trail's retention, the blob and staged-upload sweeps, the settings' re-protection) runs each unit of its work through
/// it.
/// </summary>
/// <remarks>
/// <para>
/// A host with one database registers none: a worker then runs its work once, on the application's own scopes, as it
/// always did, and pays nothing for the seam. Under a store per tenant <c>Elarion.Sql.Tenancy</c> registers it: the
/// work runs once in each tenant store this node serves, a few at a time, with scopes inside that tenant, and every
/// tenant gets a result.
/// </para>
/// <para>
/// The work is handed a scope factory, not a scope: every scope it creates is inside the store's tenant, so a worker
/// that opens one scope to claim and another per message to deliver (the outbox) delivers inside the tenant too.
/// </para>
/// <para>
/// Application jobs do not use it; a job that works across tenants uses <c>ITenantLoop</c>.
/// </para>
/// </remarks>
public interface IStoreLoop {
    /// <summary>
    /// Runs <paramref name="work"/> once in every store, each with a scope factory whose scopes are inside that store's
    /// tenant. A failure in one store is that store's result; the others go on.
    /// </summary>
    /// <param name="work">The work, given the store's scope factory.</param>
    /// <param name="cancellationToken">Cancels the loop: no further store starts, and the call throws.</param>
    /// <returns>One result per store, by tenant id.</returns>
    Task<IReadOnlyList<TenantRunResult>> ForEachStoreAsync(Func<IServiceScopeFactory, CancellationToken, Task> work,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The application's own store, the one that belongs to no tenant (the tenant catalog), as a scope factory whose
    /// scopes are on it and in no tenant: their SQL session, their unit of work and their database are that store's. A
    /// worker whose work also belongs to the application, as the job worker's does for the jobs kept there (ADR-0224),
    /// runs it here once more, beside <see cref="ForEachStoreAsync"/>. A host with one database registers no loop, and
    /// its one database is its own store.
    /// </summary>
    IServiceScopeFactory OwnStore { get; }
}

/// <summary>
/// What one tenant's turn in a loop across tenants came to: the loop across tenants of an application's job
/// (<c>ITenantLoop</c>, ADR-0160) and the loop across stores of the framework's background work
/// (<see cref="IStoreLoop"/>, ADR-0164).
/// </summary>
public sealed record TenantRunResult {
    /// <summary>The tenant.</summary>
    public required string TenantId { get; init; }

    /// <summary>The exception the work ended with; <see langword="null"/> when it completed.</summary>
    public Exception? Error { get; init; }

    /// <summary>Whether the work completed for the tenant.</summary>
    public bool Succeeded => Error is null;
}
