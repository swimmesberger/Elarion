using System.ComponentModel;
using Elarion.Abstractions;
using Elarion.Abstractions.Queues;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Queues;

/// <summary>
/// What the package <c>Elarion.Testing.Sql</c> asks a queue for (spec 0126, FR-029), so it references no queue. Not for an
/// application, whose tests use <c>ElarionTestFixture.Queues</c>.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IQueueTestSupport {
    /// <summary>
    /// The messages of <paramref name="messageType"/> that did not end, or are dead, oldest first, as the SQL session of
    /// <paramref name="services"/> sees them.
    /// </summary>
    /// <param name="services">The services of the scope whose session reads.</param>
    /// <param name="messageType">A type with <c>[Queue]</c>.</param>
    /// <param name="ct">Cancels the read.</param>
    Task<IReadOnlyList<QueueListing>> ListAsync(IServiceProvider services, Type messageType, CancellationToken ct);

    /// <summary>
    /// Runs the due messages of a store one call at a time, through the worker's claim, scope, pipeline and end, until none is
    /// due by the host's clock: the queue of the highest priority first, and between those of one the message due first.
    /// </summary>
    /// <param name="scopes">The store's scopes: the application's, or one tenant's under a store per tenant.</param>
    /// <param name="maxCalls">How many calls it makes before it gives up on a message that keeps sending itself.</param>
    /// <param name="ct">Cancels the claims and the calls' tokens.</param>
    /// <param name="only">The names whose messages it runs, or <see langword="null"/> for every name.</param>
    /// <param name="ended">Told of each call once its end is written.</param>
    /// <exception cref="InvalidOperationException">
    /// The host runs its own worker, which would race the call; or something is still due after <paramref name="maxCalls"/>.
    /// </exception>
    Task<IReadOnlyList<QueueCallReport>> RunDueAsync(IServiceScopeFactory scopes, int maxCalls, CancellationToken ct,
        IReadOnlyList<string>? only = null, Func<QueueCallReport, Task>? ended = null);
}

/// <summary>A stored message as <see cref="IQueueTestSupport.ListAsync"/> lists it.</summary>
/// <param name="Info">Where it stands.</param>
/// <param name="Message">The message, read back as the worker would.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record QueueListing(MessageInfo Info, object Message);

/// <summary>One call of a consumer.</summary>
/// <param name="Name">The name of its messages.</param>
/// <param name="Queue">The queue they waited in.</param>
/// <param name="Ids">Their ids.</param>
/// <param name="Request">What the handler got; <see langword="null"/> when the stored messages could not be read.</param>
/// <param name="Attempt">The attempt, the highest of a batch.</param>
/// <param name="Error">What the call failed with, or <see langword="null"/>.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record QueueCallReport(string Name, string Queue, IReadOnlyList<Guid> Ids, object? Request, int Attempt, AppError? Error);
