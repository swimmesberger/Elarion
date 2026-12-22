// ELMOD035: the statements join the Jobs module's own jobs table, which JobTables picks at run time from its two sets.
#pragma warning disable ELMOD035

using System.Text.Json;
using System.Text.Json.Serialization;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Workflows;
using Elarion.Jobs;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elarion.Workflows;

/// <summary>
/// What <c>workflows check</c> reads of one store (spec 0083, FR-033, FR-034): every open run of a workflow the build
/// knows, replayed against the build up to its last record, and the stored workflow names the build does not know.
/// </summary>
/// <remarks>
/// <para>
/// A run is replayed as its next advance would replay it (<see cref="WorkflowRun"/> with <c>dry</c>): a step, a wait or a
/// delay is found by its name and answered from the record, read from its JSON alone, so no handler runs; the call stops
/// where an advance would send a step, write a record, take a signal or wait. A method that asks for something new while
/// a record was not asked for, or meets a recorded answer it cannot read, is listed as a run that would stall. A run
/// cancelled with undo is replayed as its cancel's advance would replay it, its undos included; one cancelled without undo
/// ends without its method and is not replayed.
/// </para>
/// <para>
/// It only reads. Per store: one statement for the names the build does not know (<c>GROUP BY workflow, state</c> over
/// the runs joined with their jobs), then the open runs of known workflows in pages of <see cref="PageSize"/> by id, and
/// one statement per run for its record. One page and one run's record are in memory at a time, so ten thousand open runs
/// cost about ten thousand small reads and no more memory than one run.
/// </para>
/// </remarks>
internal static class WorkflowCheckReader {
    /// <summary>The open runs read per statement.</summary>
    public const int PageSize = 100;

    private static readonly string[] Open = [JobStates.Waiting, JobStates.Running];

    /// <summary>Reads the store the scope of <paramref name="services"/> is on.</summary>
    /// <param name="services">A scope of the store: in the tenant for a tenant's store, in no tenant for the one database.</param>
    /// <param name="kind">Which store it is.</param>
    /// <param name="tenantId">The tenant of a tenant's store.</param>
    /// <param name="ct">Cancels the reads.</param>
    public static async Task<WorkflowCheckStore> ReadAsync(IServiceProvider services, WorkflowCheckStoreKind kind,
        string? tenantId, CancellationToken ct) {
        var catalog = services.GetRequiredService<WorkflowCatalog>();
        var json = services.GetRequiredService<IElarionJsonSerialization>();
        await using var store = JobStores.OpenForCaller(services, services.GetRequiredService<ISqlSession>(),
            services.GetRequiredService<ISqlDatabase>());
        var known = catalog.KnownNames;

        var notKnown = known.Length == 0 ? SqlStatement.Empty : new SqlStatement($" WHERE r.workflow NOT IN {known}");
        var unknown = await store.Session.QueryAsync<WorkflowNameStateCount>(
                $"""
                 SELECT r.workflow, j.state, count(*) AS runs
                 FROM elarion_workflow_runs r JOIN {store.Tables.Jobs} j ON j.id = r.id{notKnown}
                 GROUP BY r.workflow, j.state
                 """,
                ct)
            .ConfigureAwait(false);

        var listed = new List<WorkflowCheckRun>();
        long open = 0;
        Guid? after = null;
        while (known.Length > 0) {
            var from = after is { } last ? new SqlStatement($" AND r.id > {last}") : SqlStatement.Empty;
            var page = await store.Session.QueryAsync<WorkflowOpenRun>(
                    $"""
                     SELECT r.id, r.tenant_id, r.workflow, r.run_key, r.started_on_utc, r.cancel_mode, r.stalled_on_utc,
                         j.command
                     FROM elarion_workflow_runs r JOIN {store.Tables.Jobs} j ON j.id = r.id
                     WHERE j.state IN {Open} AND r.workflow IN {known}{from}
                     ORDER BY r.id
                     LIMIT {PageSize}
                     """,
                    ct)
                .ConfigureAwait(false);
            foreach (var run in page) {
                open++;
                if (await CheckAsync(services, store.Session, catalog, json, run, ct).ConfigureAwait(false) is { } entry)
                    listed.Add(entry);
            }

            if (page.Count < PageSize) break;

            after = page[^1].Id;
        }

        return new WorkflowCheckStore {
            Kind = kind,
            TenantId = tenantId,
            OpenRuns = open,
            Runs = listed,
            UnknownWorkflows = UnknownWorkflows(unknown)
        };
    }

