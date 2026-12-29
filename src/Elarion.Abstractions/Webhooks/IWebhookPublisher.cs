using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Webhooks;

/// <summary>
/// Sends events to the servers of customers (spec 0159, ADR-0312): every endpoint that chose the event gets it, signed, and again until its
/// server took it. The package <c>Elarion.Webhooks</c> implements it.
/// </summary>
/// <remarks>
/// Publish from a consumer of the internal event, which has the data at hand and keeps the command free of it.
/// </remarks>
/// <example>
/// <code>
/// [ConsumeEvent]
/// public sealed class PublishInvoicePaid(IWebhookPublisher webhooks) : IHandler&lt;InvoicePaid&gt; {
///     public async ValueTask&lt;Result&gt; HandleAsync(InvoicePaid e, CancellationToken ct) {
///         await webhooks.PublishAsync(new InvoicePaidWebhook { InvoiceId = e.InvoiceId, PaidAt = e.PaidAt }, ct);
///         return Result.Success();
///     }
/// }
/// </code>
/// </example>
[UsesCapability(ElarionCapability.Webhooks)]
public interface IWebhookPublisher {
    /// <summary>
    /// Writes the event for every endpoint that chose its type, in the caller's transaction, or at once outside of one. Without such an
    /// endpoint it writes nothing. Where one instance serves several tenants, only the endpoints of the caller's tenant get it.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The type is no declared event of a module that is switched on, or the body is larger than 64 KB: send ids and let the receiver ask for
    /// the rest.
    /// </exception>
    ValueTask PublishAsync<TEvent>(TEvent webhookEvent, CancellationToken ct = default) where TEvent : class, IWebhookEvent;
}
