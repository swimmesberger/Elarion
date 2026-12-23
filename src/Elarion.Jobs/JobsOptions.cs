using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Elarion.Jobs;

/// <summary>
/// Configures the job store and its worker (ADR-0221), from the section <c>Elarion:Jobs</c> of the host's configuration
/// and from code. The worker reads the options at every claim, so a changed queue limit applies without a restart.
/// </summary>
/// <example>
/// <code>
/// "Elarion": {
///   "Jobs": {
///     "MaxConcurrentJobs": 4,
///     "Queues": { "deploy": { "PerNode": 1, "AcrossNodes": 2 } }
///   }
/// }
/// </code>
/// </example>
public sealed class JobsOptions {
    /// <summary>The configuration section the options are read from.</summary>
    public const string SectionName = "Elarion:Jobs";

    /// <summary>
    /// Whether this node runs jobs. <see langword="false"/> on a node that only enqueues (FR-026): it still enqueues,
    /// follows, cancels and runs jobs again. Read once, when the host starts. Defaults to <see langword="true"/>.
    /// </summary>
    public bool RunWorker { get; set; } = true;

    /// <summary>
    /// How many jobs this node runs at once, across its queues. Defaults to 10. The deliveries of integration events, the
    /// jobs of the queue <c>events</c>, have places of their own beside these: 10 unless <c>Queues:events:PerNode</c> says
    /// otherwise, so long jobs never keep an event waiting.
    /// </summary>
    public int MaxConcurrentJobs { get; set; } = 10;

    /// <summary>
    /// How long the worker waits between claims when nothing woke it. A job enqueued on this node wakes it after the
    /// commit; one enqueued on another node waits up to this long, unless that node woke it (<see cref="WakeOtherNodes"/>).
    /// Defaults to 1 second.
    /// </summary>
    public TimeSpan PollingInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Whether nodes wake each other on PostgreSQL (spec 0073): a node that commits a job that is due and that its own
    /// worker cannot start (it runs none, or has no free place for the job's queue) sends a hint after the commit, and the
    /// workers of the other nodes look at once instead of at their next poll. A hint can be lost; the job then starts at a
    /// poll. Turned off, a node neither sends hints nor listens for them, and holds no connection for them. Sending reads
    /// the value at every commit, listening when the worker starts. Has no effect on SQLite, where the workers poll.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool WakeOtherNodes { get; set; } = true;

    /// <summary>How long a job that succeeded, was cancelled or superseded is kept. Defaults to 7 days.</summary>
    public TimeSpan SucceededRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How long a job that failed or was interrupted is kept. Defaults to 90 days.</summary>
    public TimeSpan FailedRetention { get; set; } = TimeSpan.FromDays(90);

