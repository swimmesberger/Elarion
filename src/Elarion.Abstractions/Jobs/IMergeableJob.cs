namespace Elarion.Abstractions.Jobs;

/// <summary>
/// A job's command that can be merged with another of its kind, for <see cref="WhenWaiting.Merge"/>: when a job of the
/// same tenant, name and key waits, an enqueue leaves one waiting job that carries the merged command.
/// </summary>
/// <remarks>
/// Use it for work that collects requests and does them in one run: the ids of the records one sync must push, the
/// mailboxes one fetch must read. The merge runs in the enqueue's transaction while the waiting job is locked, and again
/// when a job that would wait for its retry is overtaken by a newer one, so it is a pure function of the two commands:
/// no I/O, no clock, no exception for a normal pair. A merge that throws there ends the overtaken job as failed with the
/// code <c>job.merge_failed</c> and leaves the newer one as it was; in an enqueue it fails the enqueue.
/// </remarks>
/// <typeparam name="TSelf">The command itself.</typeparam>
/// <example>
/// <code>
/// public sealed record Command(IReadOnlyList&lt;Guid&gt; Ids) : ICommand, IMergeableJob&lt;Command&gt; {
///     public static Command Merge(Command waiting, Command next) =&gt; new([.. waiting.Ids.Union(next.Ids)]);
/// }
/// </code>
/// </example>
public interface IMergeableJob<TSelf> where TSelf : IMergeableJob<TSelf> {
    /// <summary>
    /// The command one job runs instead of <paramref name="waiting"/> and <paramref name="next"/>.
    /// </summary>
    /// <param name="waiting">The command of the job that waits.</param>
    /// <param name="next">The command being enqueued, or of the job that overtook a job waiting for its retry.</param>
    static abstract TSelf Merge(TSelf waiting, TSelf next);
}
