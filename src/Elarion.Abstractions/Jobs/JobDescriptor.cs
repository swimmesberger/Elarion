using System.Text.Json;

namespace Elarion.Abstractions.Jobs;

/// <summary>
/// One job of a composed module, as the build knows it (ADR-0221): its name and former names, its command and handler,
/// its rules, and the generated code that keys, merges, stores and runs its command, so no path needs reflection.
/// </summary>
/// <remarks>
/// <para>
/// The handler generator emits one per <see cref="JobAttribute"/> handler into the registration of its module, so a
/// module that is switched off registers none and its jobs wait untouched. The job store reads the composed descriptors
/// to enqueue a command by its type and to run a stored job by its name. Application code does not build descriptors;
/// a test may, to run a job store against a handler of its own.
/// </para>
/// <para>
/// The delegates take and return the command as <see cref="object"/>, because one store serves every job; each casts to
/// the command type the descriptor names and fails with <see cref="InvalidCastException"/> for another.
/// </para>
/// </remarks>
public sealed record JobDescriptor {
    /// <summary>The job's stable name, unique among the composed modules.</summary>
    public required string Name { get; init; }

    /// <summary>The names the job had before; a stored job under one of them runs with this handler.</summary>
    public IReadOnlyList<string> Aliases { get; init; } = [];

    /// <summary>The module that declares the job.</summary>
    public required string Module { get; init; }

    /// <summary>The handler class that declares <see cref="JobAttribute"/>.</summary>
    public required Type HandlerType { get; init; }

    /// <summary>The command the job runs; a class that implements <see cref="ICommand"/>.</summary>
    public required Type CommandType { get; init; }

    /// <summary>
    /// The integration event whose delivery to one consumer the job is; <see langword="null"/> for a job a caller
    /// enqueues. Such a job is made by a publish only: <see cref="HandlerType"/> is the consumer, and no command names it.
    /// </summary>
    public Type? EventType { get; init; }

    /// <summary>The queue the job waits in when its enqueue names none.</summary>
    public string Queue { get; init; } = JobAttribute.DefaultQueue;

    /// <summary>
    /// The further queues a job may wait in (<see cref="JobAttribute.OtherQueues"/>), without <see cref="Queue"/>: an
    /// enqueue may name one of them, and every node of the build serves them.
    /// </summary>
    public IReadOnlyList<string> OtherQueues { get; init; } = [];

    /// <summary>The name of the <c>[ResiliencePolicy]</c> its retries follow; <see langword="null"/> for the jobs' default.</summary>
    public string? RetryPolicy { get; init; }

    /// <summary>
    /// How long the job may be postponed in all by <see cref="JobError.RetryAfter"/>
    /// (<see cref="JobAttribute.MaxPostponed"/>), one day unless declared.
    /// </summary>
    public TimeSpan MaxPostponed { get; init; } = TimeSpan.FromDays(1);

    /// <summary>What an enqueue does when a job of the same name and key waits.</summary>
    public WhenWaiting WhenWaiting { get; init; } = WhenWaiting.Add;

    /// <summary>What happens to a run that a dead process or a shutdown cut off.</summary>
    public OnInterrupted OnInterrupted { get; init; } = OnInterrupted.Retry;

    /// <summary>
    /// Whether the handler runs in a transaction of its own, which marks the job done when it commits, so its database
    /// work takes effect once; <see langword="false"/> for a <c>[NoTransaction]</c> handler, whose end the worker writes
    /// after it returned.
    /// </summary>
    public bool RunsInTransaction { get; init; }

    /// <summary>
    /// Whether the job belongs to the application's own store and runs without a context: it is stored without a label
    /// and runs in none, whoever enqueued it. Where the host keeps stores apart, it is kept in the application's own store
    /// with its schedule, and an enqueue of it in another store's open transaction is refused. Set by the build from an
    /// attribute beside <see cref="JobAttribute"/>; <see langword="false"/> for every other job.
    /// </summary>
    public bool OwnStore { get; init; }

    /// <summary>
    /// The key of a command (<c>scope:value</c>, or the scope alone for a constant key), from its
    /// <see cref="JobKeyAttribute"/>; <see langword="null"/> when the job declares none.
    /// </summary>
    public Func<object, string>? Key { get; init; }

    /// <summary>
    /// Whether the jobs of one key run in the order in which their enqueues committed (<see cref="JobKeyAttribute.InOrder"/>).
    /// Needs a <see cref="Key"/> and <see cref="WhenWaiting.Add"/>.
    /// </summary>
    public bool InOrder { get; init; }

    /// <summary>
    /// Whether the jobs behind one that failed for good go on (<see cref="JobKeyAttribute.ContinueAfterFailure"/>). Only
    /// with <see cref="InOrder"/>.
    /// </summary>
    public bool ContinueAfterFailure { get; init; }

    /// <summary>
    /// The scope of the job's <see cref="JobKeyAttribute"/> when it names a member: what the key of a value given to
    /// <see cref="IJobs.FindWaitingAsync{TCommand}(string, CancellationToken)"/> and
    /// <see cref="IJobs.CancelWaitingAsync{TCommand}(string, CancellationToken)"/> is made of, with
    /// <see cref="KeyValueType"/>. <see langword="null"/> without a key, or with a constant one.
    /// </summary>
    public string? KeyScope { get; init; }

    /// <summary>
    /// The type of the key value those calls take: <see cref="string"/>, <see cref="Guid"/>, or <see cref="long"/> for a
    /// member of an integral type or an enum. <see langword="null"/> without a key, or with a constant one.
    /// </summary>
    public Type? KeyValueType { get; init; }

    /// <summary>
    /// The command that replaces a waiting command and the next one, from <see cref="IMergeableJob{TSelf}.Merge"/>, for a
    /// job under <see cref="WhenWaiting.Merge"/>; <see langword="null"/> for every other job.
    /// </summary>
    public Func<object, object, object>? Merge { get; init; }

    /// <summary>
    /// The schedule that enqueues the job by the clock, from <see cref="ScheduleAttribute"/>; <see langword="null"/> for a
    /// job that only a caller enqueues.
    /// </summary>
    public JobSchedule? Schedule { get; init; }

    /// <summary>
    /// Writes a command as the JSON the store keeps, with the metadata of the canonical options, which the module's
    /// generated JSON context describes, so it works on a NativeAOT host.
    /// </summary>
    public required Func<object, JsonSerializerOptions, string> Serialize { get; init; }

    /// <summary>Reads a stored command back, with the metadata of the canonical options.</summary>
    /// <exception cref="JsonException">The JSON is not a command of this job.</exception>
    public required Func<string, JsonSerializerOptions, object> Deserialize { get; init; }

    /// <summary>
    /// Writes the success value of a response of the job's handler (a <c>Result&lt;T&gt;</c>) as JSON with the metadata of
    /// the canonical options, or <see langword="null"/> for a value without content (<c>Unit</c>): the answer a job that
    /// runs as a workflow step keeps for its run (spec 0083, FR-012). <see langword="null"/> for a handler without a value.
    /// </summary>
    public Func<object, JsonSerializerOptions, string?>? SerializeAnswer { get; init; }

    /// <summary>
    /// Runs a command through the handler's whole pipeline, resolved from the given scope's services, and answers the
    /// error of a failed result, or <see langword="null"/> for success. An exception of the handler propagates.
    /// </summary>
    public required Func<IServiceProvider, object, CancellationToken, ValueTask<AppError?>> DispatchAsync { get; init; }
}
