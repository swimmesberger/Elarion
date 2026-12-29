using Elarion.Abstractions;
using Elarion.Abstractions.Mail;
using Elarion.Abstractions.Webhooks;

namespace Elarion.AotHost.Sales;

/// <summary>What a shop tells this host (spec 0160).</summary>
[WebhookReceiver("shop")]
public sealed record ShopWebhook : ReceivedWebhook;

/// <summary>Sends an order to the office: the mail in the transaction that ends the webhook's message.</summary>
public sealed class ForwardOrder(IMailer mailer) : IHandler<ShopWebhook> {
    public async ValueTask<Result> HandleAsync(ShopWebhook webhook, CancellationToken ct) {
        var mail = await mailer.EnqueueAsync(new OutgoingMail { To = "office@example.com", Subject = webhook.Type, Text = webhook.Body }, ct: ct);
        return mail.IsSuccess ? Result.Success() : mail.Error;
    }
}
