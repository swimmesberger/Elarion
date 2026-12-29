using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Elarion.Abstractions;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;

namespace Elarion.Tests.Events;

/// <summary>
/// The module of the integration events and consumers the tests of spec 0127 publish and deliver. Its generated
/// registration (<c>ConfigureDefaultServices</c>) adds the consumers' pipelines and subscriptions and the JSON metadata of
/// the events, as a host's bootstrapper does for an application's module.
/// </summary>
[AppModule("EventTests")]
public static partial class EventTestsModule;

/// <summary>What a test's code sees of one delivery.</summary>
/// <param name="Consumer">The consumer that was called.</param>
/// <param name="Event">The event it got.</param>
/// <param name="Services">The scope of the delivery.</param>
/// <param name="Context">The event's context; a consumer that is a handler has none.</param>
/// <param name="Token">The consumer's token.</param>
public sealed record EventCall(string Consumer, ITaggedEvent Event, IServiceProvider Services, IEventContext? Context,
    CancellationToken Token);

/// <summary>An event a test recognises by its tag.</summary>
public interface ITaggedEvent : IIntegrationEvent {
    string Tag { get; }
}

/// <summary>What the consumers do: record the call, and answer what the test says.</summary>
public sealed class EventScript {
    private readonly ConcurrentQueue<EventCall> _calls = new();

    /// <summary>The gates that were opened, by the tag of the event.</summary>
    public ConcurrentQueue<string> OpenedGates { get; } = new();

    /// <summary>What a consumer does; by default it succeeds.</summary>
    public Func<EventCall, Task<Result>> Behavior { get; set; } = static _ => Task.FromResult(Result.Success());

    /// <summary>The calls of <paramref name="consumer"/> with the events of <paramref name="tag"/>, in order.</summary>
    public IReadOnlyList<EventCall> CallsOf(string consumer, string tag) {
        return [.. _calls.Where(call => call.Consumer == consumer && call.Event.Tag == tag)];
    }

    /// <summary>The calls of every consumer with the events of <paramref name="tag"/>.</summary>
    public IReadOnlyList<EventCall> CallsOf(string tag) {
        return [.. _calls.Where(call => call.Event.Tag == tag)];
    }

    internal async ValueTask<Result> RunAsync(EventCall call) {
        _calls.Enqueue(call);
        return await Behavior(call);
    }
}

/// <summary>An event with a consumer of each kind.</summary>
public sealed record OrderPlaced(string Tag, int Number) : ITaggedEvent;

/// <summary>An event that is a struct, whose metadata the module's own context gives.</summary>
public readonly record struct OrderTicked(string Tag) : ITaggedEvent;

[JsonSerializable(typeof(OrderTicked))]
internal sealed partial class EventTestsJsonContext : JsonSerializerContext;

/// <summary>An event with one consumer, stored under a name of its own; <c>paid</c> is a former one.</summary>
[JournalEntry("order-paid", Aliases = ["paid"])]
public sealed record OrderPaid(string Tag) : ITaggedEvent;

/// <summary>An event nobody consumes.</summary>
public sealed record OrderIgnored(string Tag) : ITaggedEvent;

/// <summary>A consumer that is a handler: it runs in a transaction, which also ends its delivery.</summary>
[ConsumeEvent]
public sealed class ProjectOrder(EventScript script, IServiceProvider services) : IHandler<OrderPlaced> {
    public ValueTask<Result> HandleAsync(OrderPlaced request, CancellationToken ct) {
        return script.RunAsync(new EventCall(nameof(ProjectOrder), request, services, null, ct));
    }
}

/// <summary>Work for the node that holds a role, which a consumer of an event sends.</summary>
[Queue("tests.gates")]
public sealed record OpenGate(string Tag);

/// <summary>Does it.</summary>
[ConsumeQueue]
public sealed class GateKeeper(EventScript script) : IHandler<OpenGate> {
    public ValueTask<Result> HandleAsync(OpenGate request, CancellationToken ct) {
        script.OpenedGates.Enqueue(request.Tag);
        return new ValueTask<Result>(Result.Success());
    }
}

/// <summary>A consumer that is a handler without a transaction.</summary>
[ConsumeEvent]
[NoTransaction]
public sealed class ShipOrder(EventScript script, IServiceProvider services) : IHandler<OrderPlaced> {
    public ValueTask<Result> HandleAsync(OrderPlaced request, CancellationToken ct) {
        return script.RunAsync(new EventCall(nameof(ShipOrder), request, services, null, ct));
    }
}

/// <summary>A consumer that is a method of a service and takes the event's context.</summary>
[Service]
public sealed class OrderMails(EventScript script, IServiceProvider services) {
    [ConsumeEvent]
    public async ValueTask<Result> OnPlaced(OrderPlaced placed, IEventContext<OrderPlaced> context, CancellationToken ct) {
        return await script.RunAsync(new EventCall(nameof(OrderMails), placed, services, context, ct));
    }
}

/// <summary>A consumer of the event that is a struct.</summary>
[ConsumeEvent]
public sealed class CountTick(EventScript script, IServiceProvider services) : IHandler<OrderTicked> {
    public ValueTask<Result> HandleAsync(OrderTicked request, CancellationToken ct) {
        return script.RunAsync(new EventCall(nameof(CountTick), request, services, null, ct));
    }
}

/// <summary>A consumer with a name of its own and a former one, that converges by itself.</summary>
[ConsumeEvent(Name = "orders.bookPayment", Aliases = ["events.Elarion.Tests.Events.BookPaid"])]
[AllowDuplicates]
public sealed class BookPayment(EventScript script, IServiceProvider services) : IHandler<OrderPaid> {
    public ValueTask<Result> HandleAsync(OrderPaid request, CancellationToken ct) {
        return script.RunAsync(new EventCall(nameof(BookPayment), request, services, null, ct));
    }
}

/// <summary>Events with a journal of their own, so a reader may take those of a parcel in order.</summary>
[Journal("parcels", Key = nameof(Tag))]
public abstract record ParcelEvent(string Tag) : ITaggedEvent;

/// <summary>A parcel was packed.</summary>
[JournalEntry("packed")]
public sealed record ParcelPacked(string Tag, int Number) : ParcelEvent(Tag);

/// <summary>A parcel was sent.</summary>
[JournalEntry("sent")]
public sealed record ParcelSent(string Tag) : ParcelEvent(Tag);

/// <summary>A consumer of one kind of event of a journal.</summary>
[ConsumeEvent(Name = "parcels.label")]
public sealed class LabelParcel(EventScript script, IServiceProvider services) : IHandler<ParcelPacked> {
    public ValueTask<Result> HandleAsync(ParcelPacked request, CancellationToken ct) {
        return script.RunAsync(new EventCall(nameof(LabelParcel), request, services, null, ct));
    }
}

/// <summary>A reader of the same journal, in order.</summary>
[ConsumeJournal("parcel-history", Start = JournalStart.Beginning)]
public sealed class ParcelHistory(EventScript script, IServiceProvider services) : IHandler<Batch<ParcelEvent>> {
    public async ValueTask<Result> HandleAsync(Batch<ParcelEvent> request, CancellationToken ct) {
        foreach (var @event in request) await script.RunAsync(new EventCall(nameof(ParcelHistory), @event, services, null, ct));
        return Result.Success();
    }
}
