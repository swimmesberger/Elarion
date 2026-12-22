using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Workflows;

namespace Elarion.Workflows.Operations;

/// <summary>
/// The client event <c>workflows.changed</c> (spec 0083, FR-046): a step of a workflow run started or ended. A page that
/// follows the run reads it again with <c>workflows.runs.get</c>, or takes what the event carries; a page that lists runs
/// reads its list again.
/// </summary>
/// <remarks>
/// <para>
/// <b>Who receives it.</b> The topic is per tenant and requires the permission of <c>workflows.runs.get</c>: a subscriber in
/// a tenant receives the changes of that tenant's runs, a subscriber in no tenant those of every run of a store that
/// several tenants share, and of the runs without a tenant. Under a store per tenant, a run lives in its tenant's store,
/// and only that tenant's subscribers are told. It belongs to the operations on runs, which <c>Elarion.Workflows</c>
/// carries as a part of the Jobs module: it is sent while that module is composed and switched on.
/// </para>
/// <para>
/// <b>When.</b> A step whose handler runs in the advance starts (<see cref="State"/> is <see langword="null"/>) and ends
/// (<see cref="WorkflowStepState.Succeeded"/> or <see cref="WorkflowStepState.Failed"/>). A step that runs as a job, a wait
/// for a signal and a delay start waiting (<see cref="WorkflowStepState.Waiting"/>) and end when their answer is recorded.
/// An undo is a step of its own (<c>@undo:deploy</c>). Each event is sent by the node that advanced the run, after the
/// record committed.
/// </para>
/// <para>
/// <b>What it carries.</b> The run's id and workflow, the step's name, place and state; never the run's key, its input, a
/// step's request, its answer or its error, which the application writes and which may hold personal data.
/// </para>
/// <para>
/// <b>Read again.</b> Each node keeps the last change of each step for a quarter of a second and sends one event per step:
/// a step that starts and ends in that time is told once, ended. When more than 50 steps of one tenant, or of no tenant,
/// changed in that time it sends one event with <see cref="ReadAgain"/> set instead. Like every client event it is a hint
/// that may be lost: a subscriber reads again when it reconnects.
/// </para>
/// </remarks>
[ClientEvent("workflows.changed")]
[PerTenant]
[RequirePermission("workflows.runs", "get")]
public sealed record WorkflowChanged : IClientEvent {
    /// <summary>The run's id; <see langword="null"/> on an event that tells to read again.</summary>
    public Guid? RunId { get; init; }

    /// <summary>The workflow's name the run is stored under; <see langword="null"/> on an event that tells to read again.</summary>
    public string? Workflow { get; init; }

    /// <summary>
    /// The step's name, or the record's for a wait, a delay or an undo (<c>@signal:approval#1</c>, <c>@delay#1</c>,
    /// <c>@undo:deploy</c>); <see langword="null"/> on an event that tells to read again.
    /// </summary>
    public string? Step { get; init; }

    /// <summary>The step's place in the run, from 1; <see langword="null"/> on an event that tells to read again.</summary>
    public int? Position { get; init; }

    /// <summary>
    /// Where the step stands now: <see langword="null"/> while its handler runs, otherwise its record's state.
    /// </summary>
    public WorkflowStepState? State { get; init; }

    /// <summary>
    /// Whether more steps changed than one event each would tell: the event names no run, and a subscriber reads again what
    /// it shows.
    /// </summary>
    public bool ReadAgain { get; init; }
}
