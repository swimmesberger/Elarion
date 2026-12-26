using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.AmbientTenant;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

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

    /// <summary>Tells the end in the open transaction of the scope of <paramref name="services"/>.</summary>
    public async ValueTask TellAsync(IServiceProvider services, JobRow job, string state, AppError? error, string? answer,
        CancellationToken ct) {
        if (!Tells(job.ParentId)) return;

        using var tenant = TenantLabel.Enter(services, job.TenantId);
        var end = new JobEnd(job.Id, job.Name, job.ParentId!.Value, JobStates.Parse(state), error, answer);
        foreach (var observer in _observers) await observer.EndedAsync(services, end, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs <paramref name="write"/>, which ends a job, in a transaction of a scope of its own, which the observers share:
    /// the transaction of a claim has no scope.
    /// </summary>
    /// <param name="scopes">The scopes of the job's store.</param>
    /// <param name="write">Writes the end; answers whether to commit it.</param>
    /// <param name="ct">Cancels the write.</param>
    public static async Task InScopeAsync(IServiceScopeFactory scopes,
        Func<IServiceProvider, ISqlSession, Task<bool>> write, CancellationToken ct) {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await using var unit = await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct)
            .ConfigureAwait(false);
        if (await write(services, services.GetRequiredService<ISqlSession>()).ConfigureAwait(false))
            await unit.CommitAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
