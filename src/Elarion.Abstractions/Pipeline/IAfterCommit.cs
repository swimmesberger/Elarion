namespace Elarion.Abstractions.Pipeline;

/// <summary>
/// Enqueues work that runs once the request's writes are durable: after the outermost handler of the scope returned a
/// successful result, so after every unit of work inside it committed (ADR-0123).
/// </summary>
/// <remarks>
/// <para>
/// A handler, or any scoped service it calls, enqueues while the handler runs. The work runs in enqueue order, before
/// the response is returned. Nothing runs on a failed result, an exception, a rolled-back preview, or an idempotent
/// replay; work enqueued by a nested handler that fails is discarded with that handler's writes. Where no transaction
/// is open (a query, a <see cref="NoTransactionAttribute"/> command) the work runs after the handler succeeded, so the
/// caller does not need to know which case it is in.
/// </para>
/// <para>
/// The work gets the host's stopping token, never the request's: committed stays committed. An exception in the work
/// is logged and never changes the handler's answer.
/// </para>
/// <para>
/// The work is the application's code (ADR-0246): a handler it sends through <see cref="IHandlerSender"/> is not asked
/// who may call, a handler that is no operation included; a dispatch by name from the work is still checked against the
/// request's caller.
/// </para>
/// <para>
/// This is <b>best-effort, in-process</b> work: it is lost if the process stops between the commit and the work. Work
/// that must happen is written in the transaction as durable work instead (a job, an integration event or a leased-work item).
/// </para>
/// </remarks>
public interface IAfterCommit {
    /// <summary>Enqueues <paramref name="work"/> to run after the outermost handler of this scope succeeded.</summary>
    /// <exception cref="InvalidOperationException">No handler of this scope is running.</exception>
    void Enqueue(Func<CancellationToken, ValueTask> work);
}
