using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Webhooks;

namespace Elarion.AotHost.Sales;

/// <summary>An event for the servers of other people, and the operation the smoke test publishes it with.</summary>
[AppModule("Sales")]
public static partial class SalesModule;

/// <summary>What a receiver learns of a closed sale.</summary>
[WebhookEvent("sale.closed", Description = "A sale was closed.")]
[RequirePermission("sales", "close")]
public sealed record SaleClosedWebhook : IWebhookEvent {
    public required Guid SaleId { get; init; }
    public required decimal Total { get; init; }
}

/// <summary>Closes a sale: the event and its delivery to each endpoint in the operation's transaction (spec 0159).</summary>
[Operation("sales.close")]
[HttpEndpoint("sales")]
public sealed class CloseSale(IWebhookPublisher webhooks) : IHandler<CloseSale.Command, Result<Guid>> {
    public sealed record Command(decimal Total) : ICommand;

    public async ValueTask<Result<Guid>> HandleAsync(Command command, CancellationToken ct) {
        var sale = Guid.CreateVersion7();
        await webhooks.PublishAsync(new SaleClosedWebhook { SaleId = sale, Total = command.Total }, ct);
        return sale;
    }
}
