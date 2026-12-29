namespace Elarion.Abstractions.ClientEvents;

/// <summary>
/// Cuts this <see cref="IClientEvent"/> contract's topic per tenant: a subscriber receives what was published for
/// the tenant its stream was opened in (<see cref="ClientEventScope.Tenant"/>), or, when it is in no tenant, what
/// was published for no tenant (<see cref="ClientEventScope.NoTenant"/>), and never what was published for
/// another tenant.
/// </summary>
/// <remarks>
/// <para>
/// The tenant is taken from the tenant context of the request that opens the stream, once, as the user is for
/// <see cref="ClientEventScope.User"/>; nothing a client sends can name a tenant. A caller in the system scope,
/// and every caller of a host without multi-tenancy, counts as in no tenant. A subscription without a resource
/// observes the caller's tenant scope (or <see cref="ClientEventScope.NoTenant"/>) plus the caller's own user
/// scope, never <see cref="ClientEventScope.Global"/>; a resource subscription is decided by the application's
/// <see cref="IClientEventSubscriptionAuthorizer"/> as on any other topic. The topic's
/// <c>[RequirePermission]</c>/<c>[RequireRole]</c> requirements are still checked when the client subscribes.
/// </para>
/// <para>
/// A publish must name the audience: <see cref="IClientEventPublisher.PublishAsync{TEvent}"/> refuses
/// <see cref="ClientEventScope.Global"/> on a per-tenant topic, since it would reach no one in a tenant.
/// Subscribers outside the tenants are told about a tenant's event only when the publisher also publishes it for
/// <see cref="ClientEventScope.NoTenant"/>. Cannot be combined with <see cref="AllowAnyResourceAttribute"/>: a
/// routing key that every tenant shares would cross them (build error <c>ELCEV004</c>). The imperative
/// equivalent is <c>PerTenant()</c> on the topic's options in <c>AddElarionClientEvents</c>.
/// </para>
/// <para>
/// A publisher that also publishes for <see cref="ClientEventScope.NoTenant"/> tells whoever is in no tenant what happens in all of
/// them, and a person whose sign-in names no tenant, or two, is in none as well. <see cref="AllTenantsPermission"/> names the
/// permission it takes to be told.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [PerTenant, RequirePermission("invoices", "read")]
/// public sealed record InvoiceChanged : IClientEvent {
///     public required Guid InvoiceId { get; init; }
/// }
///
/// await clientEvents.PublishAsync(new InvoiceChanged { InvoiceId = id }, ClientEventScope.Tenant(tenantId), ct);
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class PerTenantAttribute : Attribute {
    /// <summary>
    /// The permission (<c>{resource}.{verb}</c>) a subscriber in no tenant needs, in a host with tenants, to receive what is
    /// published for <see cref="ClientEventScope.NoTenant"/>; <see langword="null"/>, the default, when nobody needs one.
    /// </summary>
    /// <remarks>
    /// Without it the subscription is accepted and stays silent, apart from what is published for the user: the topics of a page
    /// share one stream, which a refusal would end for all of them. It is not asked of a subscriber in a tenant or in the system
    /// scope, nor in a host without multi-tenancy.
    /// </remarks>
    public string? AllTenantsPermission { get; init; }
}
