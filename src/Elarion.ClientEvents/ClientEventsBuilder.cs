using Elarion.Abstractions.ClientEvents;

namespace Elarion.ClientEvents;

/// <summary>
/// Collects the client-event topics one <c>AddElarionClientEvents</c> call declares. Registration is
/// additive across calls (a future generator emits one call per module), and the composed catalog rejects
/// duplicate topic names and duplicate contract types when it is first resolved.
/// </summary>
public sealed class ClientEventsBuilder {
    private readonly List<ClientEventTopic> _topics = [];
    private string? _module;

    /// <summary>
    /// Names the <c>[AppModule]</c> that owns every topic of this call, whichever names they have: the operation schema
    /// of that module holds them, and no other module's does. The generator calls it for the topics it registers; a
    /// topic declared without it belongs to no module and appears only in the application's whole schema.
    /// </summary>
    /// <param name="module">The module's name, as <c>[AppModule]</c> gives it (e.g. <c>"Invoicing"</c>).</param>
    public ClientEventsBuilder ForModule(string module) {
        ArgumentException.ThrowIfNullOrEmpty(module);
        _module = module;
        return this;
    }

    /// <summary>
    /// Declares <typeparamref name="TEvent"/> as the contract of topic <paramref name="name"/>
    /// (recommended shape: <c>{module}.{event}</c>). Nothing reaches the wire without this declaration —
    /// opt-in by enumeration.
    /// </summary>
    /// <typeparam name="TEvent">The client-event contract type.</typeparam>
    /// <param name="name">The topic name clients subscribe to.</param>
    /// <param name="configure">Optional subscribe-time requirements beyond "authenticated".</param>
    /// <exception cref="InvalidOperationException">The options declare the topic per tenant and also allow any
    /// resource.</exception>
    public ClientEventsBuilder AddTopic<TEvent>(string name, Action<ClientEventTopicOptions>? configure = null)
        where TEvent : class, IClientEvent {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var options = new ClientEventTopicOptions();
        configure?.Invoke(options);
        var topic = new ClientEventTopic {
            Name = name,
            EventType = typeof(TEvent),
            Requirements = options.BuildRequirements(),
            AllowAnyResource = options.AllowsAnyResource,
            PerTenant = options.IsPerTenant,
            AllTenantsPermission = options.AllTenantsPermission,
            PublishedOnEveryNode = options.IsPublishedOnEveryNode,
            ObserverType = options.ObserverType,
            InterestLinger = options.InterestLinger ?? ClientEventTopic.DefaultInterestLinger
        };
        topic.EnsureValid();
        _topics.Add(topic);
        return this;
    }

    internal IReadOnlyList<ClientEventTopic> Build() {
        return _module is null ? _topics : [.. _topics.Select(topic => topic with { Module = _module })];
    }
}
