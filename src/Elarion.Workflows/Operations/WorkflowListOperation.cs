using System.ComponentModel;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Workflows;
using Elarion.Fields;
using Microsoft.Extensions.Options;

namespace Elarion.Workflows.Operations;

/// <summary>Lists the application's workflows, with their signals, their schedule and how their runs stand.</summary>
public sealed record ListWorkflows : IQuery;

/// <summary>The workflows, those of the build first, by name.</summary>
public sealed record WorkflowList {
    /// <summary>The workflows of the build by name, then the other names that stored runs have.</summary>
    public required IReadOnlyList<WorkflowSummary> Workflows { get; init; }

    /// <summary>How long a run that succeeded or was cancelled is kept (<see cref="WorkflowsOptions.SucceededRetention"/>).</summary>
    public required TimeSpan SucceededRetention { get; init; }

    /// <summary>How long a run that failed is kept (<see cref="WorkflowsOptions.FailedRetention"/>).</summary>
    public required TimeSpan FailedRetention { get; init; }
}

/// <summary>One workflow: of the build, or a name that stored runs have and no workflow of the build does.</summary>
public sealed record WorkflowSummary {
    /// <summary>The workflow's name.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// Whether the build has the workflow. Without it a run of the name stays where it is: a build that has the workflow, or
    /// one that declares the name as a former one of another, takes it up again.
    /// </summary>
    public required bool IsKnown { get; init; }

    /// <summary>The names the workflow had before, whose runs are its runs.</summary>
    public required IReadOnlyList<string> FormerNames { get; init; }

    /// <summary>The module that declares the workflow; <see langword="null"/> for a name the build does not know.</summary>
    public string? Module { get; init; }

    /// <summary>The signals the workflow declares, with the form of their values.</summary>
    public required IReadOnlyList<WorkflowSignalForm> Signals { get; init; }

    /// <summary>The schedule that starts runs of the workflow; <see langword="null"/> without one.</summary>
    public WorkflowScheduleSummary? Schedule { get; init; }

    /// <summary>
    /// How many runs the caller sees; <see langword="null"/> in no tenant where the host keeps a store per tenant, since each
    /// tenant's runs are in its store, and for a caller in no tenant who may not see the runs of all tenants
    /// (<see cref="WorkflowsModule.AllTenants"/>).
    /// </summary>
    public WorkflowRunCounts? Runs { get; init; }
}

/// <summary>A signal a workflow declares.</summary>
public sealed record WorkflowSignalForm {
    /// <summary>The signal's name, as <c>workflows.runs.signal</c> takes it.</summary>
    public required string Name { get; init; }

    /// <summary>What a form asks for to send it; of the kind JSON for a value no form can show.</summary>
    public required ValueField Value { get; init; }
}

/// <summary>The schedule of a workflow. The job that starts the runs has its name, under which the schedule is paused.</summary>
public sealed record WorkflowScheduleSummary {
    /// <summary>The schedule's name, which is also the key of the runs it starts.</summary>
    public required string Name { get; init; }

    /// <summary>The cron expression; <see langword="null"/> for a schedule by interval.</summary>
    public string? Cron { get; init; }

    /// <summary>The time zone of <see cref="Cron"/>; <see langword="null"/> for UTC or an interval.</summary>
    public string? TimeZone { get; init; }

    /// <summary>The interval; <see langword="null"/> for a schedule by cron expression.</summary>
    public string? Every { get; init; }

    /// <summary>When it next starts a run; <see langword="null"/> while it is paused or switched off, and where <see cref="WorkflowSummary.Runs"/> is.</summary>
    public DateTimeOffset? NextAt { get; init; }

    /// <summary>When an operator paused it; <see langword="null"/> while it is not paused.</summary>
    public DateTimeOffset? PausedAt { get; init; }
}

/// <summary>How the stored runs of a workflow stand. A run counts under more than one: one in trouble is open.</summary>
public sealed record WorkflowRunCounts {
    /// <summary>The runs that have not ended, the stalled ones and those in trouble among them.</summary>
    public required long Open { get; init; }

    /// <summary>The open runs whose last advance failed and is tried again.</summary>
    public required long InTrouble { get; init; }

    /// <summary>The open runs that are stalled, since their recorded steps no longer fit the code.</summary>
    public required long Stalled { get; init; }

    /// <summary>The runs that ended as failed and are still kept.</summary>
    public required long Failed { get; init; }
}

