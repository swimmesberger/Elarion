namespace Elarion.Abstractions.ClientEvents;

/// <summary>The audience kind of a <see cref="ClientEventScope"/>.</summary>
/// <remarks>
/// The numeric values are the form in which nodes tell each other; a node that receives a kind it does
/// not know drops the event. Never renumber a member.
/// </remarks>
public enum ClientEventScopeKind {
    /// <summary>Every subscriber of the topic (that passed the topic's subscribe-time authorization).</summary>
    Global = 0,

    /// <summary>Subscribers whose authenticated user id equals the scope value.</summary>
    User = 1,

    /// <summary>
    /// Subscribers of an application-defined resource key (e.g. <c>"customer:42"</c>); subscribing requires an
    /// <see cref="IClientEventSubscriptionAuthorizer"/> and is denied without one (fail-closed).
    /// </summary>
    Resource = 2,

    /// <summary>
    /// Subscribers of a <see cref="PerStoreAttribute">per-store</see> topic whose stream was opened in the store named by the
    /// scope value. Derived by the server from the scope of the request; a client cannot ask for it.
    /// </summary>
    Store = 3,

    /// <summary>
    /// Subscribers of a <see cref="PerStoreAttribute">per-store</see> topic whose stream was opened in the application's own
    /// store, or in a host with one database.
    /// </summary>
    OwnStore = 4
}
