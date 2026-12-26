using System.Text.Json.Serialization;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Queues;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Jobs;

/// <summary>
/// What <c>jobs status</c> reads of one job store (spec 0082, FR-017, FR-018): the queues with their counts and pauses, the
/// schedules of the build with their next time and pause, and the stored job names and schedules the build does not know.
/// It reads only, in a scope of the store; it starts no worker, takes no lease and writes nothing (FR-021).
/// </summary>
/// <remarks>
/// <para>What it reads per store:</para>
/// <list type="number">
/// <item>The queues (<see cref="JobQueues.ReadAsync"/>): the waiting and running jobs, the pauses and the holds, which the
/// queue counts and keeps; and the jobs that ended without a success, counted from the records by the index on their
/// state.</item>
/// <item>The stored names the build does not know, of the waiting jobs from the queue and of the ended ones from the
/// records. No index holds a record's name, so that read scans the ended jobs once, comparing a column per row and
/// answering a row per unknown name and state; no job is read into the process.</item>
/// <item>The schedule rows (<see cref="ScheduleRows.ReadAllAsync"/>), with the state of each one's last job.</item>
/// </list>
/// <para>
/// "Known" is what the worker of the store knows (<see cref="JobStoreKind.Known"/>): the names and the former names
/// (<see cref="JobDescriptor.Aliases"/>) of the jobs the build keeps in that kind of store. Where the host keeps stores
/// apart, a job kept in the other kind of store is unknown here, as the worker's warning names it: no claim of this store
/// takes it.
/// </para>
/// </remarks>
internal static class JobStatusReader {
    /// <summary>Reads the store the scope of <paramref name="services"/> is on.</summary>
    /// <param name="services">A scope of the store: in the tenant for a tenant's store, in no tenant for the others.</param>
    /// <param name="kind">Which store it is.</param>
    /// <param name="tenantId">The tenant of a tenant's store.</param>
    /// <param name="ct">Cancels the reads.</param>
    public static async Task<JobStoreStatus> ReadAsync(IServiceProvider services, JobStatusStore kind, string? tenantId,
        CancellationToken ct) {
        var catalog = services.GetRequiredService<JobCatalog>();
        var now = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        await using var store = JobStores.OpenForCaller(services);
        // Every job of the store, whatever its label: the command speaks for the store, not for a caller.
        var queues = await JobQueues.ReadAsync(store, catalog, services, null, ct).ConfigureAwait(false);
        var ended = await store.Session.QueryAsync<JobEndCount>(
                $"""
                 SELECT queue, sum(CASE WHEN state = {JobStates.Failed} THEN 1 ELSE 0 END) AS failed,
                     sum(CASE WHEN state = {JobStates.Interrupted} THEN 1 ELSE 0 END) AS interrupted
                 FROM {store.Tables.Jobs} WHERE state IN ('failed', 'interrupted') GROUP BY queue
                 """, ct)
            .ConfigureAwait(false);
        // One that no job declares any more is told of too, as long as it holds jobs that want an operator.
        var allQueues = queues.Concat(ended.Where(count => queues.All(queue => queue.Name != count.Queue))
                .Select(static count => new QueueState(count.Queue, 0, 0, null, null)))
            .OrderBy(static queue => queue.Name, StringComparer.Ordinal);
        var apart = services.GetService<IStoreLoop>() is not null;
        var jobs = new JobStoreKind(catalog.All, apart ? JobStores.ReadsOwnStore(services) : null);
        var notKnown = jobs.Known.Length == 0
            ? SqlStatement.Empty
            : new SqlStatement($" AND name NOT IN {jobs.Known}");
        var unknown = await store.Session.QueryAsync<JobNameStateCount>(
                $"""
                 SELECT name, state, count(*) AS jobs FROM {store.Tables.Jobs}
                 WHERE state <> {JobStates.Open}{notKnown} GROUP BY name, state
                 """, ct)
            .ConfigureAwait(false);
        // What waits and what runs the queue knows.
        var known = jobs.Known.ToHashSet(StringComparer.Ordinal);
        unknown.AddRange((await store.Queue.CountAsync(new MessageFilter {
                NamePrefix = JobMessages.Prefix, States = [MessageState.Waiting, MessageState.Blocked, MessageState.Running]
            }, ct).ConfigureAwait(false))
            .Select(static count => new JobNameStateCount {
                Name = JobMessages.JobOf(count.Name), State = count.State == MessageState.Running ? RunningState : JobStates.Open,
                Jobs = count.Messages
            })
            .Where(count => !known.Contains(count.Name)));
        var rows = await ScheduleRows.ReadAllAsync(store, ct).ConfigureAwait(false);
        var schedules = services.GetRequiredService<SqlSchedules>().Describe(rows, now);

        return new JobStoreStatus {
            Kind = kind,
            TenantId = tenantId,
            Queues = [
                .. allQueues.Select(queue => new JobQueueStatus {
                    Name = queue.Name,
                    Waiting = queue.Waiting,
                    Running = queue.Running,
                    Failed = ended.Find(count => count.Queue == queue.Name)?.Failed ?? 0,
                    Interrupted = ended.Find(count => count.Queue == queue.Name)?.Interrupted ?? 0,
                    OldestOverdueAt = queue.OldestOverdue,
                    PausedAt = queue.State?.PausedAt,
                    PauseNote = queue.State?.PauseNote,
                    HeldUntil = queue.State?.HeldUntil,
                    HoldReason = queue.State?.HoldReason
                })
            ],
            Schedules = [
                .. schedules.Select(static schedule => new JobScheduleStatus {
                    Name = schedule.Name,
                    IsEnabled = schedule.IsEnabled,
                    NextAt = schedule.NextAt,
                    PausedAt = schedule.PausedAt,
                    PauseNote = schedule.PauseNote
                })
            ],
            UnknownJobs = UnknownJobs(unknown),
            UnknownSchedules = UnknownSchedules(rows, jobs)
        };
    }

