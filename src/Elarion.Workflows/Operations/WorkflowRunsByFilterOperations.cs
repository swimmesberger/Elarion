using System.ComponentModel;
using System.Globalization;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Workflows;
using Elarion.Sql;

namespace Elarion.Workflows.Operations;

/// <summary>Lets every failed or cancelled run of a filter, and every one in trouble, go on from its record.</summary>
public sealed record RetryRuns : ICommand {
    /// <summary>Which runs, as <c>workflows.runs.list</c> takes it; at least one part set.</summary>
    [Description("Which runs, as workflows.runs.list takes it; at least one part must be set.")]
    public required WorkflowRunFilter Filter { get; init; }

    /// <summary>The <see cref="RepairedRuns.Next"/> of the call before, to go on after the runs it looked at.</summary>
    [Description("The next of the call before, to go on after the runs it looked at.")]
    public string? After { get; init; }

    /// <summary>
    /// Counts the runs the call would look at, up to <see cref="WorkflowsModule.MaxRunsPerChange"/>, and changes none: the
    /// answer's <see cref="RepairedRuns.Matched"/> and <see cref="RepairedRuns.More"/>.
    /// </summary>
    [Description("Only count the runs the call would look at, at most 1000, and change none.")]
    public bool CountOnly { get; init; } = false;
}

/// <summary>Lets every stalled run of a filter go on with the current code.</summary>
public sealed record AcceptRunChanges : ICommand {
    /// <summary>Which runs, as <c>workflows.runs.list</c> takes it; at least one part set.</summary>
    [Description("Which runs, as workflows.runs.list takes it; at least one part must be set.")]
    public required WorkflowRunFilter Filter { get; init; }

    /// <summary>The <see cref="RepairedRuns.Next"/> of the call before, to go on after the runs it looked at.</summary>
    [Description("The next of the call before, to go on after the runs it looked at.")]
    public string? After { get; init; }

    /// <summary>
    /// Counts the runs the call would look at, up to <see cref="WorkflowsModule.MaxRunsPerChange"/>, and changes none: the
    /// answer's <see cref="RepairedRuns.Matched"/> and <see cref="RepairedRuns.More"/>.
    /// </summary>
    [Description("Only count the runs the call would look at, at most 1000, and change none.")]
    public bool CountOnly { get; init; } = false;
}

/// <summary>What a repair of many runs did: how many go on, and how many stay as they are, by reason.</summary>
public sealed record RepairedRuns {
    /// <summary>The runs that go on.</summary>
    public required int Repaired { get; init; }

    /// <summary>
    /// The runs that stay as they are, by the code the repair of one answers (<see cref="WorkflowOperationErrors"/>), the most
    /// frequent first. Empty with <c>CountOnly</c>.
    /// </summary>
    public required IReadOnlyList<RunsNotRepaired> NotRepaired { get; init; }

    /// <summary>
    /// The runs the call looked at, at most <see cref="WorkflowsModule.MaxRunsPerChange"/>, or with <c>CountOnly</c> the runs it
    /// would look at.
    /// </summary>
    public required int Matched { get; init; }

    /// <summary>Whether more runs match than the call looked at.</summary>
    public required bool More { get; init; }

    /// <summary>When <see cref="More"/>: the cursor to send as <c>After</c> to go on after the runs this call looked at.</summary>
    public string? Next { get; init; }
}

/// <summary>How many runs a repair left as they are for one reason.</summary>
public sealed record RunsNotRepaired {
    /// <summary>The code of the refusal, such as <see cref="WorkflowOperationErrors.StepUndone"/>.</summary>
    public required string Code { get; init; }

    /// <summary>How many runs it left.</summary>
    public required int Count { get; init; }
}

/// <summary>Cancels every open run of a filter.</summary>
public sealed record CancelRuns : ICommand {
    /// <summary>Which runs, as <c>workflows.runs.list</c> takes it; at least one part set.</summary>
    [Description("Which runs, as workflows.runs.list takes it; at least one part must be set.")]
    public required WorkflowRunFilter Filter { get; init; }

