using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Workflows;
using Elarion.Queues;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elarion.Workflows;

/// <summary>
/// What <c>contracts check</c> reads of the workflows of one store (spec 0083, FR-033, FR-034; spec 0161, FR-027): every open run
/// of a workflow the build knows, replayed against the build up to its last record, the signals the runs keep, and the stored
/// workflow names with their runs.
/// </summary>
/// <remarks>
/// <para>
/// A run is replayed as its next advance would replay it (<see cref="WorkflowRun"/> with <c>dry</c>): a step, a wait or a
/// delay is found by its name and answered from the record, read from its JSON alone, so no handler runs; the call stops
/// where an advance would send a step, write a record, take a signal or wait. A method that asks for something new while
/// a record was not asked for, or meets a recorded answer it cannot read, is a run that would stall. A run
/// cancelled with undo is replayed as its cancel's advance would replay it, its undos included; one cancelled without undo
/// ends without its method and is not replayed.
/// </para>
/// <para>
/// It only reads. Per store: one statement for the names (<c>GROUP BY workflow, state</c> over the runs), then the open runs of
/// known workflows in pages of <see cref="PageSize"/> by id, and one statement per run for its record. One page and one run's
/// record are in memory at a time, so ten thousand open runs cost about ten thousand small reads and no more memory than one run.
/// </para>
/// </remarks>
internal static class WorkflowReplayCheck {
    /// <summary>The open runs read per statement.</summary>
    public const int PageSize = 100;

    /// <summary>Reads the store the scope of <paramref name="services"/> is on.</summary>
    public static async IAsyncEnumerable<StoredContractRows> ReadAsync(IServiceProvider services, [EnumeratorCancellation] CancellationToken ct) {
        var catalog = services.GetRequiredService<WorkflowCatalog>();
        var json = services.GetRequiredService<IElarionJsonSerialization>();
        var session = services.GetRequiredService<ISqlSession>();
        var names = await session.QueryAsync<WorkflowNameStateCount>(
                $"SELECT workflow, state, count(*) AS runs FROM elarion_workflow_runs GROUP BY workflow, state ORDER BY workflow, state", ct)
            .ConfigureAwait(false);
        foreach (var name in names) {
            var open = WorkflowRunStates.IsOpen(name.State);
            yield return new StoredContractRows {
                Kind = StoredContractKinds.Workflows, Name = name.Workflow, Open = open ? name.Runs : 0, Ended = open ? 0 : name.Runs
            };
        }

        var known = catalog.KnownNames;
        Guid? after = null;
        while (known.Length > 0) {
            var from = after is { } last ? new SqlStatement($" AND id > {last}") : SqlStatement.Empty;
            var page = await session.QueryAsync<WorkflowRunRow>(
                    $"""
                     SELECT {WorkflowRunRow.Columns} FROM elarion_workflow_runs
                     WHERE state = {WorkflowRunStates.Running} AND workflow IN {known}{from}
                     ORDER BY id
                     LIMIT {PageSize}
                     """,
                    ct)
                .ConfigureAwait(false);
            foreach (var run in page)
                if (await CheckAsync(services, session, catalog, json, run, ct).ConfigureAwait(false) is { } failure)
                    yield return failure;

            if (page.Count < PageSize) break;

            after = page[^1].Id;
        }

        await foreach (var signal in SignalsAsync(session, catalog, json, ct).ConfigureAwait(false)) yield return signal;
    }

