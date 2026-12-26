using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Workflows;
using Elarion.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Workflows;

/// <summary>
/// The composed workflows (spec 0083): by class, by stored name and by signal; the consumer of the messages that advance
/// the runs of each; and one job per scheduled workflow, under <c>{name}.schedule</c>, which starts its runs (FR-047).
/// </summary>
internal sealed class WorkflowCatalog : IQueueHandlerSource, IJobDescriptorSource {
    /// <summary>The queue the advances of every workflow wait in.</summary>
    public const string AdvanceQueue = "workflows.advances";

    /// <summary>How often an advance that fails is tried before the run ends as failed (FR-029).</summary>
    public const int MaxAttempts = 10;

    /// <summary>What a workflow's name is followed by in the name of its schedule's job, and in the key of its runs.</summary>
    public const string ScheduleSuffix = ".schedule";

    private readonly Dictionary<Type, WorkflowDescriptor> _byType = [];
    private readonly Dictionary<string, WorkflowDescriptor> _byName = new(StringComparer.Ordinal);
    // A signal instance and the workflow that declares it; null for one that two workflows share, which neither may send.
    private readonly Dictionary<Signal, WorkflowDescriptor?> _bySignal = new(ReferenceEqualityComparer.Instance);

    public WorkflowCatalog(IEnumerable<WorkflowDescriptor> workflows) {
        ArgumentNullException.ThrowIfNull(workflows);
        var jobs = new List<JobDescriptor>();
        foreach (var workflow in workflows.Distinct()) {
            if (!_byType.TryAdd(workflow.WorkflowType, workflow)) continue;

            if (ScheduleJobOf(workflow) is { } schedule) jobs.Add(schedule);
            foreach (var name in workflow.Aliases.Prepend(workflow.Name))
                _byName.TryAdd(name, workflow);
            foreach (var signal in workflow.Signals)
                _bySignal[signal] = _bySignal.ContainsKey(signal) ? null : workflow;
        }

        Descriptors = jobs;
        Handlers = [.. _byType.Values.Select(ConsumerOf)];
    }

    /// <summary>The jobs of the workflows' schedules.</summary>
    public IReadOnlyList<JobDescriptor> Descriptors { get; }

    /// <summary>The consumers of the messages that advance the runs, one per workflow.</summary>
    public IReadOnlyList<QueueHandlerDescriptor> Handlers { get; }

    /// <summary>The workflow of a class.</summary>
    /// <exception cref="InvalidOperationException">No composed workflow is <paramref name="workflowType"/>.</exception>
    public WorkflowDescriptor For(Type workflowType) {
        return _byType.TryGetValue(workflowType, out var found)
            ? found
            : throw new InvalidOperationException(
                $"The class '{workflowType.FullName}' is no composed workflow: add [Workflow(\"name\")] to it, implement "
                + "IWorkflow<TInput>, and compose its module and switch it on.");
    }

    /// <summary>The workflow that declares <paramref name="signal"/> (FR-017).</summary>
    /// <exception cref="InvalidOperationException">No composed workflow declares the signal, or two do.</exception>
    public WorkflowDescriptor ForSignal(Signal signal) {
        if (!_bySignal.TryGetValue(signal, out var workflow))
            throw new InvalidOperationException(
                $"The signal '{signal.Name}' is declared by no composed workflow: declare it as a public static readonly "
                + "field of its workflow class (public static readonly Signal<Approval> Approval = new(\"approval\")), and "
                + "send that field, so the signal goes to the runs of that workflow.");

        return workflow ?? throw new InvalidOperationException(
            $"The signal '{signal.Name}' is declared by two composed workflows, which share one instance: a signal goes "
            + "to the runs of the one workflow that declares it. Give each workflow a signal of its own.");
    }

    /// <summary>The composed workflows, one per class.</summary>
    public IEnumerable<WorkflowDescriptor> Workflows => _byType.Values;

    /// <summary>Every name and former name of the composed workflows: the stored names the build knows.</summary>
    public string[] KnownNames => [.. _byName.Keys.Order(StringComparer.Ordinal)];

    /// <summary>The workflow of a stored name, current or former.</summary>
    public bool TryGetByName(string name, out WorkflowDescriptor workflow) {
        return _byName.TryGetValue(name, out workflow!);
    }

    /// <summary>The current name of the workflow a run is stored under, or the stored one when the build does not know it.</summary>
    public string CurrentName(string stored) {
        return _byName.TryGetValue(stored, out var workflow) ? workflow.Name : stored;
    }

    /// <summary>The name of the messages that advance the runs of a workflow.</summary>
    public static string AdvanceNameOf(string workflow) => workflow + ".advance";

    /// <summary>The name of the job of a workflow's schedule, which is the schedule's name and the key of its runs (FR-047).</summary>
    public static string ScheduleNameOf(string workflow) => workflow + ScheduleSuffix;

    // FR-002: a run goes on by a message whose key is the run's id, so two advances of one run never run at the same time.
    // The run's row holds its state and its error, so the queue keeps no dead message of it.
    private static QueueHandlerDescriptor ConsumerOf(WorkflowDescriptor workflow) {
        return new QueueHandlerDescriptor {
            Name = AdvanceNameOf(workflow.Name),
            Aliases = [.. workflow.Aliases.Select(AdvanceNameOf)],
            Queues = [AdvanceQueue],
            ExclusiveKeys = true,
            KeepDead = false,
            MaxAttempts = MaxAttempts,
            OpenAsync = static (_, messages, _) => new ValueTask<object>(new WorkflowAdvanceRequest(Guid.Parse(messages[0].Key!))),
            DispatchAsync = (services, request, ct) => services.GetRequiredService<WorkflowAdvance>()
                .RunAsync(workflow, ((WorkflowAdvanceRequest)request).RunId, ct),
            EndedAsync = static (services, end, ct) => services.GetRequiredService<WorkflowRunStore>().MessageEndedAsync(end, ct)
        };
    }

    // FR-047: the job of a workflow's schedule, by every rule of a schedule on a job: its name is its key, so two of its runs
    // never overlap; it is enqueued by the claim's schedule step, listed, paused, resumed and run now as any schedule, under
    // the tenant rules of a schedule. Its command is the input the schedule created, and its dispatch starts the run with
    // the schedule's name as the run's key in its own transaction, which marks the job done (WorkflowScheduleStart). A former
    // name of the workflow is a former name of the job, so a renamed workflow keeps its schedule's row.
    private static JobDescriptor? ScheduleJobOf(WorkflowDescriptor workflow) {
        if (workflow.Schedule is not { } schedule) return null;

        var commandType = workflow.ScheduleCommandType
                          ?? throw new InvalidOperationException(
                              $"The workflow '{workflow.Name}' has a schedule without a ScheduleCommandType: the job of its "
                              + "schedule is known by WorkflowScheduleCommand<TWorkflow> of its class, which the build names.");
        var name = ScheduleNameOf(workflow.Name);
        return new JobDescriptor {
            Name = name,
            Aliases = [.. workflow.Aliases.Select(ScheduleNameOf)],
            Module = workflow.Module,
            HandlerType = workflow.WorkflowType,
            CommandType = commandType,
            RunsInTransaction = true,
            Key = _ => name,
            Schedule = schedule,
            Serialize = workflow.SerializeInput,
            Deserialize = workflow.DeserializeInput,
            DispatchAsync = (services, input, ct) => WorkflowScheduleStart.RunAsync(services, workflow, name, input, ct)
        };
    }
}

/// <summary>What the message of an advance asks for: that the run goes on.</summary>
internal sealed record WorkflowAdvanceRequest(Guid RunId);