    // One run against the build: listed when its next advance would stall it, or fail it before it sends anything.
    private static async Task<WorkflowCheckRun?> CheckAsync(IServiceProvider services, ISqlSession session,
        WorkflowCatalog catalog, IElarionJsonSerialization json, WorkflowOpenRun open, CancellationToken ct) {
        // A run cancelled without undo ends at its next advance without its method (FR-028).
        if (open.CancelMode == WorkflowCancelModes.End || !catalog.TryGetByName(open.Workflow, out var workflow)) return null;

        var entry = new WorkflowCheckRun {
            Workflow = open.Workflow,
            Key = open.RunKey,
            RunId = open.Id,
            TenantId = open.TenantId.Length == 0 ? null : open.TenantId,
            StalledAt = open.StalledOnUtc,
            Cause = WorkflowCheckCause.Fails,
            Reason = ""
        };
        object input;
        try {
            input = workflow.DeserializeInput(open.Command, json.Options);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException) {
            return entry with {
                Cause = WorkflowCheckCause.InputUnreadable,
                Reason = $"The stored input cannot be read as '{workflow.InputType.FullName}': {ex.Message}"
            };
        }

        var records = await session.QueryAsync<WorkflowStepRow>(
                $"SELECT {WorkflowStepRow.Columns} FROM elarion_workflow_steps WHERE run_id = {open.Id} ORDER BY position",
                ct)
            .ConfigureAwait(false);
        var row = new WorkflowRunRow {
            Id = open.Id,
            TenantId = open.TenantId,
            Workflow = open.Workflow,
            RunKey = open.RunKey,
            Latest = true,
            StartedOnUtc = open.StartedOnUtc,
            CancelMode = open.CancelMode
        };
        // A job context of no job: the replay reads nothing of it but that it is no test's drain.
        var context = new WorkflowRunContext(services, session, new JobRun(), json, NullLogger.Instance, workflow, row,
            records, ct);
        var mode = open.CancelMode == WorkflowCancelModes.Undo ? WorkflowRunMode.Cancel : WorkflowRunMode.Live;
        var replay = new WorkflowRun(context, mode, dry: true);
        var end = await WorkflowAdvance.DriveAsync(workflow, input, replay).ConfigureAwait(false);
        if (WorkflowAdvance.Undoes(mode, end) && await replay.RunUndosAsync().ConfigureAwait(false) is { } undone)
            end = undone;

        return end.Kind switch {
            WorkflowRunEndKind.Differs when end.Mismatch is { } mismatch => entry with {
                Cause = mismatch.Cause == WorkflowMismatchCause.AnswerUnreadable
                    ? WorkflowCheckCause.AnswerUnreadable
                    : WorkflowCheckCause.StepsDiffer,
                Position = mismatch.Position,
                Recorded = mismatch.Recorded,
                Asked = mismatch.Asked,
                Reason = mismatch.Reason
            },
            // A broken rule of workflows fails the run; an exception of the method retries it until it fails.
            WorkflowRunEndKind.Fail => entry with { Reason = end.Error!.Message },
            WorkflowRunEndKind.Thrown => entry with {
                Reason = $"The method throws on replay: {end.Exception!.SourceException.GetType().Name}: "
                         + end.Exception.SourceException.Message
            },
            _ => null
        };
    }

    private static List<WorkflowCheckUnknown> UnknownWorkflows(IEnumerable<WorkflowNameStateCount> counts) {
        var byName = new SortedDictionary<string, WorkflowCheckUnknown>(StringComparer.Ordinal);
        foreach (var count in counts) {
            var name = byName.GetValueOrDefault(count.Workflow) ?? new WorkflowCheckUnknown { Name = count.Workflow };
            byName[count.Workflow] = WorkflowStates.IsOpen(count.State)
                ? name with { Open = name.Open + count.Runs }
                : name with { Ended = name.Ended + count.Runs };
        }

        return [.. byName.Values];
    }
}

/// <summary>An open run as <c>workflows check</c> pages through them: the run's row and its job's stored input.</summary>
[SqlRecord("elarion_workflow_runs")]
internal sealed partial record WorkflowOpenRun {
    [SqlKey]
    public required Guid Id { get; init; }

    public required string TenantId { get; init; }

    public required string Workflow { get; init; }

    public required string RunKey { get; init; }

    public required DateTimeOffset StartedOnUtc { get; init; }

    public string? CancelMode { get; init; }

    public DateTimeOffset? StalledOnUtc { get; init; }

    /// <summary>The job's command: the run's input as JSON.</summary>
    public required string Command { get; init; }
}

/// <summary>How many runs of a stored workflow name are in a job state.</summary>
[SqlRecord("elarion_workflow_runs")]
internal sealed partial record WorkflowNameStateCount {
    public required string Workflow { get; init; }