    /// <summary>
    /// How long a shutdown waits for the running jobs before it cancels their tokens. Defaults to 10 seconds.
    /// </summary>
    public TimeSpan ShutdownGrace { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The limits of the queues, by queue name; a queue without an entry is limited by <see cref="MaxConcurrentJobs"/> only.</summary>
    public Dictionary<string, JobQueueOptions> Queues { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// How many jobs of <paramref name="queue"/> this node runs at once, or <see langword="null"/> without a limit of its
    /// own: the queue of the events has one also when none is set.
    /// </summary>
    internal int? PerNodeOf(string queue) {
        return (Queues.TryGetValue(queue, out var limits) ? limits.PerNode : null)
               ?? (queue == EventJobs.Queue ? EventJobs.DefaultPerNode : null);
    }

    /// <summary>Reads the values <paramref name="section"/> sets; a value it does not set keeps what code gave it.</summary>
    internal void ReadFrom(IConfiguration section) {
        RunWorker = ReadBool(section, nameof(RunWorker), RunWorker);
        MaxConcurrentJobs = ReadInt(section, nameof(MaxConcurrentJobs), MaxConcurrentJobs);
        PollingInterval = ReadSpan(section, nameof(PollingInterval), PollingInterval);
        WakeOtherNodes = ReadBool(section, nameof(WakeOtherNodes), WakeOtherNodes);
        SucceededRetention = ReadSpan(section, nameof(SucceededRetention), SucceededRetention);
        FailedRetention = ReadSpan(section, nameof(FailedRetention), FailedRetention);
        ShutdownGrace = ReadSpan(section, nameof(ShutdownGrace), ShutdownGrace);
        foreach (var queue in section.GetSection(nameof(Queues)).GetChildren()) {
            var limits = Queues.TryGetValue(queue.Key, out var existing) ? existing : new JobQueueOptions();
            // Zero keeps the node out of the queue; no other count has a meaning for it.
            limits.PerNode = ReadOptionalInt(queue, nameof(JobQueueOptions.PerNode), minimum: 0) ?? limits.PerNode;
            limits.AcrossNodes = ReadOptionalInt(queue, nameof(JobQueueOptions.AcrossNodes)) ?? limits.AcrossNodes;
            limits.Priority = ReadPriority(queue) ?? limits.Priority;
            limits.Weight = ReadWeight(queue) ?? limits.Weight;
            Queues[queue.Key] = limits;
        }
    }

    private static bool ReadBool(IConfiguration section, string key, bool fallback) {
        var value = section[key];
        if (string.IsNullOrWhiteSpace(value)) return fallback;

        return bool.TryParse(value, out var parsed)
            ? parsed
            : throw new InvalidOperationException($"The configuration value '{SectionName}:{key}' must be true or false.");
    }

    private static int ReadInt(IConfiguration section, string key, int fallback) {
        return ReadOptionalInt(section, key) ?? fallback;
    }

    private static int? ReadOptionalInt(IConfiguration section, string key, int minimum = 1) {
        var value = section[key];
        if (string.IsNullOrWhiteSpace(value)) return null;

        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed >= minimum
            ? parsed
            : throw new InvalidOperationException(
                $"The configuration value '{(section as IConfigurationSection)?.Path ?? SectionName}:{key}' must be "
                + (minimum == 0 ? "zero or a positive integer." : "a positive integer."));
    }

    // Spec 0084, FR-009: any whole number, a negative one puts a queue below those that set none.
    private static int? ReadPriority(IConfigurationSection queue) {
        var value = queue[nameof(JobQueueOptions.Priority)];
        if (string.IsNullOrWhiteSpace(value)) return null;

        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new InvalidOperationException(
                $"The configuration value '{SectionName}:{nameof(Queues)}:{queue.Key}:{nameof(JobQueueOptions.Priority)}' "
                + "must be a whole number.");
    }

    // Spec 0093, FR-003: the refusal names what someone who writes a 0 is likely to want.
    private static int? ReadWeight(IConfigurationSection queue) {
        var value = queue[nameof(JobQueueOptions.Weight)];
        if (string.IsNullOrWhiteSpace(value)) return null;

        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
               && JobQueueOptions.IsWeight(parsed)
            ? parsed
            : throw new InvalidOperationException(
                $"The configuration value '{queue.Path}:{nameof(JobQueueOptions.Weight)}' {JobQueueOptions.WeightRule}");
    }

    private static TimeSpan ReadSpan(IConfiguration section, string key, TimeSpan fallback) {
        var value = section[key];
        if (string.IsNullOrWhiteSpace(value)) return fallback;

        return TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var parsed) && parsed > TimeSpan.Zero
            ? parsed
            : throw new InvalidOperationException(
                $"The configuration value '{SectionName}:{key}' must be a positive time span (\"00:00:05\").");
    }
}

/// <summary>The limits, the priority and the weight of one queue.</summary>
/// <example>
/// <code>
/// "Queues": {
///   "ocr-premium": { "Priority": 10, "PerNode": 3 },
///   "ocr": {}
/// }
/// </code>
/// </example>
public sealed class JobQueueOptions {
    /// <summary>
    /// How many of the queue's jobs one node runs at once; <see langword="null"/> for no limit of its own, <c>0</c> to keep
    /// the node out of the queue. The queue <c>events</c> has 10 places unless set.
    /// </summary>
    public int? PerNode { get; set; }

    /// <summary>How many of the queue's jobs run at once across all nodes; <see langword="null"/> for no limit.</summary>
    public int? AcrossNodes { get; set; }

    /// <summary>
    /// The queue's priority among the queues of the node (spec 0084): a whole number, 0 unless set; a higher one is served
    /// first. The worker reads it at every claim, as it reads the limits, so a change applies without a restart.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A node offers its free places to its queues in the order of their priorities, highest first, and a queue gets a
    /// place only when every queue above it has no due job the node may start: none waits, they are paused, or their
    /// limits stop them. Queues of one priority share the starts by their <see cref="Weight"/>. A running job is
    /// never stopped or delayed for a job of a higher queue, and inside a queue the jobs start in the order of their due
    /// times.
    /// </para>
    /// <para>
    /// The queue <c>events</c> has places of its own, so its priority and its weight have no effect. The order is strict: under a steady load in a higher queue a lower one waits for as long as that load lasts, and
    /// <c>jobs.queues.list</c> shows how long by its oldest overdue job. To keep a share for the lower queue, give the
    /// higher one a <see cref="PerNode"/> limit below the node's places (<see cref="JobsOptions.MaxConcurrentJobs"/>): the
    /// places it may not take go to the queues below. A priority holds per node and, under a store per tenant, inside each
    /// store; the order in which a node visits the stores is not changed by it.
    /// </para>
    /// </remarks>
    public int Priority { get; set; }

