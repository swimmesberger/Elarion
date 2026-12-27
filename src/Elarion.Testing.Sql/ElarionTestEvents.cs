using Elarion.Abstractions;
using Elarion.Abstractions.Messaging;
using Elarion.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Testing.Sql;

/// <summary>
/// The integration events of the host under test (spec 0127, FR-012): <see cref="PublishedAsync{TEvent}"/> lists what was
/// published, and <see cref="DeliverAsync"/> hands it to the <c>[ConsumeEvent]</c> consumers on the calling test.
/// <see cref="ElarionTestFixture.Events"/>, or <see cref="TenantStoreTestFixture.EventsIn"/> for one tenant's store.
/// </summary>
/// <remarks>
/// The host composes the package <c>Elarion.Messaging.Journals</c>, and its own workers are off
/// (<c>Elarion:Journals:RunWorker</c> and <c>Elarion:Queues:RunWorker</c> set to <see langword="false"/>). Both calls see what
/// committed; <see cref="ElarionTestScope.Events"/> lists what an open test scope published. A handler with
/// <c>[ConsumeJournal]</c> runs with <see cref="ElarionTestFixture.Journals"/>.
/// </remarks>
/// <example>
/// <code>
/// (await host.Events.PublishedAsync&lt;InvoiceCreated&gt;()).Should().ContainSingle();
///
/// var deliveries = await host.Events.DeliverAsync();
/// deliveries.Should().OnlyContain(delivery =&gt; delivery.Error == null);
/// </code>
/// </example>
public sealed class ElarionTestEvents {
    /// <summary>How many deliveries <see cref="DeliverAsync"/> makes before it gives up, unless told otherwise.</summary>
    public const int DefaultMaxDeliveries = 1000;

    private readonly ElarionTestFixture _fixture;
    private readonly string? _tenantId;

    internal ElarionTestEvents(ElarionTestFixture fixture, string? tenantId) {
        _fixture = fixture;
        _tenantId = tenantId;
    }

    /// <summary>The committed events of a type that are kept, delivered or not, oldest first.</summary>
    /// <typeparam name="TEvent">The event's type.</typeparam>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="InvalidOperationException">The host has no durable integration events.</exception>
    public async Task<IReadOnlyList<TestEvent<TEvent>>> PublishedAsync<TEvent>(CancellationToken cancellationToken = default)
        where TEvent : IIntegrationEvent {
        var support = Support(_fixture.Services);
        await using var scope = _fixture.CreateScope(null, _tenantId);
        return TestEvent<TEvent>.From(await support.ListAsync(scope.ServiceProvider, typeof(TEvent), cancellationToken));
    }

    /// <summary>
    /// Runs every delivery that is due on the calling test until none is left, one at a time, each through the worker's own
    /// scope, tenant, pipeline and end; also those of events the consumers publish. A consumer's failure does not throw: it is
    /// a delivery with an <see cref="TestDelivery.Error"/>, which waits for its retry or is dead. Due is by the host's
    /// <see cref="TimeProvider"/>, so a test that moves that clock makes a retry due.
    /// </summary>
    /// <param name="maxDeliveries">How many it makes before it gives up on consumers that keep publishing.</param>
    /// <param name="cancellationToken">Cancels the reads and the token of a running consumer.</param>
    /// <returns>Every delivery, in order.</returns>
    /// <exception cref="InvalidOperationException">
    /// The host has no durable integration events, or runs its own workers, or something is left after
    /// <paramref name="maxDeliveries"/>.
    /// </exception>
    public async Task<IReadOnlyList<TestDelivery>> DeliverAsync(int maxDeliveries = DefaultMaxDeliveries, CancellationToken cancellationToken = default) {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDeliveries, 1);
        var services = _fixture.Services;
        var support = Support(services);
        // The deliveries commit: the next test scope starts from a reset.
        _fixture.MarkCommitted();
        IServiceScopeFactory scopes = _tenantId is null ? services.GetRequiredService<IServiceScopeFactory>() : new TenantScopes(services, _tenantId);
        return [
            .. (await support.DeliverAsync(scopes, maxDeliveries, cancellationToken)).Select(static report => new TestDelivery {
                Consumer = report.Consumer, Event = report.Event, Attempt = report.Attempt, Error = report.Error
            })
        ];
    }

    internal static IEventTestSupport Support(IServiceProvider services) {
        return services.GetService<IEventTestSupport>()
               ?? throw new InvalidOperationException(
                   "The host under test has no durable integration events to list or deliver. Reference the package Elarion.Messaging.Journals in "
                   + "the application (a host with a SQL database then registers it), or call AddElarionDurableEvents in the host.");
    }
}

/// <summary>The integration events a test scope sees on its own session (<see cref="ElarionTestScope.Events"/>).</summary>
public sealed class ElarionTestScopeEvents {
    private readonly IServiceProvider _services;

    internal ElarionTestScopeEvents(IServiceProvider services) {
        _services = services;
    }

    /// <summary>The events of a type as the scope's session sees them, oldest first.</summary>
    /// <typeparam name="TEvent">The event's type.</typeparam>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="InvalidOperationException">The host has no durable integration events.</exception>
    public async Task<IReadOnlyList<TestEvent<TEvent>>> PublishedAsync<TEvent>(CancellationToken cancellationToken = default)
        where TEvent : IIntegrationEvent {
        return TestEvent<TEvent>.From(await ElarionTestEvents.Support(_services).ListAsync(_services, typeof(TEvent), cancellationToken));
    }
}

/// <summary>A published integration event.</summary>
/// <typeparam name="TEvent">Its type.</typeparam>
public sealed record TestEvent<TEvent> where TEvent : IIntegrationEvent {
    /// <summary>Its id, which every consumer reads as <see cref="IEventContext.MessageId"/>.</summary>
    public required Guid Id { get; init; }

    /// <summary>The event, read back from the store.</summary>
    public required TEvent Event { get; init; }

    /// <summary>When it was published.</summary>
    public required DateTimeOffset PublishedAt { get; init; }

    internal static IReadOnlyList<TestEvent<TEvent>> From(IReadOnlyList<PublishedEvent> events) {
        return [.. events.Select(static published => new TestEvent<TEvent> { Id = published.Id, Event = (TEvent)published.Event, PublishedAt = published.PublishedAt })];
    }
}

/// <summary>One call of a consumer that <see cref="ElarionTestEvents.DeliverAsync"/> made, and how it ended.</summary>
public sealed record TestDelivery {
    /// <summary>The name of the consumer (<see cref="ConsumeEventAttribute.Name"/>).</summary>
    public required string Consumer { get; init; }

    /// <summary>The event; <see langword="null"/> when the stored one could not be read.</summary>
    public object? Event { get; init; }

    /// <summary>The attempt, starting at 1.</summary>
    public required int Attempt { get; init; }

    /// <summary>What it failed with, or <see langword="null"/>.</summary>
    public AppError? Error { get; init; }
}
