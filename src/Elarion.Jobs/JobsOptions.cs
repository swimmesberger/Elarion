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

    /// <summary>How many jobs this node runs at once, across its queues. Defaults to 10.</summary>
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

    private static TimeSpan ReadSpan(IConfiguration section, string key, TimeSpan fallback) {
        var value = section[key];
        if (string.IsNullOrWhiteSpace(value)) return fallback;

        return TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var parsed) && parsed > TimeSpan.Zero
            ? parsed
            : throw new InvalidOperationException(
                $"The configuration value '{SectionName}:{key}' must be a positive time span (\"00:00:05\").");
    }
}

/// <summary>The limits and the priority of one queue.</summary>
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
    /// the node out of the queue.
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
    /// limits stop them. Queues of one priority take turns, as all queues do on a host that sets none. A running job is
    /// never stopped or delayed for a job of a higher queue, and inside a queue the jobs start in the order of their due
    /// times.
    /// </para>
    /// <para>
    /// The order is strict: under a steady load in a higher queue a lower one waits for as long as that load lasts, and
    /// <c>jobs.queues.list</c> shows how long by its oldest overdue job. To keep a share for the lower queue, give the
    /// higher one a <see cref="PerNode"/> limit below the node's places (<see cref="JobsOptions.MaxConcurrentJobs"/>): the
    /// places it may not take go to the queues below. A priority holds per node and, under a store per tenant, inside each
    /// store; the order in which a node visits the stores is not changed by it.
    /// </para>
    /// </remarks>
    public int Priority { get; set; }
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

    /// <summary>The defaults.</summary>
    public static readonly JobTimings Default = new();
}
