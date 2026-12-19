namespace Elarion.Jobs;

/// <summary>
/// Work of a package built on the job store that the job worker does in each of its stores, beside its purge: once when
/// the worker starts, and again at every <see cref="JobTimings.PurgeInterval"/>. <c>Elarion.Workflows</c> makes its stalled
/// runs due there, so a node of a new build replays them (spec 0083, FR-032).
/// </summary>
/// <remarks>
/// A worker that does not run, the test support's drain included, does none. A failure is logged with the store and does
/// not stop the purge or the other stores.
/// </remarks>
internal interface IJobStoreUpkeep {
    /// <summary>What the work is, as the log names it when it fails.</summary>
    string What { get; }

    /// <summary>Does the work in the store whose scope is <paramref name="services"/>.</summary>
    /// <param name="services">A scope of the store: inside its tenant for a tenant's store, in none for the others.</param>
    /// <param name="ct">Stops the work.</param>
    /// <returns>How many jobs it made due now, so the worker looks for them at once.</returns>
    Task<int> RunAsync(IServiceProvider services, CancellationToken ct);
}
