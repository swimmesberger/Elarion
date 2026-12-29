namespace Elarion.Abstractions.Jobs;

/// <summary>
/// Tells a handler whether its scope runs a job, and which (ADR-0221). Inject it into any handler or service: outside a
/// job it answers <see cref="IsJob"/> <see langword="false"/>, so a handler that runs both in a job and when another
/// handler sends its command can tell the two apart, and a handler that injects it works without the jobs package.
/// </summary>
/// <remarks>
/// <para>
/// The scope of a job's run is the scope of its handler, so a handler that the job's handler calls in process sees the
/// same job.
/// </para>
/// <para>
/// The id is the same in every attempt of a job. A <c>[NoTransaction]</c> job runs at least once, so use the id as the
/// idempotency key towards another system: a payment provider that refuses a second charge under one key, a mail
/// service that drops a message id it has sent.
/// </para>
/// <para>
/// A long job says how far it is with <see cref="ReportAsync"/>, which every node answers in <see cref="JobInfo.Progress"/>,
/// and keeps its place with <see cref="SaveAsync{T}"/>, so the next attempt, a takeover after a crash and a retry by an
/// operator go on where it stopped (<see cref="LoadAsync{T}"/>). Outside a job the three do nothing and answer nothing, so
/// a handler that also runs outside a job needs no check.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Job("payments.capture"), NoTransaction]
/// public sealed class Capture(IJobContext job, IPaymentProvider provider) : IHandler&lt;Capture.Command&gt; {
///     public async ValueTask&lt;Result&gt; HandleAsync(Command command, CancellationToken ct) {
///         await provider.CaptureAsync(command.PaymentId, idempotencyKey: job.Id.ToString("N"), ct);
///         return Result.Success();
///     }
/// }
/// </code>
/// A long job that reports its progress and goes on after a crash:
/// <code>
/// [Job("reports.export"), NoTransaction]
/// public sealed class Export(IJobContext job, IHandlerSender sender, IPages pages) : IHandler&lt;Export.Command&gt; {
///     public async ValueTask&lt;Result&gt; HandleAsync(Command command, CancellationToken ct) {
///         var cursor = await job.LoadAsync&lt;ExportCursor&gt;(ct) ?? new ExportCursor(0);
///         var count = await pages.CountAsync(command.ReportId, ct);
///         for (var page = cursor.Page + 1; page &lt;= count; page++) {
///             await sender.SendAsync(new ExportPage.Command(command.ReportId, page), ct); // a transaction of its own
///             await job.SaveAsync(new ExportCursor(page), ct);
///             await job.ReportAsync(page * 100 / count, $"page {page} of {count}", ct);
///         }
///         return Result.Success();
///     }
/// }
/// </code>
/// </example>
public interface IJobContext {
    /// <summary>The longest text <see cref="ReportAsync"/> takes, in characters: a status line, not a log.</summary>
    const int MaxProgressTextLength = 256;

    /// <summary>
    /// The largest state <see cref="SaveAsync{T}"/> takes, in bytes of its JSON as UTF-8 (64 KB): a cursor, not a result.
    /// </summary>
    const int MaxStateBytes = 64 * 1024;

    /// <summary>
    /// How often <see cref="ReportAsync"/> writes to the database at most, per job, however often it is called: two
    /// seconds.
    /// </summary>
    static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(2);

    /// <summary>Whether this scope runs a job.</summary>
    bool IsJob { get; }

    /// <summary>
    /// The id of the job this scope runs, the same in every attempt; <see langword="null"/> outside a job. For code that runs
    /// both inside and outside a job; a handler that needs the id reads <see cref="Id"/>.
    /// </summary>
    Guid? JobId { get; }

    /// <summary>
    /// The id of the job this scope runs, the same in every attempt: <see cref="JobId"/> without the
    /// <see langword="null"/>, for a job's handler that uses it as an idempotency key (<c>job.Id.ToString("N")</c>). Inside a
    /// step of a workflow run, the step's id.
    /// </summary>
    /// <remarks>
    /// A <c>[Job]</c> handler is a handler: a user, a test or another handler can send it outside a job too, where there is
    /// no id to answer. Read there, <see cref="Id"/> throws, as <see cref="Nullable{T}.Value"/> does, with a message that
    /// says so; a handler that runs both ways reads <see cref="JobId"/> or checks <see cref="IsJob"/>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The scope runs no job.</exception>
    Guid Id => JobId ?? throw new InvalidOperationException(
        "IJobContext.Id was read in a scope that runs no job, so there is no job id: the handler was sent outside a job, "
        + "by a user, a test or another handler. A handler that also runs outside a job reads IJobContext.JobId, which is "
        + "null there, or checks IJobContext.IsJob first.");

    /// <summary>Which attempt this is, starting at 1 and counting interrupted runs, not postponed ones, and starting again once
    /// an operator retried the job; 0 outside a job.</summary>
    int Attempt { get; }

    /// <summary>
    /// The time a run of a <see cref="ScheduleAttribute">schedule</see> was planned for: for a run that covers several
    /// times, such as the one run after a downtime, the latest of them. <see langword="null"/> for a job enqueued
    /// otherwise, and outside a job. A handler compares it with the clock to tell that a run comes too late.
    /// </summary>
    /// <example>
    /// <code>
    /// if (job.PlannedFor is { } planned &amp;&amp; time.GetUtcNow() - planned &gt; TimeSpan.FromHours(2))
    ///     return Result.Success(); // the morning report is of no use in the afternoon
    /// </code>
    /// </example>
    DateTimeOffset? PlannedFor { get; }