/// <summary>
/// Lists every workflow of the build with its signals and the form of their values, its schedule and the number of its runs
/// that are open, in trouble, stalled and failed, and every other name that stored runs have (spec 0165, FR-012).
/// </summary>
/// <remarks>
/// It reads every run the caller sees once, to count them: 85 ms at a million runs. In no tenant it answers without counts
/// under a store per tenant and to a caller without <see cref="WorkflowsModule.AllTenants"/>, and is not refused (FR-024, FR-029):
/// which workflows there are is the application's, not a tenant's. A name that only stored runs have is left out there.
/// </remarks>
[Operation(WorkflowsModule.ListWorkflows, Transports = WorkflowsModule.Transports)]
[Description("Lists the application's workflows with their signals and the form of the signals' values, their schedule, and how many of their runs are open, in trouble, stalled and failed.")]
internal sealed class ListWorkflowsHandler(
    WorkflowCatalog catalog,
    WorkflowRunBrowser runs,
    ISchedules schedules,
    IElarionJsonSerialization json,
    IOptions<WorkflowsOptions> options,
    IServiceProvider services) : IHandler<ListWorkflows, Result<WorkflowList>> {
    private static readonly WorkflowRunCounts None = new() { Open = 0, InTrouble = 0, Stalled = 0, Failed = 0 };

    /// <inheritdoc />
    public async ValueTask<Result<WorkflowList>> HandleAsync(ListWorkflows query, CancellationToken ct) {
        var hasRuns = WorkflowOperationErrors.OutsideTenant(services) is null;
        var counts = hasRuns
            ? (await runs.CountAsync(ct).ConfigureAwait(false)).ToDictionary(static row => row.Workflow, StringComparer.Ordinal)
            : [];
        var planned = hasRuns && catalog.Workflows.Any(static workflow => workflow.Schedule is not null)
            ? (await schedules.ListAsync(ct).ConfigureAwait(false)).ToDictionary(static schedule => schedule.Name, StringComparer.Ordinal)
            : [];

        var known = catalog.Workflows.OrderBy(static workflow => workflow.Name, StringComparer.Ordinal).Select(workflow => new WorkflowSummary {
            Name = workflow.Name,
            IsKnown = true,
            FormerNames = workflow.Aliases,
            Module = workflow.Module,
            Signals = [
                .. workflow.Signals.Select(signal => new WorkflowSignalForm {
                    Name = signal.Name, Value = ValueFields.Describe(signal.ValueType, json, isNullable: false)
                })
            ],
            Schedule = ScheduleOf(workflow, planned),
            Runs = hasRuns ? Sum([.. workflow.Aliases.Prepend(workflow.Name).Where(counts.ContainsKey).Select(name => counts[name])]) : null
        });
        var unknown = counts.Values.Where(row => !catalog.TryGetByName(row.Workflow, out _))
            .OrderBy(static row => row.Workflow, StringComparer.Ordinal)
            .Select(static row => new WorkflowSummary {
                Name = row.Workflow, IsKnown = false, FormerNames = [], Signals = [], Runs = Sum([row])
            });
        return new WorkflowList {
            Workflows = [.. known, .. unknown],
            SucceededRetention = options.Value.SucceededRetention,
            FailedRetention = options.Value.FailedRetention
        };
    }

    // As the node resolved it, with its next time; as the workflow declares it where the call has no store.
    private static WorkflowScheduleSummary? ScheduleOf(WorkflowDescriptor workflow, Dictionary<string, ScheduleInfo> planned) {
        if (workflow.Schedule is not { } declared) return null;

        var name = WorkflowCatalog.ScheduleNameOf(workflow.Name);
        return planned.TryGetValue(name, out var schedule)
            ? new WorkflowScheduleSummary {
                Name = name, Cron = schedule.Cron, TimeZone = schedule.TimeZone, Every = schedule.Every, NextAt = schedule.NextAt,
                PausedAt = schedule.PausedAt
            }
            : new WorkflowScheduleSummary { Name = name, Cron = declared.Cron, TimeZone = declared.TimeZone, Every = declared.Every };
    }

    private static WorkflowRunCounts Sum(WorkflowCountRow[] rows) {
        return rows.Aggregate(None, static (sum, row) => new WorkflowRunCounts {
            Open = sum.Open + row.Open, InTrouble = sum.InTrouble + row.InTrouble, Stalled = sum.Stalled + row.Stalled,
            Failed = sum.Failed + row.Failed
        });
    }
}
