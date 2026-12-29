using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Webhooks;

namespace Elarion.Tests.Webhooks;

/// <summary>
/// The module of the webhook events the tests of spec 0159 publish. Its generated registration (<c>ConfigureDefaultServices</c>) adds the
/// catalog of the events and their JSON metadata, as a host's bootstrapper does for an application's module.
/// </summary>
[AppModule("WebhookTests")]
public static partial class WebhookTestsModule;

/// <summary>An event only some may choose.</summary>
[WebhookEvent("invoice.paid", Description = "An invoice was paid in full.")]
[RequirePermission("invoices", Verbs.Read)]
public sealed record InvoicePaidWebhook : IWebhookEvent {
    public required Guid InvoiceId { get; init; }

    public required string Number { get; init; }

    public required DateTimeOffset PaidAt { get; init; }
}

/// <summary>An event anybody may choose.</summary>
[WebhookEvent("client.renamed", Description = "A client has another name.")]
public sealed record ClientRenamedWebhook(string Name) : IWebhookEvent;
