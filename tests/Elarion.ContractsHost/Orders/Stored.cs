using Elarion.Abstractions;
using Elarion.Abstractions.DurableObjects;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Settings;
using Elarion.Abstractions.Workflows;

namespace Elarion.ContractsHost.Orders;

// What outlives a build in the database: one of each kind.

[Job("orders.print", Aliases = ["orders.printSlip"])]
public sealed class PrintOrder : IHandler<PrintOrder.Command> {
    public sealed record Command(Guid Id, int Copies) : ICommand;

    public ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        return ValueTask.FromResult(Result.Success());
    }
}

[Queue("orders.pick", Key = nameof(Id))]
public sealed record PickOrder(Guid Id, IReadOnlyList<OrderLine> Lines);

public sealed class OrderPicker : IHandler<PickOrder> {
    public ValueTask<Result> HandleAsync(PickOrder message, CancellationToken ct) {
        return ValueTask.FromResult(Result.Success());
    }
}

[Journal("orders.history", Key = nameof(Id))]
public abstract record OrderEntry(Guid Id);

[JournalEntry("placed")]
public sealed record OrderPlaced(Guid Id, decimal Total) : OrderEntry(Id);

[JournalEntry("shipped")]
public sealed record OrderShipped(Guid Id, string? Parcel) : OrderEntry(Id);

[ConsumeJournal("orders.statistics")]
public sealed class OrderStatistics : IHandler<OrderEntry> {
    public ValueTask<Result> HandleAsync(OrderEntry entry, CancellationToken ct) {
        return ValueTask.FromResult(Result.Success());
    }
}

/// <summary>Other modules hear of it.</summary>
public sealed record OrderCancelled(Guid Id, string Reason) : IIntegrationEvent;

[ConsumeEvent]
public sealed class CancelledOrders : IHandler<OrderCancelled> {
    public ValueTask<Result> HandleAsync(OrderCancelled cancelled, CancellationToken ct) {
        return ValueTask.FromResult(Result.Success());
    }
}

public sealed record StockState(int OnHand, IReadOnlyDictionary<string, int> Reserved);

[DurableObject("orders.stock")]
public sealed class Stock(IDurableObjectContext<string, StockState> self) {
    public ValueTask<Result<int>> OnHandAsync(CancellationToken ct) {
        return new(self.State?.OnHand ?? 0);
    }
}

[Workflow("orders.delivery")]
public sealed class Delivery : IWorkflow<Delivery.Input> {
    public static readonly Signal<Arrival> Arrived = new("arrived");

    public async ValueTask<Result> RunAsync(Input input, IWorkflowRun run) {
        var printed = await run.StepAsync("print", new PrintOrder.Command(input.OrderId, 1));
        if (!printed.IsSuccess) return printed.Error;

        return await run.WaitAsync(Arrived, TimeSpan.FromDays(14)) is null ? AppError.BusinessRule("It did not arrive.") : Result.Success();
    }

    public sealed record Input(Guid OrderId);

    public sealed record Arrival(DateTimeOffset At, string SignedBy);
}

public sealed record Numbering(string Prefix, int Digits);

[SettingDefinitions]
public static partial class OrderSettings {
    [Setting("orders:numbering", DefaultFactory = nameof(DefaultNumbering))]
    public static partial SettingDefinition<Numbering> Numbering { get; }

    private static Numbering DefaultNumbering() {
        return new Numbering("O", 6);
    }
}
