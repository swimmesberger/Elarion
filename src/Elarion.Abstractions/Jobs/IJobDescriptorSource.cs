namespace Elarion.Abstractions.Jobs;

/// <summary>
/// Jobs that a package makes of declarations of its own rather than of <c>[Job]</c> handlers: the advance of a workflow
/// run is a job of the job store (spec 0083). The job catalog holds them beside the registered
/// <see cref="JobDescriptor"/>s, so they are claimed, retried, kept and purged as any job, and a name they share with a
/// job refuses the catalog.
/// </summary>
public interface IJobDescriptorSource {
    /// <summary>The jobs, made once.</summary>
    IReadOnlyList<JobDescriptor> Descriptors { get; }
}