    public required string State { get; init; }

    public required long Runs { get; init; }
}

/// <summary>Which store a section of <c>workflows check</c> covers.</summary>
internal enum WorkflowCheckStoreKind {
    /// <summary>The one database of a host without a store per tenant.</summary>
    Database,

    /// <summary>A tenant's store, where its runs live (FR-007).</summary>
    Tenant
}

/// <summary>Why a run is listed.</summary>
internal enum WorkflowCheckCause {
    /// <summary>The method asks for a step, a wait or a delay where the record has another: the run would stall (FR-030).</summary>
    StepsDiffer,

    /// <summary>A recorded answer no longer reads: the run would stall (FR-031).</summary>
    AnswerUnreadable,

    /// <summary>The run's stored input no longer reads: the job store would fail the run at its next advance.</summary>
    InputUnreadable,

    /// <summary>The method breaks a rule of workflows or throws on replay: the run would fail.</summary>
    Fails
}

/// <summary>What <c>workflows check</c> reports: one section per store.</summary>
internal sealed record WorkflowCheckDocument {
    /// <summary>How many runs the stores list: the command's exit code 1 when any.</summary>
    public required int RunsListed { get; init; }

    /// <summary>Whether a run of a workflow name the build does not know is open: exit code 1 too.</summary>
    public required bool UnknownWorkflowsOpen { get; init; }

    /// <summary>Whether a store could not be read, its tables missing or behind the build: exit code 1 too.</summary>
    public required bool StoresWithProblems { get; init; }

    /// <summary>The stores: the one database, or the tenants' stores.</summary>
    public required IReadOnlyList<WorkflowCheckStore> Stores { get; init; }
}

/// <summary>One store as <c>workflows check</c> reports it.</summary>
internal sealed record WorkflowCheckStore {
    public required WorkflowCheckStoreKind Kind { get; init; }

    /// <summary>The tenant of a tenant's store; <see langword="null"/> for the one database.</summary>
    public string? TenantId { get; init; }

    /// <summary>Why the store could not be read, in a sentence; <see langword="null"/> when it was.</summary>
    public string? Problem { get; init; }

    /// <summary>How many open runs of workflows the build knows the store has, each replayed.</summary>
    public long OpenRuns { get; init; }

    /// <summary>The runs that would stall or fail with this build.</summary>
    public IReadOnlyList<WorkflowCheckRun> Runs { get; init; } = [];

    /// <summary>The stored workflow names the build does not know, current or former, with their runs.</summary>
    public IReadOnlyList<WorkflowCheckUnknown> UnknownWorkflows { get; init; } = [];

    /// <summary>Whether a run of a name the build does not know is open here.</summary>
    [JsonIgnore]
    public bool UnknownOpen => UnknownWorkflows.Any(static name => name.Open > 0);
}

/// <summary>A run that would stall or fail with this build.</summary>
internal sealed record WorkflowCheckRun {
    /// <summary>The workflow's name the run is stored under.</summary>
    public required string Workflow { get; init; }

    public required string Key { get; init; }

    public required Guid RunId { get; init; }

    /// <summary>The tenant the run was started in, where one database holds several; <see langword="null"/> for none.</summary>
    public string? TenantId { get; init; }

    public required WorkflowCheckCause Cause { get; init; }

    /// <summary>The place of the record that does not fit, from 1; <see langword="null"/> when no record is the cause.</summary>
    public int? Position { get; init; }

    /// <summary>The record in that place: the one not asked for, or the one whose answer does not read.</summary>
    public string? Recorded { get; init; }

    /// <summary>What the method asks for in its place; <see langword="null"/> when it returns there, or for an answer.</summary>
    public string? Asked { get; init; }

    /// <summary>The sentence that says why.</summary>
    public required string Reason { get; init; }

    /// <summary>Since when the run is stalled already; <see langword="null"/> for a run that is not.</summary>
    public DateTimeOffset? StalledAt { get; init; }
}

/// <summary>A stored workflow name the build does not know, with its open and ended runs.</summary>
internal sealed record WorkflowCheckUnknown {
    public required string Name { get; init; }

    /// <summary>Its runs that wait or run: no worker of this build advances them.</summary>
    public long Open { get; init; }

    /// <summary>Its runs that ended: their history.</summary>
    public long Ended { get; init; }
}

/// <summary>The JSON of <c>workflows check --json</c>: generated, camel-case names, enums by name.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true,
    WriteIndented = true)]
[JsonSerializable(typeof(WorkflowCheckDocument))]
internal sealed partial class WorkflowCheckJsonContext : JsonSerializerContext;
