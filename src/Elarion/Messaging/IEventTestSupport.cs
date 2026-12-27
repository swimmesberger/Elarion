using System.ComponentModel;
using Elarion.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Messaging;

/// <summary>
/// What the package <c>Elarion.Testing.Sql</c> asks the durable bus of integration events for (spec 0127, FR-012), so it
/// references no bus. Not for an application, whose tests use <c>ElarionTestFixture.Events</c>.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IEventTestSupport {
    /// <summary>
    /// The published events of <paramref name="eventType"/> that are kept, oldest first, as the SQL session of
    /// <paramref name="services"/> sees them: also those its open transaction published.
    /// </summary>
    Task<IReadOnlyList<PublishedEvent>> ListAsync(IServiceProvider services, Type eventType, CancellationToken ct);

    /// <summary>
    /// Runs the deliveries of the published events that are due by the host's clock, one at a time, until none is left.
    /// </summary>
    /// <param name="scopes">The store's scopes: the application's, or one tenant's under a store per tenant.</param>
    /// <param name="maxDeliveries">How many it makes before it gives up on consumers that keep publishing.</param>
    /// <param name="ct">Cancels the reads and the consumers' tokens.</param>
    /// <exception cref="InvalidOperationException">
    /// The host runs its own worker, which would race the call; or something is left after <paramref name="maxDeliveries"/>.
    /// </exception>
    Task<IReadOnlyList<DeliveryReport>> DeliverAsync(IServiceScopeFactory scopes, int maxDeliveries, CancellationToken ct);
}

/// <summary>A published event.</summary>
/// <param name="Id">Its id, which each consumer reads as the message id of its context.</param>
/// <param name="Event">The event, read back as a consumer would.</param>
/// <param name="PublishedAt">When it was published.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record PublishedEvent(Guid Id, object Event, DateTimeOffset PublishedAt);

/// <summary>One call of a consumer.</summary>
/// <param name="Consumer">The name its deliveries are stored under.</param>
/// <param name="Event">The event; <see langword="null"/> when the stored one could not be read.</param>
/// <param name="Attempt">The attempt, starting at 1.</param>
/// <param name="Error">What the call failed with, or <see langword="null"/>.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record DeliveryReport(string Consumer, object? Event, int Attempt, AppError? Error);
