using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Modules;

namespace Elarion.ContractsHost.Orders;

/// <summary>What a page and an outsider call, and what a page is told.</summary>
[AppModule("Orders")]
public static partial class OrdersModule;

[JsonConverter(typeof(JsonStringEnumConverter<OrderStatus>))]
public enum OrderStatus { Open, Shipped, Cancelled }

/// <summary>A type of every sort a schema describes in its own way.</summary>
public sealed record Order {
    public required Guid Id { get; init; }
    public required string Number { get; init; }
    public required OrderStatus Status { get; init; }
    public required decimal Total { get; init; }
    public required DateTimeOffset PlacedAt { get; init; }
    public DateOnly? DueOn { get; init; }
    public string? Note { get; init; }
    public required IReadOnlyList<OrderLine> Lines { get; init; }
    public required IReadOnlyDictionary<string, string> Labels { get; init; }
    public Payment? Payment { get; init; }
}

public sealed record OrderLine(string Product, int Quantity, long PriceCents);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(CardPayment), "card")]
[JsonDerivedType(typeof(TransferPayment), "transfer")]
public abstract record Payment;

public sealed record CardPayment(string LastDigits) : Payment;

public sealed record TransferPayment(string Reference) : Payment;

/// <summary>Reads an order; an HTTP API publishes it to outsiders.</summary>
[Operation("orders.get")]
[HttpEndpoint("orders/{id}")]
[HttpApi("public")]
public sealed class GetOrder : IHandler<GetOrder.Query, Result<Order>> {
    public sealed record Query(Guid Id) : IQuery;

    public ValueTask<Result<Order>> HandleAsync(Query query, CancellationToken ct) {
        return ValueTask.FromResult<Result<Order>>(AppError.NotFound("No such order."));
    }
}

/// <summary>Lists orders, with what a request can limit.</summary>
[Operation("orders.list")]
public sealed class ListOrders : IHandler<ListOrders.Query, Result<IReadOnlyList<Order>>> {
    public sealed record Query : IQuery {
        public IReadOnlyList<OrderStatus>? Statuses { get; init; }
        [StringLength(200)] public string? Search { get; init; }
        [Range(1, 100)] public int Take { get; init; } = 20;
    }

    public ValueTask<Result<IReadOnlyList<Order>>> HandleAsync(Query query, CancellationToken ct) {
        return ValueTask.FromResult(Result<IReadOnlyList<Order>>.Success([]));
    }
}

/// <summary>Places an order once, however often it is sent. It was called <c>orders.create</c>.</summary>
[Operation("orders.place", Aliases = ["orders.create"])]
[HttpEndpoint("orders")]
[HttpApi("public")]
[Idempotent]
[RequirePermission("orders", "write")]
public sealed class PlaceOrder : IHandler<PlaceOrder.Command, Result<PlaceOrder.Placed>> {
    public sealed record Command : ICommand {
        [Required, StringLength(40)] public required string Number { get; init; }
        [MinLength(1)] public required IReadOnlyList<OrderLine> Lines { get; init; }
        public Payment? Payment { get; init; }
    }

    public sealed record Placed(Guid Id, OrderStatus Status);

    public ValueTask<Result<Placed>> HandleAsync(Command command, CancellationToken ct) {
        return ValueTask.FromResult(Result<Placed>.Success(new Placed(Guid.CreateVersion7(), OrderStatus.Open)));
    }
}

/// <summary>Tells a page that an order changed.</summary>
[ClientEvent("orders.changed")]
[RequirePermission("orders", "read")]
public sealed record OrderChanged(Guid Id, OrderStatus Status) : IClientEvent;
