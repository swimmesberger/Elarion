using Elarion.Abstractions.Jobs;

namespace Elarion.Jobs;

/// <summary>
/// Tells the packages built on jobs of the ends of the jobs they enqueued for a parent (<see cref="IJobEndObserver"/>). A
/// job without a parent, and every job of a host without an observer, ends as if there were none.
/// </summary>
internal sealed class JobEnds(IEnumerable<IJobEndObserver> observers) {
    private readonly IJobEndObserver[] _observers = [.. observers];

    /// <summary>Whether an observer hears of the end of a job with <paramref name="parentId"/>.</summary>
    public bool Tells(Guid? parentId) => parentId is not null && _observers.Length > 0;

    /// <summary>Whether an observer hears of the ends of jobs with a parent.</summary>
    public bool Any => _observers.Length > 0;

    /// <summary>Tells the end in the open transaction of the scope of <paramref name="services"/>, in the job's tenant.</summary>
    public async ValueTask TellAsync(IServiceProvider services, JobEnd end, CancellationToken ct) {
        foreach (var observer in _observers) await observer.EndedAsync(services, end, ct).ConfigureAwait(false);
    }
}
