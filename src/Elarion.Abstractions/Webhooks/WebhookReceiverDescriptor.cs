namespace Elarion.Abstractions.Webhooks;

/// <summary>
/// A declared receiver. The generator registers one for each <see cref="WebhookReceiverAttribute"/> with its module, so the receivers of a
/// module that is switched off are not there; a package registers its own.
/// </summary>
public sealed record WebhookReceiverDescriptor {
    /// <summary>The name of the receiver, a part of its URL.</summary>
    public required string Name { get; init; }

    /// <summary>Former names, whose URLs work as well.</summary>
    public IReadOnlyList<string> Aliases { get; init; } = [];

    /// <summary>The module that declares it.</summary>
    public required string Module { get; init; }

    /// <summary>The record its handler gets.</summary>
    public required Type Type { get; init; }

    /// <summary>How the sender signs; <see langword="null"/> for Standard Webhooks.</summary>
    public IWebhookScheme? Scheme { get; init; }

    /// <summary>
    /// Puts a webhook that was checked into the queue of the receiver, on the session of the services it gets: makes the record of
    /// <see cref="Type"/> from the members of the one it is given.
    /// </summary>
    public required Func<IServiceProvider, ReceivedWebhook, CancellationToken, ValueTask> EnqueueAsync { get; init; }
}