    /// <summary>
    /// The type of the command the job of this scope runs, by which a job is known (<see cref="JobDescriptor.CommandType"/>);
    /// <see langword="null"/> outside a job.
    /// </summary>
    Type? CommandType { get; }

    /// <summary>
    /// The name of the job this scope runs, when its schedule runs it once in every store of the host;
    /// <see langword="null"/> otherwise, as on a host with one store. Code that would visit every store itself refuses to
    /// start in such a job, as the loop across tenants does (spec 0069, FR-023).
    /// </summary>
    string? ScheduledInEveryStore { get; }

    /// <summary>
    /// Stores how far the running job is, so that <see cref="IJobs.GetAsync"/> and the operations of the Jobs module
    /// answer it on every node (<see cref="JobInfo.Progress"/>), with the time of the report on the application's clock.
    /// Does nothing outside a job.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Call it as often as is convenient, for every row if that is simplest: it writes at most once per
    /// <see cref="ProgressInterval"/> per job. A report held back is written when the interval has passed, or with the end
    /// of the attempt, in the statement that ends it; a later report replaces an earlier one that was not written yet.
    /// </para>
    /// <para>
    /// Progress is not part of the job's transaction: a report is written on a connection of its own, so it is seen while
    /// the job runs and stays when the attempt fails. In a job that runs in the command transaction, a report made while
    /// that transaction holds the job's row (after <see cref="SaveAsync{T}"/>) or, on SQLite, while it is open at all, is
    /// held back rather than waited for, and written once it can be or with the end of the attempt. The last report stays
    /// when the next attempt starts, until that attempt reports; its time says how old it is. A new command under
    /// <see cref="WhenWaiting.Replace"/> or <see cref="WhenWaiting.Merge"/> clears it.
    /// </para>
    /// </remarks>
    /// <param name="percent">How far the job is, from 0 to 100, or <see langword="null"/> when it cannot tell.</param>
    /// <param name="text">
    /// What it does now, such as "page 4 of 10", at most <see cref="MaxProgressTextLength"/> characters, or
    /// <see langword="null"/>. An operator reads it, so it carries no personal data the operator may not see.
    /// </param>
    /// <param name="ct">Cancels the write; the report then stays held back.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="percent"/> is below 0 or above 100, or <paramref name="text"/> is longer than
    /// <see cref="MaxProgressTextLength"/>; checked outside a job too.
    /// </exception>
    ValueTask ReportAsync(int? percent, string? text, CancellationToken ct = default);

    /// <summary>
    /// Keeps <paramref name="state"/> as the job's one state value, which <see cref="LoadAsync{T}"/> answers in this and
    /// every later attempt of the job: after a failure, after a takeover when the process died, and after a retry by an
    /// operator. Does nothing outside a job.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The state is written where the scope's other database work is written: in the transaction that is open on the
    /// scope's SQL session, and committed when the call returns when none is. In a job that runs in the command
    /// transaction it therefore commits or rolls back with the attempt, and a failed attempt leaves the state of the one
    /// before; there the write holds the job's row until the transaction ends, so a cancel of the job waits for that. A
    /// <c>[NoTransaction]</c> job that saves after each step, each step a command with a transaction of its own, keeps its
    /// place across a crash; save inside the step's command to commit the state with the step's work.
    /// </para>
    /// <para>
    /// The state is stored as JSON through the application's source-generated metadata, as a command is: the generator
    /// adds the <typeparamref name="T"/> of every call written in a module to that module's JSON metadata, so no
    /// <c>JsonSerializerContext</c> is needed. A <typeparamref name="T"/> the build cannot know, a type parameter of a
    /// generic helper, is <c>ELJOB014</c>; a shape the generator leaves to a context is <c>ELRPC016</c>. It is not part of
    /// <see cref="JobInfo"/>, nor of a list of jobs; the operation <c>jobs.get</c> answers it. Saving replaces the state;
    /// there is no call that clears it, save a value that means "from the start" instead. A new command under
    /// <see cref="WhenWaiting.Replace"/> or <see cref="WhenWaiting.Merge"/> clears it, since it belongs to the old
    /// command; <see cref="WhenWaiting.Keep"/>, a retry and a takeover keep it.
    /// </para>
    /// </remarks>
    /// <param name="state">The state: a cursor, at most <see cref="MaxStateBytes"/> bytes as JSON.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <typeparam name="T">The state's type: a concrete type, which the module's generated JSON metadata describes.</typeparam>
    /// <exception cref="ArgumentNullException"><paramref name="state"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The state is larger than <see cref="MaxStateBytes"/> as JSON; the message names its size, and nothing is stored.
    /// </exception>
    /// <exception cref="InvalidOperationException"><typeparamref name="T"/> has no JSON metadata.</exception>
    ValueTask SaveAsync<T>(T state, CancellationToken ct = default) where T : class;

    /// <summary>
    /// The state the job saved last and that committed, as the scope's SQL session sees it, so a save of this attempt
    /// that is not committed yet is seen inside its transaction; <see langword="null"/> when the job never saved one, and
    /// outside a job. Read from the database when it is called, never with the claim of the job.
    /// </summary>
    /// <param name="ct">Cancels the read.</param>
    /// <typeparam name="T">The type the state was saved as, or one its JSON reads as.</typeparam>
    /// <returns>The state, or <see langword="null"/>.</returns>
    /// <exception cref="InvalidOperationException"><typeparamref name="T"/> has no JSON metadata.</exception>
    /// <exception cref="System.Text.Json.JsonException">The stored state cannot be read as <typeparamref name="T"/>.</exception>
    ValueTask<T?> LoadAsync<T>(CancellationToken ct = default) where T : class;
}
