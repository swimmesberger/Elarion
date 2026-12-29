using System.ComponentModel;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Jobs;

/// <summary>
/// What the test support asks of the job store (spec 0068, FR-049): the jobs of a command as a session sees them, and a
/// run of the due ones on the calling test. The job store implements and registers it, so the test support needs no reference to
/// the store's package: a host without it has no implementation, and the test support says what to reference. Not for an
/// application, whose tests use <c>ElarionTestFixture.Jobs</c>.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IJobTestSupport {
    /// <summary>
    /// The jobs of <paramref name="commandType"/> and its former names, oldest first, as the SQL session of
    /// <paramref name="services"/> sees them: the committed ones from a scope of its own, and the ones of an open
    /// transaction too from a scope inside it.
    /// </summary>
    /// <param name="services">The services of the scope whose session reads.</param>
    /// <param name="commandType">The command of a job.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <exception cref="InvalidOperationException">No composed job takes <paramref name="commandType"/>.</exception>
    Task<IReadOnlyList<JobListing>> ListAsync(IServiceProvider services, Type commandType, CancellationToken ct);

    /// <summary>
    /// The state the job <paramref name="jobId"/> saved (spec 0082), as JSON, as the SQL session of
    /// <paramref name="services"/> sees it; <see langword="null"/> when it saved none or no such job is stored.
    /// </summary>
    /// <param name="services">The services of the scope whose session reads.</param>
    /// <param name="jobId">The job's id.</param>
    /// <param name="ct">Cancels the read.</param>
    Task<string?> ReadStateAsync(IServiceProvider services, Guid jobId, CancellationToken ct);

    /// <summary>
    /// Runs the due jobs of a store one at a time, in the order the claim takes them (the queues' priorities, then the due
    /// times), through the worker's claim, scope, pipeline and end, until none is due by the host's clock.
    /// </summary>
    /// <param name="scopes">The store's scopes: the application's, or one tenant's under a store per tenant.</param>
    /// <param name="maxRuns">How many runs one call makes before it gives up on a job that keeps enqueueing itself.</param>
    /// <param name="ct">Cancels the claims and the runs' tokens.</param>
    /// <returns>Every attempt the call made, in order, with how it ended.</returns>
    /// <exception cref="InvalidOperationException">
    /// The host runs its own worker, which would race the call; or the call made <paramref name="maxRuns"/> runs and
    /// something is still due.
    /// </exception>
    Task<IReadOnlyList<JobAttemptReport>> RunDueAsync(IServiceScopeFactory scopes, int maxRuns, CancellationToken ct);

    /// <summary>
    /// Handles the times of the schedules of a store that are due by the host's clock, as the worker's claim does, and
    /// runs nothing (spec 0069, FR-031): <see cref="RunDueAsync"/> leaves schedules alone, so a test starts them only by
    /// moving its clock.
    /// </summary>
    /// <param name="scopes">The store's scopes.</param>
    /// <param name="ct">Cancels the claim.</param>
    /// <returns>The jobs the schedules enqueued.</returns>
    /// <exception cref="InvalidOperationException">The host runs its own worker, or a schedule could not be handled.</exception>
    Task<IReadOnlyList<Guid>> StartDueSchedulesAsync(IServiceScopeFactory scopes, CancellationToken ct);
}

/// <summary>A job as <see cref="IJobTestSupport.ListAsync"/> found it, with its command read back.</summary>
/// <param name="Job">The job.</param>
/// <param name="Command">Its command, as the worker would dispatch it.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record JobListing(JobInfo Job, object Command);

/// <summary>One attempt <see cref="IJobTestSupport.RunDueAsync"/> made, and how it ended.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record JobAttemptReport {
    /// <summary>The job after the attempt.</summary>
    public required JobInfo Job { get; init; }

    /// <summary>The command the attempt ran; <see langword="null"/> when the stored command could not be read.</summary>
    public object? Command { get; init; }

    /// <summary>The attempt, starting at 1.</summary>
    public required int Attempt { get; init; }

    /// <summary>The error the attempt ended with, or <see langword="null"/> when its handler succeeded.</summary>
    public AppError? Error { get; init; }

    /// <summary>Whether the attempt postponed its job (<see cref="AppError.RetryAfter"/>, spec 0092).</summary>
    public bool Postponed { get; init; }
}
