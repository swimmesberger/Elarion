using Elarion.Abstractions.Authorization;

namespace Elarion.Abstractions.Webhooks;

/// <summary>
/// A declared event for the outside. The generator registers one for each <see cref="WebhookEventAttribute"/> with its module, so the events
/// of a module that is switched off are not there.
/// </summary>
public sealed record WebhookEventType {
    /// <summary>The name an endpoint chooses it by.</summary>
    public required string Name { get; init; }

    /// <summary>What happened, for the person who chooses.</summary>
    public string? Description { get; init; }

    /// <summary>The module that declares it.</summary>
    public required string Module { get; init; }

    /// <summary>The record that is sent.</summary>
    public required Type Type { get; init; }

    /// <summary>Who may let an endpoint get it.</summary>
    public required AuthorizationRequirements Requirements { get; init; }
}
