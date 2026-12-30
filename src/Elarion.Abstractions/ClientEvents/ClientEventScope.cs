using Elarion.Abstractions.Stores;

namespace Elarion.Abstractions.ClientEvents;

/// <summary>
/// The audience of a single client-event publish: everyone on the topic (<see cref="Global"/>), one user
/// (<see cref="User"/>), the subscribers of an application-defined resource key (<see cref="Resource"/>), or, on a
/// <see cref="PerStoreAttribute">per-store</see> topic, the subscribers in one store (<see cref="InStore"/>).
/// </summary>
/// <remarks>
/// Scope is data computed at publish time (e.g. <c>ClientEventScope.Resource($"customer:{evt.CustomerId}")</c>)
/// — which is why audience routing is an argument and not an attribute. The <see langword="default"/> value is
/// <see cref="Global"/>.
/// </remarks>
public readonly record struct ClientEventScope {
    private ClientEventScope(ClientEventScopeKind kind, string? value) {
        Kind = kind;
        Value = value;
    }

    /// <summary>The audience kind.</summary>
    public ClientEventScopeKind Kind { get; }

    /// <summary>The user id (<see cref="ClientEventScopeKind.User"/>), resource key
    /// (<see cref="ClientEventScopeKind.Resource"/>) or key of the store (<see cref="ClientEventScopeKind.Store"/>);
    /// <see langword="null"/> for <see cref="Global"/> and <see cref="OwnStore"/>.</summary>
    public string? Value { get; }

    /// <summary>Every subscriber of the topic. Refused on a <see cref="PerStoreAttribute">per-store</see>
    /// topic: publish with <see cref="InStore"/> there.</summary>
    public static ClientEventScope Global { get; } = new(ClientEventScopeKind.Global, null);

    /// <summary>
    /// The subscribers of a <see cref="PerStoreAttribute">per-store</see> topic who are in the application's own store, which in a
    /// host with one database is every subscriber. Refused on a topic that is not per store.
    /// </summary>
    public static ClientEventScope OwnStore { get; } = new(ClientEventScopeKind.OwnStore, null);

    /// <summary>The subscribers authenticated as <paramref name="userId"/>.</summary>
    public static ClientEventScope User(string userId) {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        return new ClientEventScope(ClientEventScopeKind.User, userId);
    }

    /// <summary>The subscribers of the application-defined resource <paramref name="key"/>.</summary>
    public static ClientEventScope Resource(string key) {
        ArgumentException.ThrowIfNullOrEmpty(key);
        return new ClientEventScope(ClientEventScopeKind.Resource, key);
    }

    /// <summary>
    /// The subscribers of a <see cref="PerStoreAttribute">per-store</see> topic who opened their stream in the store named
    /// <paramref name="key"/> (<see cref="StoreScope.Key"/>). Refused on a topic that is not per store.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="key"/> is <see langword="null"/> or empty.</exception>
    public static ClientEventScope Store(string key) {
        ArgumentException.ThrowIfNullOrEmpty(key);
        return new ClientEventScope(ClientEventScopeKind.Store, key);
    }

    /// <summary>
    /// The subscribers of a <see cref="PerStoreAttribute">per-store</see> topic who are in <paramref name="store"/>: what a publisher
    /// uses, with the store its scope is in (<see cref="StoreScope.In"/>).
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="store"/> is <see cref="StoreScope.None"/>: nobody is in no store.</exception>
    public static ClientEventScope InStore(StoreScope store) {
        return store.Kind switch {
            StoreScopeKind.Only or StoreScopeKind.Own => OwnStore,
            StoreScopeKind.Keyed => Store(store.Key!),
            _ => throw new ArgumentException(
                "The scope that publishes is in no store, so the event has no audience. Enter the store the change was made in, or publish for a user.",
                nameof(store))
        };
    }
}
