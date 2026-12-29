using System.Text.Json.Serialization;
using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Jobs;

/// <summary>
/// Enqueues, follows, cancels and runs again the jobs of the application (ADR-0221): commands whose handler declares
/// <see cref="JobAttribute"/>. Inject it into a handler or a service; it is scoped, like the unit of work it writes in.
/// </summary>
/// <remarks>
/// <para>
/// An enqueue inside a unit of work (the transaction of a command) writes the job in that transaction: workers see it
/// when the command commits, and it does not exist when the command rolls back. Outside a unit of work the job is
/// stored when the call returns. Cancelling and running again inside a unit of work take effect when it commits.
/// </para>
/// <para>
/// The build rejects an enqueue of a command whose handler in the same compilation has no <c>[Job]</c>
/// (<c>ELJOB004</c>). An enqueue the build cannot judge, of a type parameter or of a command of another assembly,
/// throws when no composed handler with <c>[Job]</c> takes the command.
/// </para>
/// <para>
/// A job belongs to the tenant it was enqueued in. Called in a tenant, <see cref="GetAsync"/>, <see cref="CancelAsync"/>
/// and <see cref="RetryAsync"/> find only that tenant's jobs: a job of another tenant, or of none, answers as an id that
/// does not exist, also when all tenants share one database. Called in no tenant or in the system scope, they find every
/// job of the store.
/// </para>
/// <para>
/// An enqueue with <see cref="JobOptions.OnceKey"/> adds at most one job for the same job, tenant and key, for as long as
/// the store keeps that job (spec 0073). <see cref="FindWaitingAsync{TCommand}(string, CancellationToken)"/> and
/// <see cref="CancelWaitingAsync{TCommand}(string, CancellationToken)"/> find and cancel the one waiting job of a key of a
/// job under <see cref="WhenWaiting.Keep"/>, <see cref="WhenWaiting.Replace"/> or <see cref="WhenWaiting.Merge"/>,
/// without its id; the build rejects them for any other job (<c>ELJOB012</c>).
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class CreateInvoice(ISqlSession sql, IJobs jobs) : IHandler&lt;CreateInvoice.Command, Result&lt;Guid&gt;&gt; {
///     public async ValueTask&lt;Result&lt;Guid&gt;&gt; HandleAsync(Command command, CancellationToken ct) {
///         var id = Guid.CreateVersion7();
///         await sql.InsertAsync(new Invoice { Id = id, … }, ct);
///         await jobs.EnqueueAsync(new SendInvoiceEmail.Command { InvoiceId = id }, ct);
///         return id;
///     }
/// }
/// </code>
/// </example>
[UsesCapability(ElarionCapability.Jobs)]
public interface IJobs {
    /// <summary>Enqueues <paramref name="command"/> as a job that is due now.</summary>
    /// <param name="command">The command its <c>[Job]</c> handler runs; stored as JSON until the job is deleted.</param>
    /// <param name="ct">Cancels the enqueue.</param>
    /// <typeparam name="TCommand">The command type, whose handler declares <see cref="JobAttribute"/>.</typeparam>
    /// <returns>The job's id, and whether it was created or a waiting one was kept, replaced or merged.</returns>
    /// <exception cref="InvalidOperationException">No composed handler with <c>[Job]</c> takes <typeparamref name="TCommand"/>.</exception>
    ValueTask<EnqueuedJob> EnqueueAsync<TCommand>(TCommand command, CancellationToken ct = default)
        where TCommand : class, ICommand;

    /// <summary>Enqueues <paramref name="command"/> as a job due when <paramref name="options"/> say.</summary>
    /// <param name="command">The command its <c>[Job]</c> handler runs; stored as JSON until the job is deleted.</param>
    /// <param name="options">The due time or the delay, not both; the once-key; the queue.</param>
    /// <param name="ct">Cancels the enqueue.</param>
    /// <typeparam name="TCommand">The command type, whose handler declares <see cref="JobAttribute"/>.</typeparam>
    /// <returns>The job's id, and whether it was created or a waiting one was kept, replaced or merged.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="options"/> name both a due time and a delay, an empty once-key, or a queue the job does not declare
    /// (<see cref="JobOptions.Queue"/>); nothing is stored.
    /// </exception>
    /// <exception cref="InvalidOperationException">No composed handler with <c>[Job]</c> takes <typeparamref name="TCommand"/>.</exception>
    ValueTask<EnqueuedJob> EnqueueAsync<TCommand>(TCommand command, JobOptions options, CancellationToken ct = default)
        where TCommand : class, ICommand;

    /// <summary>
    /// The job with <paramref name="id"/> as the store holds it, on any node: its state, attempts, due time, start, end
    /// and last error. For a page that follows a long job, or a command that must know whether a job already ran.
    /// </summary>
    /// <param name="id">The id an enqueue answered.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>
    /// The job, or <see langword="null"/> when no job has the id, it ended and was deleted after its retention, or, called
    /// in a tenant, it is a job of another tenant or of none.
    /// </returns>
    ValueTask<JobInfo?> GetAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Cancels the job with <paramref name="id"/>: a waiting job never runs; a running job's cancellation token is
    /// cancelled on the node that runs it, and the job ends as cancelled when its handler stops for it. A job of an ordered
    /// key (<see cref="JobKeyAttribute.InOrder"/>) that failed or was interrupted and blocks the jobs behind it is skipped:
    /// it ends as cancelled, and the next one is due.
    /// </summary>
    /// <param name="id">The id an enqueue answered.</param>
    /// <param name="ct">Cancels the request, not the job.</param>
    /// <returns>
    /// Whether the job was cancelled, asked to stop, or had already ended; <see cref="JobCancelOutcome.NotFound"/>, with
    /// nothing changed, for a job of another tenant or of none when called in a tenant.
    /// </returns>
    ValueTask<JobCancelOutcome> CancelAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Lets a failed, interrupted or cancelled job wait again, due now and with a fresh number of attempts, as if it
    /// were new. For an operator who fixed what made it fail, or who decided that an interrupted job may run again. The
    /// job keeps the state it saved (<see cref="IJobContext.SaveAsync{T}"/>), so it goes on where it stopped, and its
    /// last progress until it reports again. A job of an ordered key (<see cref="JobKeyAttribute.InOrder"/>) that blocks
    /// the jobs behind it runs in its place; one that gave its place up, because it was cancelled or the key goes on after
    /// a failure, goes behind the jobs of its key that wait.
    /// </summary>
    /// <param name="id">The id an enqueue answered.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns>
    /// Whether the job waits again; refused when it has not ended, ended with success or as superseded, or when a newer job
    /// of its tenant, name and key waits under <see cref="WhenWaiting.Keep"/>, <see cref="WhenWaiting.Replace"/> or
    /// <see cref="WhenWaiting.Merge"/>. <see cref="JobRetryOutcome.NotFound"/>, with nothing changed, for a job of another
    /// tenant or of none when called in a tenant. <see cref="JobRetryOutcome.RecordedByParent"/> for the job of a workflow's
    /// step whose end the run has recorded, or whose run has ended: the run would not learn of another answer, so the run is
    /// what goes on.
    /// </returns>
    ValueTask<JobRetryOutcome> RetryAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// The job of <typeparamref name="TCommand"/> that waits under <paramref name="key"/> in the caller's tenant, or under
    /// a former name of the job: for a page that shows a deadline. It takes no lock and does not wait for another
    /// transaction, so a command that moved the job and has not committed yet leaves the page with the time before.
    /// </summary>
    /// <param name="key">The value of the command's <see cref="JobKeyAttribute"/> member, a <see cref="string"/>.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <typeparam name="TCommand">
    /// The command of a job under <see cref="WhenWaiting.Keep"/>, <see cref="WhenWaiting.Replace"/> or
    /// <see cref="WhenWaiting.Merge"/>, whose <see cref="JobKeyAttribute"/> names a member of this type; the build rejects
    /// any other (<c>ELJOB012</c>).
    /// </typeparam>
    /// <returns>The waiting job, or <see langword="null"/> when none waits under the key: it runs, ended, or never was.</returns>
    /// <exception cref="InvalidOperationException">
    /// The build could not judge the call, and the job may wait many times under one key, or its key is no
    /// <see cref="string"/>; or no composed handler with <c>[Job]</c> takes <typeparamref name="TCommand"/>.
    /// </exception>
    ValueTask<JobInfo?> FindWaitingAsync<TCommand>(string key, CancellationToken ct = default)
        where TCommand : class, ICommand;

    /// <inheritdoc cref="FindWaitingAsync{TCommand}(string, CancellationToken)" />
    /// <param name="key">The value of the command's <see cref="JobKeyAttribute"/> member, a <see cref="Guid"/>.</param>
    /// <param name="ct">Cancels the read.</param>
    ValueTask<JobInfo?> FindWaitingAsync<TCommand>(Guid key, CancellationToken ct = default)
        where TCommand : class, ICommand;

    /// <inheritdoc cref="FindWaitingAsync{TCommand}(string, CancellationToken)" />
    /// <param name="key">
    /// The value of the command's <see cref="JobKeyAttribute"/> member, of an integral type, or an enum's underlying value.
    /// </param>
    /// <param name="ct">Cancels the read.</param>
    ValueTask<JobInfo?> FindWaitingAsync<TCommand>(long key, CancellationToken ct = default)
        where TCommand : class, ICommand;

    /// <summary>
    /// Cancels the job of <typeparamref name="TCommand"/> that waits under <paramref name="key"/> in the caller's tenant,
    /// or under a former name of the job, so it never runs, and the caller never had to store its id: a deadline that is
    /// no longer needed. Inside a unit of work it takes effect when that commits. A job that runs goes on.
    /// </summary>
    /// <param name="key">The value of the command's <see cref="JobKeyAttribute"/> member, a <see cref="string"/>.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <typeparam name="TCommand">
    /// The command of a job under <see cref="WhenWaiting.Keep"/>, <see cref="WhenWaiting.Replace"/> or
    /// <see cref="WhenWaiting.Merge"/>, whose <see cref="JobKeyAttribute"/> names a member of this type; the build rejects
    /// any other (<c>ELJOB012</c>).
    /// </typeparam>
    /// <returns>Whether the waiting job was cancelled, the job of the key runs, or none exists.</returns>
    /// <exception cref="InvalidOperationException">
    /// The build could not judge the call, and the job may wait many times under one key, or its key is no
    /// <see cref="string"/>; or no composed handler with <c>[Job]</c> takes <typeparamref name="TCommand"/>.
    /// </exception>
    /// <example>
    /// <code>
    /// CancelWaitingOutcome outcome = await jobs.CancelWaitingAsync&lt;CancelUnpaidOrder.Command&gt;(orderId, ct);
    /// </code>
    /// </example>
    ValueTask<CancelWaitingOutcome> CancelWaitingAsync<TCommand>(string key, CancellationToken ct = default)
        where TCommand : class, ICommand;

    /// <inheritdoc cref="CancelWaitingAsync{TCommand}(string, CancellationToken)" />
    /// <param name="key">The value of the command's <see cref="JobKeyAttribute"/> member, a <see cref="Guid"/>.</param>
    /// <param name="ct">Cancels the request.</param>
    ValueTask<CancelWaitingOutcome> CancelWaitingAsync<TCommand>(Guid key, CancellationToken ct = default)
        where TCommand : class, ICommand;

    /// <inheritdoc cref="CancelWaitingAsync{TCommand}(string, CancellationToken)" />
    /// <param name="key">
    /// The value of the command's <see cref="JobKeyAttribute"/> member, of an integral type, or an enum's underlying value.
    /// </param>
    /// <param name="ct">Cancels the request.</param>
    ValueTask<CancelWaitingOutcome> CancelWaitingAsync<TCommand>(long key, CancellationToken ct = default)
        where TCommand : class, ICommand;
}

/// <summary>When an enqueued job is due: at a time, or after a delay. Without either, it is due now.</summary>
/// <example>
/// <code>
/// await jobs.EnqueueAsync(new Remind.Command { OrderId = id }, new JobOptions { Delay = TimeSpan.FromDays(3) }, ct);
/// </code>
/// </example>
public sealed record JobOptions {
    /// <summary>The time before which the job does not start; one in the past is due now.</summary>
    public DateTimeOffset? DueAt { get; init; }

    /// <summary>How long from the enqueue, on the application's clock, before the job may start.</summary>
    public TimeSpan? Delay { get; init; }

    /// <summary>
    /// Makes the enqueue happen once: a later enqueue of the same job with the same key in the same tenant adds no job and
    /// answers the first one's id with <see cref="EnqueueOutcome.AlreadyEnqueued"/>, also when both run at once on two
    /// nodes, and also after the job ended, for as long as the store keeps it (its retention). A rollback frees the key.
    /// <see langword="null"/>, the default, enqueues every time.
    /// </summary>
    /// <remarks>
    /// The key holds per job, not across jobs: one event that enqueues two jobs under its id adds both. Unlike
    /// <c>[Idempotent]</c>, which repeats the answer of a command, it only keeps the job from being added twice.
    /// </remarks>
    /// <example>
    /// <code>
    /// await jobs.EnqueueAsync(new BookPayment.Command(paymentId), new JobOptions { OnceKey = $"provider:{eventId}" }, ct);
    /// </code>
    /// </example>
    public string? OnceKey { get; init; }

    /// <summary>
    /// The queue the job waits in: the <see cref="JobAttribute.Queue"/> of its job or one of its
    /// <see cref="JobAttribute.OtherQueues"/>. <see langword="null"/>, the default, is the job's <see cref="JobAttribute.Queue"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The job keeps the queue through a retry, a takeover after a crash and a retry by an operator. When a job of the same
    /// key waits, <see cref="WhenWaiting.Replace"/> and <see cref="WhenWaiting.Merge"/> move it to this queue, and
    /// <see cref="WhenWaiting.Keep"/> leaves it in its own; an enqueue that <see cref="OnceKey"/> answers changes nothing.
    /// </para>
    /// <para>
    /// The queue decides when the job starts beside other work: a node serves a queue of a higher priority first
    /// (<c>Elarion:Queues:ByName:{name}:Priority</c>), and a queue below waits for as long as the queues above have due work
    /// they may start. A <c>PerNode</c> limit on the higher queue keeps the remaining places for the queues below.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// await jobs.EnqueueAsync(new OcrDocument.Command { DocumentId = id }, new JobOptions { Queue = "ocr-premium" }, ct);
    /// </code>
    /// </example>
    public string? Queue { get; init; }

    /// <summary>
    /// The role the job belongs to, or <see langword="null"/>, the default, for a job every node may run: only a process
    /// that holds the role's lease (<see cref="Coordination.IRoleLease"/>) starts it, and while none holds it, the job
    /// waits. For work that must run beside something only the holder of the role has, such as the connections of a
    /// gateway.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The process looks at its lease again right before the job starts: when the role moved meanwhile, the job waits
    /// again and no attempt is used up. A role lost while the job runs does not stop it.
    /// </para>
    /// <para>
    /// The job keeps the role through a retry and a takeover after a crash. When a job of the same key waits,
    /// <see cref="WhenWaiting.Replace"/> and <see cref="WhenWaiting.Merge"/> give it this role, and
    /// <see cref="WhenWaiting.Keep"/> leaves it its own.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// await jobs.EnqueueAsync(new PushFirmware.Command { DeviceId = id }, new JobOptions { Role = "gateway" }, ct);
    /// </code>
    /// </example>
    public string? Role { get; init; }
}

/// <summary>What an enqueue did: the job's id, and whether it created the job or changed one that waited.</summary>
public sealed record EnqueuedJob {
    /// <summary>
    /// The id of the job that will run the command: the new one, or the waiting one that was kept, replaced or merged
    /// into. Follow, cancel or run it again with <see cref="IJobs"/>.
    /// </summary>
    public required Guid Id { get; init; }

    /// <summary>Whether the job was created, or a waiting one was kept, replaced or merged.</summary>
    public required EnqueueOutcome Outcome { get; init; }
}

/// <summary>What an enqueue did, by the <see cref="WhenWaiting"/> rule of the job. Written to JSON by its member name (spec 0082).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<EnqueueOutcome>))]
public enum EnqueueOutcome {
    /// <summary>A new job waits.</summary>
    Created,

    /// <summary>A job of the name and key already waited and stays as it was, due at the earlier of the two times.</summary>
    Kept,

    /// <summary>A job of the name and key already waited and now carries the new command and due time.</summary>
    Replaced,

    /// <summary>A job of the name and key already waited and now carries the merged command and the new due time.</summary>
    Merged,

    /// <summary>
    /// An enqueue with the same <see cref="JobOptions.OnceKey"/> came first: no job was added and nothing changed; the id
    /// is the job that took that enqueue, which may wait, run or have ended.
    /// </summary>
    AlreadyEnqueued
}

/// <summary>Where a job stands. Written to JSON by its member name (spec 0082).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<JobState>))]
public enum JobState {
    /// <summary>Not started yet, or waiting for its next attempt after a failure or an interrupted run.</summary>
    Waiting,

    /// <summary>A worker runs it.</summary>
    Running,

    /// <summary>Its handler succeeded.</summary>
    Succeeded,

    /// <summary>Its last attempt failed, or its handler answered an error that trying again cannot change.</summary>
    Failed,

    /// <summary>
    /// A dead process or a shutdown cut off a run of a job that must not start again unasked
    /// (<see cref="OnInterrupted.Fail"/>), or its process died three times.
    /// </summary>
    Interrupted,

    /// <summary>Someone cancelled it.</summary>
    Cancelled,

    /// <summary>It would have waited again while a newer job of its name and key waited in its place.</summary>
    Superseded
}

/// <summary>
/// A job as the store holds it, answered by <see cref="IJobs.GetAsync"/>: everything but its command and its saved state.
/// </summary>
public sealed record JobInfo {
    /// <summary>The job's id.</summary>
    public required Guid Id { get; init; }

    /// <summary>The job's name, as its <see cref="JobAttribute"/> declared it when the job was enqueued.</summary>
    public required string Name { get; init; }

    /// <summary>The job's key (<c>scope:value</c>, or the scope alone), or <see langword="null"/> without a <see cref="JobKeyAttribute"/>.</summary>
    public string? Key { get; init; }

    /// <summary>The queue the job waits in.</summary>
    public required string Queue { get; init; }

    /// <summary>
    /// The role whose holder alone runs the job (<see cref="JobOptions.Role"/>), or <see langword="null"/> when every node
    /// may.
    /// </summary>
    public string? Role { get; init; }

    /// <summary>Where the job stands.</summary>
    public required JobState State { get; init; }

    /// <summary>
    /// How often a worker started it, an interrupted run included. A postponed start is none: <see cref="Postponement"/> says
    /// how often there was one.
    /// </summary>
    public required int Attempts { get; init; }

    /// <summary>When the job was enqueued.</summary>
    public required DateTimeOffset EnqueuedAt { get; init; }

    /// <summary>The time before which the job does not start, or did not start.</summary>
    public required DateTimeOffset DueAt { get; init; }

    /// <summary>
    /// Whether the job waits behind another job of its ordered key (<see cref="JobKeyAttribute.InOrder"/>), whatever its
    /// <see cref="DueAt"/> says: it starts once every job before it gave its place up.
    /// </summary>
    public bool Blocked { get; init; }

    /// <summary>
    /// Whether the job failed or was interrupted and keeps its place in its ordered key
    /// (<see cref="JobKeyAttribute.InOrder"/>), so no job behind it starts until it is run again
    /// (<see cref="IJobs.RetryAsync"/>) or skipped (<see cref="IJobs.CancelAsync"/>).
    /// </summary>
    public bool HoldsKey { get; init; }

    /// <summary>When the last attempt started; <see langword="null"/> before the first.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>When the job ended; <see langword="null"/> while it waits or runs.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>
    /// The time a run of a schedule was planned for, the latest of those it covers (<see cref="IJobContext.PlannedFor"/>);
    /// <see langword="null"/> for a job enqueued otherwise.
    /// </summary>
    public DateTimeOffset? PlannedFor { get; init; }

    /// <summary>
    /// The error of the last attempt that failed: the error its handler answered, or an internal error that names the
    /// exception it threw. <see langword="null"/> while no attempt failed. A postponement
    /// (<see cref="AppError.RetryAfter"/>) is no failure and does not change it; <see cref="Postponement"/> tells of it.
    /// </summary>
    public AppError? LastError { get; init; }

    /// <summary>
    /// How the job's handler postponed it (<see cref="AppError.RetryAfter"/>); <see langword="null"/> while it did not
    /// since the job was enqueued, retried by an operator, or given a new command.
    /// </summary>
    public JobPostponement? Postponement { get; init; }

    /// <summary>
    /// The latest progress the job reported (<see cref="IJobContext.ReportAsync"/>), in this attempt or an earlier one;
    /// <see langword="null"/> while it never reported. Its time tells a report of an earlier attempt from one of the
    /// running attempt.
    /// </summary>
    public JobProgress? Progress { get; init; }

    /// <summary>
    /// What a package built on jobs enqueued the job for (<see cref="IJobStore"/>), such as the workflow run whose step it
    /// runs; <see langword="null"/> for every other job.
    /// </summary>
    public JobParent? Parent { get; init; }

    /// <summary>
    /// The trace the job was enqueued in, as 32 hexadecimal digits: that of the request, the job or the workflow run which
    /// asked for it. <see langword="null"/> for a job nobody traced, such as the run of a schedule.
    /// </summary>
    public string? TraceId { get; init; }
}

/// <summary>What a job works for: a record of the package that enqueued it.</summary>
/// <param name="Resource">The kind of the record, as an audit record names it: <c>workflows.runs</c> for a workflow run.</param>
/// <param name="Id">The record's id.</param>
public sealed record JobParent(string Resource, Guid Id);

/// <summary>How a job was postponed because its handler answered <see cref="AppError.RetryAfter"/> (spec 0092).</summary>
public sealed record JobPostponement {
    /// <summary>
    /// Whether the job waits now because of its last postponement; <see langword="false"/> once it started again, whatever
    /// became of it since.
    /// </summary>
    public required bool Waits { get; init; }

    /// <summary>How often the job was postponed.</summary>
    public required int Count { get; init; }

    /// <summary>How long the job was postponed in all: the sum of the delays its handler asked for.</summary>
    public required TimeSpan Total { get; init; }

    /// <summary>
    /// How long the job may be postponed in all (<see cref="JobAttribute.MaxPostponed"/>), as the build of the answering node
    /// declares it; <see langword="null"/> for a job that build does not know.
    /// </summary>
    public TimeSpan? Limit { get; init; }

    /// <summary>What the job waited for, as its handler said it last.</summary>
    public string? Reason { get; init; }
}

/// <summary>How far a job is, as it reported it last (<see cref="IJobContext.ReportAsync"/>).</summary>
public sealed record JobProgress {
    /// <summary>How far the job is, from 0 to 100; <see langword="null"/> when it could not tell.</summary>
    public int? Percent { get; init; }

    /// <summary>What the job did then, such as "page 4 of 10"; <see langword="null"/> when it said nothing.</summary>
    public string? Text { get; init; }

    /// <summary>When the job reported it, on the application's clock.</summary>
    public required DateTimeOffset ReportedAt { get; init; }
}

/// <summary>What <see cref="IJobs.CancelAsync"/> did. Written to JSON by its member name (spec 0082).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<JobCancelOutcome>))]
public enum JobCancelOutcome {
    /// <summary>
    /// The job waited, or it had failed and blocked the jobs of its ordered key, and now never runs.
    /// </summary>
    Cancelled,

    /// <summary>The job runs, and its cancellation token is being cancelled; it ends as cancelled when its handler stops.</summary>
    StopRequested,

    /// <summary>The job had already ended; nothing changed.</summary>
    AlreadyEnded,

    /// <summary>No job has the id, or, called in a tenant, the job is one of another tenant or of none; nothing changed.</summary>
    NotFound
}

/// <summary>What <see cref="IJobs.CancelWaitingAsync{TCommand}(string, CancellationToken)"/> did. Written to JSON by its member name (spec 0082).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CancelWaitingOutcome>))]
public enum CancelWaitingOutcome {
    /// <summary>The job waited under the key, and now never runs.</summary>
    Cancelled,

    /// <summary>No job waits under the key, but one runs; it goes on, and nothing changed.</summary>
    Running,

    /// <summary>No job of the key waits or runs in the caller's tenant; nothing changed.</summary>
    NotFound
}

/// <summary>What <see cref="IJobs.RetryAsync"/> did. Written to JSON by its member name (spec 0082).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<JobRetryOutcome>))]
public enum JobRetryOutcome {
    /// <summary>The job waits again, due now, with a fresh number of attempts.</summary>
    Waiting,

    /// <summary>The job has not ended, or ended with success or as superseded; nothing changed.</summary>
    NotRetryable,

    /// <summary>A newer job of its tenant, name and key waits under a <see cref="WhenWaiting"/> rule; nothing changed.</summary>
    NewerWaits,

    /// <summary>
    /// The job ran for a workflow run, which has recorded how it ended or has ended itself, and would not learn of another
    /// answer; nothing changed. Repair the run instead: <see cref="JobInfo.Parent"/> names it.
    /// </summary>
    RecordedByParent,

    /// <summary>No job has the id, or, called in a tenant, the job is one of another tenant or of none; nothing changed.</summary>
    NotFound
}
