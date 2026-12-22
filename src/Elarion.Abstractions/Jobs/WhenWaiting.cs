namespace Elarion.Abstractions.Jobs;

/// <summary>
/// What an enqueue does when a job of the same tenant, name and <see cref="JobKeyAttribute">key</see> already waits
/// (ADR-0221), declared on the handler with <see cref="JobAttribute.WhenWaiting"/> so no caller can forget it. A job that
/// waits for its retry counts as waiting. Without a <c>[JobKey]</c> the rule holds for the tenant and the job's name.
/// </summary>
/// <remarks>
/// The rule holds per tenant: a job of one tenant is never kept for, replaced by or merged into a job of another, also
/// when both share one database. A running job's key excludes across those tenants all the same (see
/// <see cref="JobKeyAttribute"/>).
/// </remarks>
public enum WhenWaiting {
    /// <summary>
    /// Every enqueue adds a job. For work of which each request counts: a mail per invoice.
    /// </summary>
    Add,

    /// <summary>
    /// The waiting job stays with its command and gets the earlier of the two due times; the enqueue answers its id.
    /// A job that waits because its handler answered <see cref="JobError.RetryAfter"/> keeps its due
    /// time. For work whose result does not depend on the request: a rebuild of a search index that is already due.
    /// </summary>
    Keep,

    /// <summary>
    /// The waiting job takes the newer command and due time, and a fresh number of attempts. For work where only the
    /// last request counts: the latest configuration of a device.
    /// </summary>
    Replace,

    /// <summary>
    /// The waiting job takes the command that <see cref="IMergeableJob{TSelf}.Merge"/> makes of the waiting and the new
    /// one, the newer due time and a fresh number of attempts. For work that collects: the changed ids of one sync. The
    /// command must implement <see cref="IMergeableJob{TSelf}"/>, or the build reports <c>ELJOB007</c>.
    /// </summary>
    Merge
}