    /// <summary>
    /// The queue's weight among the queues of its priority (spec 0093): a whole number from 1 to 1000, 1 unless set. While
    /// several of them have due work, the node starts their jobs in proportion to their weights. The worker reads it at
    /// every claim, as it reads the limits, so a change applies without a restart.
    /// </summary>
    /// <remarks>
    /// <para>
    /// With the weights 1, 3 and 8, of every 12 jobs the node starts, 1, 3 and 8 come from the three queues. A queue that is
    /// alone with due work takes every place its limits allow, and none starves beside a heavier one. A queue without
    /// work, a paused one and one at a limit leave their share to the others and save nothing up for later. Queues without
    /// a weight get one start each in turn.
    /// </para>
    /// <para>
    /// A weight shares the starts, not the running time: a queue whose jobs take longer than the others' holds more places
    /// than its weight says. Divide the weights by how long the jobs take and scale them to whole numbers (1, 3 and 8, with
    /// jobs of the last ten times as long, are 5, 15 and 4), or give the queue a <see cref="PerNode"/> limit. A weight is no
    /// precedence either: a job that must start at the next free place needs a higher
    /// <see cref="Priority"/>. A node shares its own places only, and under a store per tenant the shares hold inside each
    /// store.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// "Queues": {
    ///   "ocr-premium": { "Weight": 8 },
    ///   "ocr-normal": { "Weight": 3 },
    ///   "ocr": {}
    /// }
    /// </code>
    /// </example>
    /// <exception cref="ArgumentOutOfRangeException">The value is below 1 or above 1000.</exception>
    public int Weight {
        get;
        set => field = IsWeight(value)
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, $"The {nameof(Weight)} of a queue {WeightRule}");
    } = DefaultWeight;

    internal const int DefaultWeight = 1;
    private const int LargestWeight = 1000;

    internal static readonly string WeightRule =
        $"must be a whole number from 1 to {LargestWeight}. To serve the queue only when the others have no work, give it a lower "
        + "Priority; to run none of its jobs on a node, set PerNode to 0 there, and to run none at all, pause the queue.";

    internal static bool IsWeight(int value) {
        return value is >= 1 and <= LargestWeight;
    }
}

/// <summary>The reload token of the configuration section, so the options monitor reads a changed limit.</summary>
internal sealed class JobsOptionsChangeTokenSource(IConfiguration section) : IOptionsChangeTokenSource<JobsOptions> {
    public string Name => Options.DefaultName;

    public IChangeToken GetChangeToken() {
        return section.GetReloadToken();
    }
}

/// <summary>
/// The worker's timings (ADR-0221): fixed for applications, replaced by tests so a lease expires in a second instead of
/// thirty. Not an option: the two-step takeover is safe only with a renewal well inside the lease and a mark that waits
/// longer than a renewal takes.
/// </summary>
internal sealed record JobTimings {
    /// <summary>How often a worker renews its lease, and brings back the cancel requests of its jobs.</summary>
    public TimeSpan RenewInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a renewal holds the lease, and how long a worker that cannot renew keeps its jobs running.</summary>
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a mark on an expired worker stands before a sweep takes its jobs.</summary>
    public TimeSpan SuspectWait { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a job may hold the command transaction before the worker warns (FR-027).</summary>
    public TimeSpan LongTransaction { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How often the worker looks for overdue jobs of names it does not know (FR-020).</summary>
    public TimeSpan UnknownCheckInterval { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How long past its due time a job of an unknown name is before the worker warns about it.</summary>
    public TimeSpan Overdue { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>How often the worker purges ended jobs past their retention.</summary>
    public TimeSpan PurgeInterval { get; init; } = TimeSpan.FromHours(1);

    /// <summary>How long the worker waits before it writes a job's end again after the database refused it.</summary>
    public TimeSpan EndRetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How often the worker counts the waiting jobs for <see cref="JobTelemetry.Waiting"/>, while a listener records it
    /// (FR-048). Every node counts, so the interval bounds what all of them add to the database.
    /// </summary>
    public TimeSpan WaitingRefresh { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How often a worker whose application declares an ordered key looks for a first job of a key that is still blocked
    /// (<see cref="JobOrder.FreeBlockedAsync"/>): what a transaction above read committed on another node can leave.
    /// </summary>
    public TimeSpan OrderCheckInterval { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>The defaults.</summary>
    public static readonly JobTimings Default = new();
}
