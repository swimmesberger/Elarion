namespace Elarion.Abstractions.Webhooks;

/// <summary>
/// Declares an event for the outside: the name an endpoint chooses it by and a receiver finds in the body.
/// </summary>
/// <remarks>
/// <c>[RequirePermission]</c>, <c>[RequireRole]</c>, <c>[RequireClaim]</c> and <c>[RequirePolicy]</c> on the same record say who may let an
/// endpoint get it. They are asked when somebody chooses the event, and of everybody who changes where the endpoint sends or what.
/// </remarks>
/// <example>
/// <code>
/// [WebhookEvent("invoice.paid", Description = "An invoice was paid in full.")]
/// [RequirePermission("invoices", Verbs.Read)]
/// public sealed record InvoicePaidWebhook : IWebhookEvent {
///     public required Guid InvoiceId { get; init; }
///     public required DateTimeOffset PaidAt { get; init; }
/// }
/// </code>
/// </example>
/// <param name="name">Parts of letters, digits and <c>_</c>, separated by dots: <c>invoice.paid</c>. It never changes.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class WebhookEventAttribute(string name) : Attribute {
    /// <summary>The name of the event type.</summary>
    public string Name { get; } = name;

    /// <summary>What happened, for the person who chooses the events of an endpoint.</summary>
    public string? Description { get; init; }
}
