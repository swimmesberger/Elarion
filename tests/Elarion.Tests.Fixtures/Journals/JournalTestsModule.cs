using System.Collections.Concurrent;
using Elarion.Abstractions;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;

namespace Elarion.Tests.Journals;

/// <summary>The journals of the tests of spec 0113, registered as an application's module is.</summary>
[AppModule("JournalTests")]
public static partial class JournalTestsModule;

/// <summary>One call of a consumer: the numbers of its entries, what the context said, and its scope.</summary>
public sealed record JournalCall(string Consumer, IReadOnlyList<string> Keys, IReadOnlyList<int> Numbers, IReadOnlyList<Guid> Ids, int Attempt,
    IServiceProvider Services, Action<int, AppError>? Fail, CancellationToken Token);

/// <summary>What the consumers do: record the call, then what the test says.</summary>
public sealed class JournalScript {
    private readonly ConcurrentQueue<JournalCall> _calls = new();

    public Func<JournalCall, Task<Result>> Behavior { get; set; } = static _ => Task.FromResult(Result.Success());

    public IReadOnlyList<JournalCall> Calls => [.. _calls];

    internal async ValueTask<Result> RunAsync(JournalCall call) {
        _calls.Enqueue(call);
        return await Behavior(call);
    }
}

[Journal("orders", Key = nameof(Order), KeepDays = 10)]
public abstract record OrderEntry(string Order, int Number);

[JournalEntry("placed")]
public sealed record OrderPlaced(string Order, int Number, decimal Total) : OrderEntry(Order, Number);

[JournalEntry("paid", Aliases = ["paid-before"])]
public sealed record OrderPaid(string Order, int Number) : OrderEntry(Order, Number);

[ConsumeJournal("order-state", Start = JournalStart.Beginning, BatchSize = 8)]
public sealed class OrderState(JournalScript script, IMessageContext message, IServiceProvider services) : IHandler<Batch<OrderEntry>> {
    public ValueTask<Result> HandleAsync(Batch<OrderEntry> batch, CancellationToken ct) {
        return script.RunAsync(new JournalCall("order-state", [.. batch.Select(static entry => entry.Order)], [.. batch.Select(static entry => entry.Number)],
            [.. Enumerable.Range(0, batch.Count).Select(batch.IdOf)], message.Attempt, services, batch.Fail, ct));
    }
}

[ConsumeJournal("order-paid", MaxAttempts = 3)]
public sealed class OrderPaidMail(JournalScript script, IMessageContext message, IServiceProvider services) : IHandler<OrderPaid> {
    public ValueTask<Result> HandleAsync(OrderPaid entry, CancellationToken ct) {
        return script.RunAsync(new JournalCall("order-paid", [entry.Order], [entry.Number], [message.Id], message.Attempt, services, null, ct));
    }
}

public sealed record OrderUpdate(int Paid);

/// <summary>Follows what was paid of one order.</summary>
[Operation("journal-tests.watch-order")]
public sealed class WatchOrder(IJournalReader<OrderEntry> orders) : IStreamHandler<WatchOrder.Query, JournalItem<OrderUpdate>> {
    public sealed record Query(string Order, long? After) : IQuery;

    public ValueTask<Result<IAsyncEnumerable<JournalItem<OrderUpdate>>>> HandleAsync(Query query, CancellationToken ct) {
        return orders.ReadAsync(new JournalReadOptions { Key = query.Order, After = query.After },
            static entry => entry is OrderPaid paid ? new OrderUpdate(paid.Number) : null, ct);
    }
}

/// <summary>A journal of one type, which is its own entry, without a key.</summary>
[Journal("notes")]
public sealed record NoteEntry(string Text, int Number);

/// <summary>Its effect lies in another system, so it has no transaction.</summary>
[NoTransaction, ConsumeJournal("note-outside")]
public sealed class NoteOutside(JournalScript script, IMessageContext message, IServiceProvider services) : IHandler<NoteEntry> {
    public ValueTask<Result> HandleAsync(NoteEntry entry, CancellationToken ct) {
        return script.RunAsync(new JournalCall("note-outside", [entry.Text], [entry.Number], [message.Id], message.Attempt, services, null, ct));
    }
}

/// <summary>A second reader of the same type.</summary>
[ConsumeJournal("note-copy")]
public sealed class NoteCopy(JournalScript script, IMessageContext message, IServiceProvider services) : IHandler<NoteEntry> {
    public ValueTask<Result> HandleAsync(NoteEntry entry, CancellationToken ct) {
        return script.RunAsync(new JournalCall("note-copy", [entry.Text], [entry.Number], [message.Id], message.Attempt, services, null, ct));
    }
}