    /// <summary>Whether the recorded steps of each run are taken back first, as <see cref="CancelRun.Undo"/> says it for one.</summary>
    [Description("Whether the undos of each run's recorded steps run first, newest first.")]
    public required bool Undo { get; init; }

    /// <summary>The <see cref="CancelledRuns.Next"/> of the call before, to go on after the runs it looked at.</summary>
    [Description("The next of the call before, to go on after the runs it looked at.")]
    public string? After { get; init; }

    /// <summary>
    /// Counts the runs the call would look at, up to <see cref="WorkflowsModule.MaxRunsPerChange"/>, and changes none: the
    /// answer's <see cref="CancelledRuns.Matched"/> and <see cref="CancelledRuns.More"/>.
    /// </summary>
    [Description("Only count the runs the call would look at, at most 1000, and change none.")]
    public bool CountOnly { get; init; } = false;
}

/// <summary>What <c>workflows.runs.cancelMany</c> did: how many runs, by outcome.</summary>
public sealed record CancelledRuns {
    /// <summary>The runs that waited and have ended (<see cref="WorkflowCancelOutcome.Cancelled"/>).</summary>
    public required int Cancelled { get; init; }

    /// <summary>The runs that take their steps back and then end (<see cref="WorkflowCancelOutcome.Undoing"/>).</summary>
    public required int Undoing { get; init; }

    /// <summary>The runs whose advance was asked to stop (<see cref="WorkflowCancelOutcome.StopRequested"/>).</summary>
    public required int StopRequested { get; init; }

    /// <summary>The runs that ended meanwhile.</summary>
    public required int AlreadyEnded { get; init; }

    /// <summary>The runs that were deleted meanwhile.</summary>
    public required int NotFound { get; init; }

    /// <summary>
    /// The runs the call looked at, at most <see cref="WorkflowsModule.MaxRunsPerChange"/>: the sum of the outcomes, or with
    /// <c>CountOnly</c> the runs it would look at.
    /// </summary>
    public required int Matched { get; init; }

    /// <summary>Whether more runs match than the call looked at.</summary>
    public required bool More { get; init; }

    /// <summary>When <see cref="More"/>: the cursor to send as <see cref="CancelRuns.After"/> to go on after the runs this call looked at.</summary>
    public string? Next { get; init; }
}

