namespace Elarion.Abstractions.Jobs;

/// <summary>
/// Makes the command of this handler a job (ADR-0221): <see cref="IJobs.EnqueueAsync{TCommand}(TCommand, CancellationToken)"/>
/// stores the command in the caller's unit of work, and a worker of any node runs it later through the handler's whole
/// pipeline, retries it after a failure or a crash, and never runs two jobs with the same <see cref="JobKeyAttribute"/>
/// at once.
/// </summary>
/// <remarks>
/// <para>
/// Use it for work the application must do once, whoever asked for it, and that must not get lost: a mail after an
/// invoice was stored, a deployment, an export of an hour. The job exists exactly when the data of the command that
/// enqueued it does. Work that only refreshes what one process holds in memory is no job; work that may be lost after
/// the commit is after-commit work (<c>IAfterCommit</c>).
/// </para>
/// <para>
/// The job worker runs the handler as an application call without a user (ADR-0245), where who may call is not asked.
/// Without <c>[Operation]</c> the handler is no operation: it has no permission, is refused outside an application call,
/// and a route or a requirement of who may call on it is the build error <c>ELAUTH019</c>. With <c>[Operation]</c> beside
/// <c>[Job]</c> it is an operation as well: a caller is checked as at any operation and runs the work now, and the worker
/// runs it later without evaluating any of that. A resource rule (<c>[RequireResource]</c>) is checked on every call
/// against the user of the scope and would refuse every run, and <c>[Idempotent]</c> has no caller whose key it could
/// read; both are the build error <c>ELJOB005</c>. A job handler that runs in the command transaction is
/// marked done in that transaction, so its database work takes effect once; a <c>[NoTransaction]</c> job runs at
/// least once, with the same <see cref="IJobContext.JobId"/> in every attempt.
/// </para>
/// <para>
/// The name is what the store keeps, so it is a stored contract: a name the build cannot read is <c>ELJOB001</c>, two
/// jobs of one compilation with one name or former name are <c>ELJOB002</c>, and two composed modules that share one
/// refuse the host at start. Rename a job by listing the former name in <see cref="Aliases"/>, so the jobs stored under
/// it still run. The attribute on anything but the handler of a command class is <c>ELJOB003</c>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Job("stacks.deploy", WhenWaiting = WhenWaiting.Merge, OnInterrupted = OnInterrupted.Fail)]
/// [JobKey("stack", nameof(Command.StackId))]
/// [NoTransaction]
/// public sealed class DeployStack(…) : IHandler&lt;DeployStack.Command, Result&lt;Unit&gt;&gt; { … }
///
/// await jobs.EnqueueAsync(new DeployStack.Command { StackId = id }, ct);
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class JobAttribute : Attribute {
    /// <summary>Makes the command of this handler a job named <paramref name="name"/>.</summary>
    /// <param name="name">
    /// The job's stable name, unique in the application: segments of letters, digits, <c>_</c> and <c>-</c>, each
    /// starting with a letter, separated by dots (<c>"invoices.sendEmail"</c>), at most 128 characters.
    /// </param>
    public JobAttribute(string name) {
        Name = name;
    }

    /// <summary>The job's stable name, which the store keeps with every job of this handler.</summary>
    public string Name { get; }

    /// <summary>
    /// The names this job had before. A job stored under one of them runs with this handler, so a rename does not strand
    /// the jobs that wait under the old name. Keep a former name until no job of it can be stored any more.
    /// </summary>
    public string[] Aliases { get; init; } = [];

    /// <summary>
    /// The queue the job waits in, <c>"default"</c> unless named. A queue has a limit of jobs per node and across nodes
    /// in the configuration, so a few slow jobs in a queue of their own do not hold up the others.
    /// </summary>
    public string Queue { get; init; } = DefaultQueue;

    /// <summary>
    /// Further queues a job of this handler may wait in, beside <see cref="Queue"/>: an enqueue names one of them in
    /// <see cref="JobOptions.Queue"/>, and one that names none waits in <see cref="Queue"/>. Every node of the build serves
    /// these queues like any other, with their limits, their pause and their priority, so one job type and one handler
    /// serve work of several tiers, such as a paying customer's ahead of a free one's.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A queue's priority (<c>Elarion:Jobs:Queues:{name}:Priority</c>) puts it ahead of the queues below: a node offers
    /// its free places to the higher queue first, and a queue below gets a place only when the queues above have no due
    /// job they may start. Under a steady load in the higher queue the lower one waits for as long as that load lasts. A
    /// <c>PerNode</c> limit on the higher queue below the node's places keeps the remaining places for the queues below.
    /// </para>
    /// <para>
    /// Every name follows the rules of <see cref="Queue"/> (<c>ELJOB001</c>). An enqueue that names a queue the job does
    /// not declare is refused before anything is stored, and the build reports one whose queue is a constant
    /// (<c>ELJOB013</c>). Keep a queue listed for as long as jobs of it can wait: a stored job whose queue no job of the
    /// build declares never starts.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// [Job("documents.ocr", Queue = "ocr", OtherQueues = ["ocr-premium"])]
    /// public sealed class OcrDocument(…) : IHandler&lt;OcrDocument.Command, Result&lt;Unit&gt;&gt; { … }
    ///
    /// await jobs.EnqueueAsync(command, new JobOptions { Queue = customer.IsPremium ? "ocr-premium" : "ocr" }, ct);
    /// </code>
    /// </example>
    public string[] OtherQueues { get; init; } = [];

    /// <summary>
    /// The name of a <c>[ResiliencePolicy]</c> whose attempts, delays and timeout the job's retries follow. Without one a
    /// job gets ten attempts, ten seconds apart at first, doubling up to an hour, randomized.
    /// </summary>
    public string? Retry { get; init; }

    /// <summary>
    /// How long the job may be postponed in all by <see cref="JobError.RetryAfter"/>, such as <c>"36h"</c> or <c>"3d"</c>:
    /// a number with <c>ms</c>, <c>s</c>, <c>m</c>, <c>h</c> or <c>d</c>, or invariant <see cref="TimeSpan"/> text. One day
    /// when omitted.
    /// </summary>
    /// <remarks>
    /// The delays the handler asked for add up; the one that would pass the limit ends the job as failed
    /// (<see cref="JobError.PostponedTooLongCode"/>). A retry by an operator and a new command under
    /// <see cref="Jobs.WhenWaiting.Replace"/> or <see cref="Jobs.WhenWaiting.Merge"/> start the sum again. A value that
    /// cannot be read, or is not more than zero, is the build error <c>ELJOB015</c>.
    /// </remarks>
    public string? MaxPostponed { get; init; }

    /// <summary>
    /// What an enqueue does when a job of the same name and key already waits: add another (the default), keep the
    /// waiting one, replace it, or merge the two commands. See <see cref="Jobs.WhenWaiting"/>.
    /// </summary>
    public WhenWaiting WhenWaiting { get; init; } = WhenWaiting.Add;

    /// <summary>
    /// What happens to a run that a dead process or a shutdown cut off: run it again (the default), or end the job as
    /// interrupted, for work that must not start again unasked. See <see cref="Jobs.OnInterrupted"/>.
    /// </summary>
    public OnInterrupted OnInterrupted { get; init; } = OnInterrupted.Retry;

    /// <summary>The queue of a job that names none.</summary>
    public const string DefaultQueue = "default";
}
