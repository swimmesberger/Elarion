using Elarion.Abstractions.Stores;

namespace Elarion.Abstractions.ClientEvents;

/// <summary>
/// Cuts this <see cref="IClientEvent"/> contract's topic per store: a subscriber receives what was published for the store its
/// stream was opened in, and never what was published for another one. In a host with one database it changes nothing a
/// subscriber sees; with several stores, such as one per tenant, it keeps them apart.
/// </summary>
/// <remarks>
/// <para>
/// The store is the one the scope of the request that opens the stream is in (<see cref="IScopeStore"/>), read once, as the user
/// is for <see cref="ClientEventScope.User"/>; nothing a client sends can name a store. A subscription without a resource observes
/// that store plus the caller's own user scope, never <see cref="ClientEventScope.Global"/>. A caller in no store
/// (<see cref="StoreScopeKind.None"/>) observes the own user scope only: the subscription is accepted and otherwise silent, because
/// the topics of a page share one stream, which a refusal would end for all of them. A resource subscription is decided by the
/// application's <see cref="IClientEventSubscriptionAuthorizer"/> as on any other topic, and the topic's
/// <c>[RequirePermission]</c>/<c>[RequireRole]</c> requirements are still checked when the client subscribes.
/// </para>
/// <para>
/// A publish names the store: <see cref="ClientEventScope.InStore"/> with the <see cref="StoreScope"/> the change was made in.
/// <see cref="IClientEventPublisher.PublishAsync{TEvent}"/> refuses <see cref="ClientEventScope.Global"/> on a per-store topic, since
/// it would reach no one. Cannot be combined with <see cref="AllowAnyResourceAttribute"/>: a routing key that every store shares would
/// cross them (build error <c>ELCEV004</c>). The imperative equivalent is <c>PerStore()</c> on the topic's options in
/// <c>AddElarionClientEvents</c>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [PerStore, RequirePermission("invoices", "read")]
/// public sealed record InvoiceChanged : IClientEvent {
///     public required Guid InvoiceId { get; init; }
/// }
///
/// await clientEvents.PublishAsync(new InvoiceChanged { InvoiceId = id }, ClientEventScope.InStore(StoreScope.In(services)), ct);
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class PerStoreAttribute : Attribute;
