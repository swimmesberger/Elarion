using System.Diagnostics.CodeAnalysis;
using Elarion.Abstractions.Authorization;

namespace Elarion.ClientEvents;

/// <summary>
/// A registered client-event topic: the wire name clients subscribe to, the <c>IClientEvent</c> contract type
/// published on it, and the requirements evaluated when a client subscribes.
/// </summary>
public sealed record ClientEventTopic {
    /// <summary>The topic name on the wire (recommended shape: <c>{module}.{event}</c>, e.g.
    /// <c>"invoicing.invoiceChanged"</c>).</summary>
    public required string Name { get; init; }

    /// <summary>The client-event contract type serialized as the payload.</summary>
    public required Type EventType { get; init; }

    /// <summary>The name of the <c>[AppModule]</c> that owns the topic (<see cref="ClientEventsBuilder.ForModule"/>),
    /// or <see langword="null"/> for a topic registered by hand without one.</summary>
    public string? Module { get; init; }

    /// <summary>Subscribe-time authorization requirements (always at least "authenticated"; see
    /// <see cref="ClientEventTopicOptions"/>). A denied or unknown topic is reported as not found so the
    /// topic's existence is never leaked.</summary>
    public required AuthorizationRequirements Requirements { get; init; }

    /// <summary>Whether the resource segment is a routing key rather than an entitlement: resource-scoped
    /// subscriptions skip the <c>IClientEventSubscriptionAuthorizer</c> seam once the topic's requirements
    /// pass. Defaults to <see langword="false"/> (fail-closed).</summary>
    public bool AllowAnyResource { get; init; }

    /// <summary>Whether the topic is cut per tenant (<c>[PerTenant]</c>): a subscription without a resource
    /// observes the caller's tenant scope, or <c>ClientEventScope.NoTenant</c>, instead of the global scope, and
    /// the publisher refuses <c>ClientEventScope.Global</c>. Defaults to <see langword="false"/>; cannot be
    /// combined with <see cref="AllowAnyResource"/>.</summary>
    public bool PerTenant { get; init; }

    /// <summary>The permission a subscriber in no tenant needs, in a host with tenants, to observe
    /// <c>ClientEventScope.NoTenant</c> on a <see cref="PerTenant"/> topic; <see langword="null"/> when nobody needs one.
    /// Without it the subscription observes the caller's own user scope only.</summary>
    public string? AllTenantsPermission { get; init; }

    /// <summary>Whether every node publishes the topic's events itself (<c>[PublishedOnEveryNode]</c>), so that an event stays
    /// on the node that published it. Defaults to <see langword="false"/>: an event goes to every node of the host.</summary>
    public bool PublishedOnEveryNode { get; init; }

    /// <summary>The topic's <c>IClientEventSubscriptionObserver</c> implementation, or <see langword="null"/>
    /// when the topic does not observe its subscriptions. Resolved from a fresh DI scope per callback.</summary>
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    public Type? ObserverType { get; init; }

    /// <summary>The last-subscriber linger before the observer sees interest go inactive (the
    /// reload-debounce). Defaults to 5 seconds.</summary>
    public TimeSpan InterestLinger { get; init; } = DefaultInterestLinger;

    /// <summary>The default <see cref="InterestLinger"/>.</summary>
    public static TimeSpan DefaultInterestLinger { get; } = TimeSpan.FromSeconds(5);

    /// <summary>Refuses a topic that is per tenant and also lets any caller name a resource: a routing key every
    /// tenant shares would cross the tenants.</summary>
    internal void EnsureValid() {
        if (PerTenant && AllowAnyResource)
            throw new InvalidOperationException(
                $"Client-event topic '{Name}' is declared per tenant and also allows any resource. A resource key " +
                "that any caller may name is shared by every tenant, so it would deliver one tenant's events to " +
                "another. Remove AllowAnyResource() ([AllowAnyResource]) and let the application's " +
                "IClientEventSubscriptionAuthorizer decide resource subscriptions, or remove PerTenant() ([PerTenant]).");
    }
}
