using Elarion.Jobs;

namespace Elarion.Workflows;

/// <summary>
/// The count of the ends of a host's runs (spec 0083, FR-048): the host's job store tells it every committed end of its
/// jobs, and the end of a job named as one of the host's own workflows is the end of a run. It knows only its host's catalog,
/// so hosts that share a process count only their own runs.
/// </summary>
internal sealed class WorkflowRunEnds(WorkflowCatalog catalog) : IJobEndCount {
    /// <inheritdoc />
    public bool Enabled => WorkflowTelemetry.Ended.Enabled;

    /// <inheritdoc />
    public void Ended(string name, string outcome) {
        // The store tells the job's current name: a run's job is named as its workflow.
        if (catalog.TryGetByName(name, out var workflow) && workflow.Name == name)
            WorkflowTelemetry.RecordEnded(name, outcome);
    }
}
