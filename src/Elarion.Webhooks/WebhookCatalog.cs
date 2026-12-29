using Elarion.Abstractions.Webhooks;

namespace Elarion.Webhooks;

/// <summary>The event types of the modules that are switched on, by their name and by their record.</summary>
internal sealed class WebhookCatalog {
    private readonly Dictionary<string, WebhookEventType> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, WebhookEventType> _byType = [];

    public WebhookCatalog(IEnumerable<WebhookEventType> types) {
        foreach (var type in types) {
            // Within one assembly the build says it (ELWHK002).
            if (_byName.TryGetValue(type.Name, out var other) && other.Type != type.Type)
                throw new InvalidOperationException(
                    $"The webhook event '{type.Name}' is declared by {other.Type.FullName} and by {type.Type.FullName}. An endpoint chooses an event "
                    + "by its name, so give each its own.");

            _byName[type.Name] = type;
            _byType[type.Type] = type;
        }

        All = [.. _byName.Values.OrderBy(static type => type.Name, StringComparer.Ordinal)];
    }

    /// <summary>All of them, by name.</summary>
    public IReadOnlyList<WebhookEventType> All { get; }

    public WebhookEventType? Find(string name) {
        return _byName.GetValueOrDefault(name);
    }

    public WebhookEventType? Find(Type type) {
        return _byType.GetValueOrDefault(type);
    }
}