    // A count of messages, not a state of the record.
    private const string RunningState = "running";

    private static List<UnknownJobName> UnknownJobs(IEnumerable<JobNameStateCount> counts) {
        var byName = new SortedDictionary<string, JobStateCounts>(StringComparer.Ordinal);
        foreach (var count in counts) {
            var jobs = byName.GetValueOrDefault(count.Name) ?? new JobStateCounts();
            byName[count.Name] = count.State switch {
                JobStates.Open => jobs with { Waiting = jobs.Waiting + count.Jobs },
                RunningState => jobs with { Running = jobs.Running + count.Jobs },
                JobStates.Succeeded => jobs with { Succeeded = jobs.Succeeded + count.Jobs },
                JobStates.Failed => jobs with { Failed = jobs.Failed + count.Jobs },
                JobStates.Interrupted => jobs with { Interrupted = jobs.Interrupted + count.Jobs },
                JobStates.Cancelled => jobs with { Cancelled = jobs.Cancelled + count.Jobs },
                _ => jobs with { Superseded = jobs.Superseded + count.Jobs }
            };
        }

        return [.. byName.Select(static pair => new UnknownJobName { Name = pair.Key, Jobs = pair.Value })];
    }

    // A row is known when it is kept under the name or a former name of a scheduled job of the store, or forwards, along a
    // chain of renames, to such a name: the schedule step works on those rows, and on no other (spec 0069, FR-037).
    private static List<UnknownSchedule> UnknownSchedules(IReadOnlyDictionary<string, ScheduleRead> rows,
        JobStoreKind jobs) {
        var known = jobs.Jobs.Where(static job => job.Schedule is not null)
            .SelectMany(static job => job.Aliases.Prepend(job.Name))
            .ToHashSet(StringComparer.Ordinal);
        return [
            .. rows.Values.Where(row => !Forwards(row, rows, known))
                .OrderBy(static row => row.Name, StringComparer.Ordinal)
                .Select(static row => new UnknownSchedule {
                    Name = row.Name, RenamedTo = row.RenamedTo, PausedAt = row.PausedOnUtc, PauseNote = row.PauseNote
                })
        ];

        static bool Forwards(ScheduleRead row, IReadOnlyDictionary<string, ScheduleRead> rows, HashSet<string> known) {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var current = row; seen.Add(current.Name);) {
                if (known.Contains(current.Name)) return true;
                if (current.RenamedTo is not { } next) return false;
                if (known.Contains(next)) return true;
                if (!rows.TryGetValue(next, out var target)) return false;
                current = target;
            }

            return false;
        }
    }
}

/// <summary>The jobs of a queue that ended and want an operator.</summary>
[SqlRecord("elarion_jobs")]
internal sealed partial record JobEndCount {
    public required string Queue { get; init; }

    public required long Failed { get; init; }

    public required long Interrupted { get; init; }
}

/// <summary>How many jobs of a stored name are in a state.</summary>
[SqlRecord("elarion_jobs")]
internal sealed partial record JobNameStateCount {
    public required string Name { get; init; }

    public required string State { get; init; }

    public required long Jobs { get; init; }
}

/// <summary>Which store a section of <c>jobs status</c> covers.</summary>
internal enum JobStatusStore {
    /// <summary>The one database of a host without a store per tenant.</summary>
    Database,