    // One run against the build: a failure when its next advance would stall it, or fail it before it sends anything.
    private static async Task<StoredContractRows?> CheckAsync(IServiceProvider services, ISqlSession session,
        WorkflowCatalog catalog, IElarionJsonSerialization json, WorkflowRunRow open, CancellationToken ct) {
        // A run cancelled without undo ends at its next advance without its method (FR-028).
        if (open.CancelMode == WorkflowCancelModes.End || !catalog.TryGetByName(open.Workflow, out var workflow)) return null;

        var stalled = open.StalledOnUtc is { } since
            ? $", stalled since {since.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture)}"
            : "";
        var failure = new StoredContractRows {
            Kind = StoredContractKinds.Workflows, Name = open.Workflow, Row = $"{open.RunKey} ({open.Id}{stalled})"
        };
        object input;
        try {
            input = workflow.DeserializeInput(open.Input, json.Options);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException) {
            return failure with { Error = ex };
        }

        var records = await session.QueryAsync<WorkflowStepRow>(
                $"SELECT {WorkflowStepRow.Columns} FROM elarion_workflow_steps WHERE run_id = {open.Id} ORDER BY position",
                ct)
            .ConfigureAwait(false);
        // A context of no message: the replay reads nothing of it but that it is no test's drain.
        var context = new WorkflowRunContext(services, session, new MessageRun(), json, NullLogger.Instance, workflow, open,
            records, ct);
        var mode = open.CancelMode == WorkflowCancelModes.Undo ? WorkflowRunMode.Cancel : WorkflowRunMode.Live;
        var replay = new WorkflowRun(context, mode, dry: true);
        var end = await WorkflowAdvance.DriveAsync(workflow, input, replay).ConfigureAwait(false);
        if (WorkflowAdvance.Undoes(mode, end) && await replay.RunUndosAsync().ConfigureAwait(false) is { } undone)
            end = undone;

        return end.Kind switch {
            WorkflowRunEndKind.Differs when end.Mismatch is { } mismatch => failure with {
                Problem = "It would stall with this build. " + (mismatch.Cause == WorkflowMismatchCause.StepsDiffer
                    ? mismatch.Reason
                    // The reason quotes the answer.
                    : $"The recorded answer of the step '{mismatch.Recorded}', number {mismatch.Position}, cannot be read any more.")
            },
            // A broken rule of workflows fails the run; its text names steps and signals.
            WorkflowRunEndKind.Fail => failure with { Problem = $"It would fail with this build. {end.Error!.Message}" },
            // An exception of the method retries the run until it fails; its message is the application's and may quote the input.
            WorkflowRunEndKind.Thrown => failure with {
                Problem = $"It would fail with this build. The method throws {end.Exception!.SourceException.GetType().FullName} on replay."
            },
            _ => null
        };
    }

    private static async IAsyncEnumerable<StoredContractRows> SignalsAsync(ISqlSession session, WorkflowCatalog catalog,
        IElarionJsonSerialization json, [EnumeratorCancellation] CancellationToken ct) {
        long last = 0;
        while (true) {
            var page = await session.QueryAsync<StoredSignal>(
                    $"""
                     SELECT s.id, s.name, s.value, r.workflow, r.run_key, s.run_id
                     FROM elarion_workflow_signals s JOIN elarion_workflow_runs r ON r.id = s.run_id
                     WHERE r.state = {WorkflowRunStates.Running} AND s.id > {last}
                     ORDER BY s.id
                     LIMIT {PageSize}
                     """,
                    ct)
                .ConfigureAwait(false);
            foreach (var row in page) {
                var rows = new StoredContractRows { Kind = StoredContractKinds.Signals, Name = WorkflowStoredContracts.NameOf(row.Workflow, row.Name) };
                yield return rows with { Open = 1 };
                if (catalog.TryGetByName(row.Workflow, out var workflow)
                    && workflow.Signals.FirstOrDefault(signal => signal.Name == row.Name) is { } signal
                    && ErrorOf(row.Value, signal.ValueType, json.Options) is { } error)
                    yield return rows with { Error = error, Row = $"{row.RunKey} ({row.RunId})" };
            }

            if (page.Count < PageSize) yield break;

            last = page[^1].Id;
        }
    }

    private static Exception? ErrorOf(string value, Type type, JsonSerializerOptions json) {
        try {
            JsonSerializer.Deserialize(value, json.GetTypeInfo(type));
            return null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException) {
            return ex;
        }
    }
}

/// <summary>How many runs of a stored workflow name are in a state.</summary>
[SqlRecord("elarion_workflow_runs")]
internal sealed partial record WorkflowNameStateCount {
    public required string Workflow { get; init; }

    public required string State { get; init; }

    public required long Runs { get; init; }
}

/// <summary>A signal an open run has not taken yet.</summary>
[SqlRecord]
internal sealed partial record StoredSignal {
    public required long Id { get; init; }
    public required string Name { get; init; }
    public required string Value { get; init; }
    public required string Workflow { get; init; }
    public required string RunKey { get; init; }
    public required Guid RunId { get; init; }
}
