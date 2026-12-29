namespace Elarion.Abstractions.Coordination;

/// <summary>
/// A cluster-wide <b>role lease</b> (ADR-0049): time-bounded, self-renewing single-holder election
/// for a named role — "which instance <em>is</em> X right now". The coarse third member of Elarion's
/// coordination taxonomy (job claims = per work item, the delivery of an event to a consumer included, role lease =
/// per role): an application holds a handful of long-lived roles, never per-key locks.
/// </summary>
/// <remarks>
/// Implementations are registered <b>keyed by role name</b>
/// (<c>GetRequiredKeyedService&lt;IRoleLease&gt;("maintenance")</c>) and answer
/// <see cref="IsHeld"/> from local state (no I/O — it is consulted on hot paths such as the job
/// worker's claims). <see cref="IsHeld"/> must turn <see langword="false"/>
/// before the underlying lease can have expired for another instance (a safety margin inside the
/// lease duration), so a losing holder stops acting before its successor can start. Consumers gate
/// per unit of work (per call, per polling cycle) rather than starting on leadership
/// changes, and give that unit <see cref="HoldEnded"/>, so one that waits stops with the role. This is deliberately <em>not</em> a distributed-lock API: no per-key acquisition, no
/// lock scopes — per-work-item coordination belongs to job claims.
/// </remarks>
public interface IRoleLease {
    /// <summary>The role this lease elects a holder for.</summary>
    string Role { get; }

    /// <summary>Whether this instance currently holds the role.</summary>
    bool IsHeld { get; }

    /// <summary>
    /// Fires when the hold this instance has now ends: when <see cref="IsHeld"/> turns <see langword="false"/> because no
    /// renewal came in time, when another instance has the role, and at an ordinary stop before the role is given up. A
    /// renewal does not fire it. While the role is not held, the token is cancelled already, so what is started with it
    /// ends at once.
    /// </summary>
    /// <remarks>
    /// Ask for it in every cycle and do not keep it: the next hold has a token of its own. It fires as early before
    /// another instance can take the role as <see cref="IsHeld"/> turns <see langword="false"/>, and that is the time the
    /// work has to stop. A callback registered on it must be short, because the lease waits for it before it gives the
    /// role up.
    /// </remarks>
    /// <example>
    /// <code>
    /// if (lease.IsHeld) {
    ///     using var cycle = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lease.HoldEnded);
    ///     await RunOneCycleAsync(cycle.Token);
    /// }
    /// </code>
    /// </example>
    CancellationToken HoldEnded { get; }

    /// <summary>
    /// The instance currently believed to hold the role (for diagnostics/errors), or
    /// <see langword="null"/> when unknown.
    /// </summary>
    string? CurrentHolder { get; }
}