    /// <summary>The tenant catalog of a host with a store per tenant: the jobs of the whole application (spec 0070).</summary>
    Catalog,

    /// <summary>A tenant's store.</summary>
    Tenant
}

/// <summary>What <c>jobs status</c> reports (spec 0082, FR-017 to FR-020): one section per store.</summary>
internal sealed record JobStatusDocument {
    /// <summary>Whether a job of a name some store's build does not know waits or runs: the command's exit code 1.</summary>
    public required bool UnknownJobsWaitOrRun { get; init; }

    /// <summary>Whether a store could not be read, its tables missing or behind the build: exit code 1 too.</summary>
    public required bool StoresWithProblems { get; init; }

    /// <summary>The stores: the one database, or the tenant catalog and the tenants' stores.</summary>
    public required IReadOnlyList<JobStoreStatus> Stores { get; init; }
}

/// <summary>One store as <c>jobs status</c> reports it.</summary>
internal sealed record JobStoreStatus {
    public required JobStatusStore Kind { get; init; }

    /// <summary>The tenant of a tenant's store; <see langword="null"/> for the catalog and the one database.</summary>
    public string? TenantId { get; init; }

    /// <summary>Why the store could not be read, in a sentence; <see langword="null"/> when it was.</summary>
    public string? Problem { get; init; }

    public IReadOnlyList<JobQueueStatus> Queues { get; init; } = [];

    public IReadOnlyList<JobScheduleStatus> Schedules { get; init; } = [];

    public IReadOnlyList<UnknownJobName> UnknownJobs { get; init; } = [];

    public IReadOnlyList<UnknownSchedule> UnknownSchedules { get; init; } = [];

    /// <summary>Whether a job of a name the build does not know waits or runs here.</summary>
    [JsonIgnore]
    public bool UnknownWaitOrRun => UnknownJobs.Any(static name => name.Jobs.Waiting + name.Jobs.Running > 0);
}

/// <summary>A queue: its waiting, running, failed and interrupted jobs, its oldest overdue job, its pause and its hold.</summary>
internal sealed record JobQueueStatus {
    public required string Name { get; init; }

    public required long Waiting { get; init; }

    public required long Running { get; init; }

    public required long Failed { get; init; }

    public required long Interrupted { get; init; }

    /// <summary>The due time of the queue's oldest overdue job: a waiting job whose due time has passed.</summary>
    public DateTimeOffset? OldestOverdueAt { get; init; }

    public DateTimeOffset? PausedAt { get; init; }

    public string? PauseNote { get; init; }

    /// <summary>Until when a job holds the queue because its service is busy (spec 0092).</summary>
    public DateTimeOffset? HeldUntil { get; init; }

    public string? HoldReason { get; init; }
}

/// <summary>A schedule of the build: its next time and its pause.</summary>
internal sealed record JobScheduleStatus {
    public required string Name { get; init; }

    /// <summary>Whether the schedule is switched on; a switched-off schedule has no next time.</summary>
    public required bool IsEnabled { get; init; }

    /// <summary>When it next enqueues its job; <see langword="null"/> while it is paused or switched off.</summary>
    public DateTimeOffset? NextAt { get; init; }

    public DateTimeOffset? PausedAt { get; init; }

    public string? PauseNote { get; init; }
}

/// <summary>A stored job name the build does not know, with its jobs by state.</summary>
internal sealed record UnknownJobName {
    public required string Name { get; init; }

    public required JobStateCounts Jobs { get; init; }
}

/// <summary>The jobs of one name, by state.</summary>
internal sealed record JobStateCounts {
    public long Waiting { get; init; }

    public long Running { get; init; }

    public long Succeeded { get; init; }

    public long Failed { get; init; }

    public long Interrupted { get; init; }

    public long Cancelled { get; init; }

    public long Superseded { get; init; }
}

/// <summary>
/// A stored schedule the build does not know: a row of no scheduled job of the build, nor of one of their former names.
/// The schedule step leaves it alone, so it enqueues nothing.
/// </summary>
internal sealed record UnknownSchedule {
    public required string Name { get; init; }

    /// <summary>The name the row forwards to, when it is the former name of a renamed job.</summary>
    public string? RenamedTo { get; init; }

    public DateTimeOffset? PausedAt { get; init; }

    public string? PauseNote { get; init; }
}

/// <summary>
/// The JSON of <c>jobs status --json</c> (FR-019): generated, so the command needs no reflection; camel-case names, enums
/// by name.
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true,
    WriteIndented = true)]
[JsonSerializable(typeof(JobStatusDocument))]
internal sealed partial class JobStatusJsonContext : JsonSerializerContext;
