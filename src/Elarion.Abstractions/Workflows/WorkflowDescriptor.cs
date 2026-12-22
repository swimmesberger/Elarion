using System.Text.Json;
using Elarion.Abstractions.Jobs;

namespace Elarion.Abstractions.Workflows;

/// <summary>
/// One workflow of a composed module, as the build knows it (spec 0083): its name and former names, its class and input,
/// and the generated code that stores its input and calls its method, so no path needs reflection.
/// </summary>
/// <remarks>
/// The handler generator emits one per <see cref="WorkflowAttribute"/> class into the registration of its module, so a
/// module that is switched off registers none and its runs wait untouched. <c>Elarion.Workflows</c> reads the composed
/// descriptors to start a run by its class and to advance a stored run by its name. Application code does not build
/// descriptors; a test may, to run the workflow store against a workflow of its own.
/// </remarks>
public sealed record WorkflowDescriptor {
    /// <summary>The workflow's stable name, unique among the composed workflows and jobs.</summary>
    public required string Name { get; init; }

    /// <summary>The names the workflow had before; a run stored under one of them goes on with this class.</summary>
    public IReadOnlyList<string> Aliases { get; init; } = [];

    /// <summary>The module that declares the workflow.</summary>
    public required string Module { get; init; }

    /// <summary>The class that declares <see cref="WorkflowAttribute"/>.</summary>
    public required Type WorkflowType { get; init; }

    /// <summary>The run's input type, the type argument of its <see cref="IWorkflow{TInput}"/>.</summary>
    public required Type InputType { get; init; }

    /// <summary>Writes an input as the JSON the store keeps, with the metadata of the canonical options.</summary>
    public required Func<object, JsonSerializerOptions, string> SerializeInput { get; init; }

    /// <summary>Reads a stored input back, with the metadata of the canonical options.</summary>
    /// <exception cref="JsonException">The JSON is not an input of this workflow.</exception>
    public required Func<string, JsonSerializerOptions, object> DeserializeInput { get; init; }

    /// <summary>
    /// The signals the workflow declares, the instances of its <c>static readonly</c> <see cref="Signal{T}"/> fields
    /// (FR-017): a run waits only for these, and a signal is sent to the runs of the workflow that declares it.
    /// </summary>
    public IReadOnlyList<Signal> Signals { get; init; } = [];

    /// <summary>
    /// The schedule that starts runs of the workflow by the clock, from <see cref="ScheduleAttribute"/> on its class
    /// (FR-047): the values as declared, and the code that creates the input, created without a value, as
    /// <see cref="JobSchedule.CreateCommand"/>. <see langword="null"/> for a workflow that only a caller starts.
    /// </summary>
    /// <remarks>
    /// The schedule enqueues a job of its own, named <c>{Name}.schedule</c>, by every rule of a schedule on a job; that
    /// job starts a run with the schedule's name as the run's key. It needs <see cref="ScheduleCommandType"/>.
    /// </remarks>
    public JobSchedule? Schedule { get; init; }

    /// <summary>
    /// The type the job of <see cref="Schedule"/> is known by among the jobs, <see cref="WorkflowScheduleCommand{TWorkflow}"/>
    /// of the workflow, which the build names so no path makes a generic type at run time; <see langword="null"/> without
    /// a schedule.
    /// </summary>
    public Type? ScheduleCommandType { get; init; }

    /// <summary>Makes a new instance of the workflow and calls its method with an input this descriptor read.</summary>
    public required Func<object, IWorkflowRun, ValueTask<Result>> RunAsync { get; init; }
}
