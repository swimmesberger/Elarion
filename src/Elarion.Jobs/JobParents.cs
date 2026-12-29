using Elarion.Abstractions.Jobs;

namespace Elarion.Jobs;

/// <summary>
/// The packages built on jobs, by the resource they enqueue jobs for (<see cref="IJobParentObserver"/>). A job without a
/// parent, and one whose resource no package of this host answers for, ends and is retried as if there were none.
/// </summary>
internal sealed class JobParents(IEnumerable<IJobParentObserver> observers) {
    private readonly Dictionary<string, IJobParentObserver> _byResource =
        observers.ToDictionary(static observer => observer.Resource, StringComparer.Ordinal);

    /// <summary>Whether a package hears of the ends of jobs with a parent.</summary>
    public bool Any => _byResource.Count > 0;

    /// <summary>The package that answers for <paramref name="parent"/>, or <see langword="null"/>.</summary>
    public IJobParentObserver? Of(JobParent? parent) {
        return parent is null ? null : _byResource.GetValueOrDefault(parent.Resource);
    }
}