/// <summary>
/// Lets every failed or cancelled run of a filter, and every open one in trouble, go on from its record, newest first and at
/// most <see cref="WorkflowsModule.MaxRunsPerChange"/> in one call: what <c>workflows.runs.retry</c> does to one. A run it
/// refuses stays as it is, is counted under the code of the refusal, and does not stop the others.
/// </summary>
/// <remarks>
/// It runs without a transaction of its own: each run is repaired in one of its own and goes on once that has committed,
/// whatever happens to the runs after it.
/// </remarks>
[Operation(WorkflowsModule.RetryRuns, Transports = WorkflowsModule.Transports)]
[NoTransaction]
[Auditable(RequiresTrail = false)]
[Description("Lets every failed or cancelled workflow run that matches a filter, and every open one whose last advance failed, go on now from its record, at most 1000 in one call, and counts how many did and why others did not.")]
[ProducesError(WorkflowOperationErrors.EmptyFilter, ErrorKind.Validation)]
[ProducesError(WorkflowOperationErrors.InvalidRequest, ErrorKind.Validation)]
[ProducesError(WorkflowOperationErrors.MalformedCursor, ErrorKind.Validation)]
[ProducesError(WorkflowOperationErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class RetryRunsHandler(WorkflowRunBrowser runs, WorkflowRunRepairs repairs, IAuditScope audit, IServiceProvider services)
    : IHandler<RetryRuns, Result<RepairedRuns>> {
    /// <inheritdoc />
    public ValueTask<Result<RepairedRuns>> HandleAsync(RetryRuns command, CancellationToken ct) {
        return RunsByFilter.RepairAsync(runs, command.Filter, WorkflowRunBrowser.Retryable, command.After, command.CountOnly,
            repairs.RetryAsync, audit, services, ct);
    }
}

/// <summary>
/// Lets every stalled run of a filter go on with the current code, newest first and at most
/// <see cref="WorkflowsModule.MaxRunsPerChange"/> in one call: what <c>workflows.runs.acceptChange</c> does to one. A run it
/// refuses stays as it is, is counted under the code of the refusal, and does not stop the others.
/// </summary>
/// <remarks>
/// It runs without a transaction of its own: each run is repaired in one of its own and goes on once that has committed,
/// whatever happens to the runs after it.
/// </remarks>
[Operation(WorkflowsModule.AcceptRunChanges, Transports = WorkflowsModule.Transports)]
[NoTransaction]
[Auditable(RequiresTrail = false)]
[Description("Lets every stalled workflow run that matches a filter go on with the current code from its first step that no longer fits, at most 1000 in one call, and counts how many did and why others did not.")]
[ProducesError(WorkflowOperationErrors.EmptyFilter, ErrorKind.Validation)]
[ProducesError(WorkflowOperationErrors.InvalidRequest, ErrorKind.Validation)]
[ProducesError(WorkflowOperationErrors.MalformedCursor, ErrorKind.Validation)]
[ProducesError(WorkflowOperationErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class AcceptRunChangesHandler(
    WorkflowRunBrowser runs,
    WorkflowRunRepairs repairs,
    IAuditScope audit,
    IServiceProvider services) : IHandler<AcceptRunChanges, Result<RepairedRuns>> {
    /// <inheritdoc />
    public ValueTask<Result<RepairedRuns>> HandleAsync(AcceptRunChanges command, CancellationToken ct) {
        return RunsByFilter.RepairAsync(runs, command.Filter, WorkflowRunBrowser.Stalled, command.After, command.CountOnly,
            repairs.AcceptChangeAsync, audit, services, ct);
    }
}

/// <summary>
/// Cancels every open run of a filter, newest first and at most <see cref="WorkflowsModule.MaxRunsPerChange"/> in one call:
/// what <c>workflows.runs.cancel</c> does to one.
/// </summary>
/// <remarks>It runs without a transaction of its own: each run is cancelled as <see cref="IWorkflows"/> cancels it alone.</remarks>
[Operation(WorkflowsModule.CancelRuns, Transports = WorkflowsModule.Transports)]
[NoTransaction]
[Auditable(RequiresTrail = false)]
[Description("Cancels every open workflow run that matches a filter, with or without the undos of its recorded steps, at most 1000 in one call, and counts the outcomes.")]
[ProducesError(WorkflowOperationErrors.EmptyFilter, ErrorKind.Validation)]
[ProducesError(WorkflowOperationErrors.InvalidRequest, ErrorKind.Validation)]
[ProducesError(WorkflowOperationErrors.MalformedCursor, ErrorKind.Validation)]
[ProducesError(WorkflowOperationErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class CancelRunsHandler(WorkflowRunBrowser runs, IWorkflows workflows, IAuditScope audit, IServiceProvider services)
    : IHandler<CancelRuns, Result<CancelledRuns>> {
    /// <inheritdoc />
    public async ValueTask<Result<CancelledRuns>> HandleAsync(CancelRuns command, CancellationToken ct) {
        audit.AddDetail("undo", command.Undo ? "true" : "false");
        if (RunsByFilter.Refuse(command.Filter, command.After, services, out var after) is { } refused) return refused;

        command.Filter.AddTo(audit);
        var (ids, more) = await runs.MatchingAsync(command.Filter, WorkflowRunBrowser.Open, after, WorkflowsModule.MaxRunsPerChange, ct)
            .ConfigureAwait(false);
        int cancelled = 0, undoing = 0, stopRequested = 0, alreadyEnded = 0, notFound = 0;
        if (!command.CountOnly)
            foreach (var id in ids)
                switch (await workflows.CancelAsync(id, command.Undo, ct).ConfigureAwait(false)) {
                    case WorkflowCancelOutcome.Cancelled: cancelled++; break;
                    case WorkflowCancelOutcome.Undoing: undoing++; break;
                    case WorkflowCancelOutcome.StopRequested: stopRequested++; break;
                    case WorkflowCancelOutcome.AlreadyEnded: alreadyEnded++; break;
                    default: notFound++; break;
                }

        RunsByFilter.Record(audit, command.CountOnly, ids.Count, more, ("cancelled", cancelled), ("undoing", undoing),
            ("stopRequested", stopRequested), ("alreadyEnded", alreadyEnded), ("notFound", notFound));
        return new CancelledRuns {
            Cancelled = cancelled, Undoing = undoing, StopRequested = stopRequested, AlreadyEnded = alreadyEnded, NotFound = notFound,
            Matched = ids.Count, More = more, Next = RunsByFilter.Next(ids, more)
        };
    }
}

// What the changes by a filter share.
internal static class RunsByFilter {
    public static async ValueTask<Result<RepairedRuns>> RepairAsync(WorkflowRunBrowser runs, WorkflowRunFilter filter, SqlStatement only,
        string? cursor, bool countOnly, Func<Guid, CancellationToken, Task<Result<WorkflowRunRepair>>> repair, IAuditScope audit,
        IServiceProvider services, CancellationToken ct) {
        if (Refuse(filter, cursor, services, out var after) is { } refused) return refused;

        filter.AddTo(audit);
        var (ids, more) = await runs.MatchingAsync(filter, only, after, WorkflowsModule.MaxRunsPerChange, ct).ConfigureAwait(false);
        var repaired = 0;
        var reasons = new Dictionary<string, int>(StringComparer.Ordinal);
        if (!countOnly)
            foreach (var id in ids) {
                var answer = await repair(id, ct).ConfigureAwait(false);
                if (answer.IsSuccess) repaired++;
                else reasons[answer.Error.Code] = reasons.GetValueOrDefault(answer.Error.Code) + 1;
            }

        RunsNotRepaired[] notRepaired = [
            .. reasons.OrderByDescending(static reason => reason.Value).ThenBy(static reason => reason.Key, StringComparer.Ordinal)
                .Select(static reason => new RunsNotRepaired { Code = reason.Key, Count = reason.Value })
        ];
        Record(audit, countOnly, ids.Count, more, [("repaired", repaired), .. notRepaired.Select(static reason => (reason.Code, reason.Count))]);
        return new RepairedRuns {
            Repaired = repaired, NotRepaired = notRepaired, Matched = ids.Count, More = more, Next = Next(ids, more)
        };
    }

    public static AppError? Refuse(WorkflowRunFilter filter, string? cursor, IServiceProvider services, out Guid? after) {
        after = Guid.TryParseExact(cursor, "N", out var last) ? last : null;
        if (WorkflowOperationErrors.OutsideTenant(services) is { } outside) return outside;
        if (filter.IsEmpty)
            return AppError.Validation(
                "The filter names no part: name a workflow, a state, a key, the runs in trouble or a time range, so the call does "
                + "not change every run of the store.", WorkflowOperationErrors.EmptyFilter);
        if (filter.Refusal() is { } refused) return refused;

        return cursor is not null && after is null
            ? AppError.Validation("The cursor is not one this change answered.", WorkflowOperationErrors.MalformedCursor)
            : null;
    }

    // The id of the last run a call looked at; the next call goes on after it, in the same newest-first order.
    public static string? Next(IReadOnlyList<Guid> ids, bool more) {
        return more ? ids[^1].ToString("N", CultureInfo.InvariantCulture) : null;
    }

    // A count is a call of the changing operation too, so its record says that it only counted.
    public static void Record(IAuditScope audit, bool countOnly, int matched, bool more, params ReadOnlySpan<(string Name, int Count)> counts) {
        if (!audit.IsActive) return;

        if (countOnly) audit.AddDetail("countOnly", "true");
        audit.AddDetail("matched", matched.ToString(CultureInfo.InvariantCulture));
        audit.AddDetail("more", more ? "true" : "false");
        if (countOnly) return;

        foreach (var (name, count) in counts) audit.AddDetail(name, count.ToString(CultureInfo.InvariantCulture));
    }
}
