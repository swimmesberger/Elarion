using System.Collections.Concurrent;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;

namespace Elarion.Tests.Queues;

/// <summary>The queues of the slice's tests (ADR-0268), registered as an application's module is.</summary>
[AppModule("QueueTests")]
public static partial class QueueTestsModule;

/// <summary>One call of a consumer: the numbers of its messages, what the context said, and its scope.</summary>
public sealed record QueueCall(string Consumer, string Tag, IReadOnlyList<int> Numbers, IReadOnlyList<Guid> Ids, int Attempt,
    IServiceProvider Services, Action<int, AppError>? Fail, CancellationToken Token);

/// <summary>What the consumers do: record the call, then what the test says.</summary>
public sealed class QueueScript {
    private readonly ConcurrentQueue<QueueCall> _calls = new();

    public Func<QueueCall, Task<Result>> Behavior { get; set; } = static _ => Task.FromResult(Result.Success());

    public IReadOnlyList<QueueCall> Calls => [.. _calls];

    internal async ValueTask<Result> RunAsync(QueueCall call) {
        _calls.Enqueue(call);
        return await Behavior(call);
    }
}

[Queue("tests.single", Aliases = ["tests.single-before"])]
public sealed record SingleMessage(string Tag, int Number);

[ConsumeQueue(MaxAttempts = 3)]
public sealed class SingleConsumer(QueueScript script, IMessageContext message, IServiceProvider services) : IHandler<SingleMessage> {
    public ValueTask<Result> HandleAsync(SingleMessage m, CancellationToken ct) {
        return script.RunAsync(new QueueCall("single", m.Tag, [m.Number], [message.Id], message.Attempt, services, null, ct));
    }
}

[Queue("tests.outside")]
public sealed record OutsideMessage(string Tag, int Number);

/// <summary>Its effect lies in another system, so it has no transaction.</summary>
[NoTransaction]
public sealed class OutsideConsumer(QueueScript script, IMessageContext message, IServiceProvider services) : IHandler<OutsideMessage> {
    public ValueTask<Result> HandleAsync(OutsideMessage m, CancellationToken ct) {
        return script.RunAsync(new QueueCall("outside", m.Tag, [m.Number], [message.Id], message.Attempt, services, null, ct));
    }
}

[Queue("tests.batch")]
public sealed record BatchMessage(string Tag, int Number);

[ConsumeQueue(BatchSize = 64, MaxAttempts = 3)]
public sealed class BatchConsumer(QueueScript script, IMessageContext message, IServiceProvider services) : IHandler<Batch<BatchMessage>> {
    public ValueTask<Result> HandleAsync(Batch<BatchMessage> batch, CancellationToken ct) {
        return script.RunAsync(new QueueCall("batch", batch[0].Tag, [.. batch.Select(m => m.Number)],
            [.. Enumerable.Range(0, batch.Count).Select(batch.IdOf)], message.Attempt, services, batch.Fail, ct));
    }
}

[Queue("tests.keyed", Key = nameof(Key))]
public sealed record KeyedMessage(string Tag, int Number, Guid Key);

public sealed class KeyedConsumer(QueueScript script, IMessageContext message, IServiceProvider services) : IHandler<KeyedMessage> {
    public ValueTask<Result> HandleAsync(KeyedMessage m, CancellationToken ct) {
        return script.RunAsync(new QueueCall("keyed", m.Tag, [m.Number], [message.Id], message.Attempt, services, null, ct));
    }
}

[Queue("tests.keyed-batch", Key = nameof(Key))]
public sealed record KeyedBatchMessage(string Tag, int Number, int Key);

public sealed class KeyedBatchConsumer(QueueScript script, IServiceProvider services) : IHandler<Batch<KeyedBatchMessage>> {
    public ValueTask<Result> HandleAsync(Batch<KeyedBatchMessage> batch, CancellationToken ct) {
        return script.RunAsync(new QueueCall("keyed-batch", string.Join(',', batch.Select(m => m.Key)), [.. batch.Select(m => m.Number)], [], 0,
            services, batch.Fail, ct));
    }
}

[Queue("tests.ordered", Key = nameof(Key), InOrder = true)]
public sealed record OrderedMessage(string Key, int Number);

[ConsumeQueue(MaxAttempts = 2)]
public sealed class OrderedConsumer(QueueScript script, IMessageContext message, IServiceProvider services) : IHandler<OrderedMessage> {
    public ValueTask<Result> HandleAsync(OrderedMessage m, CancellationToken ct) {
        return script.RunAsync(new QueueCall("ordered", m.Key, [m.Number], [message.Id], message.Attempt, services, null, ct));
    }
}

[Queue("tests.goes-on", Key = nameof(Key), InOrder = true, ContinueAfterFailure = true)]
public sealed record GoesOnMessage(string Key, int Number);

public sealed class GoesOnConsumer(QueueScript script, IMessageContext message, IServiceProvider services) : IHandler<GoesOnMessage> {
    public ValueTask<Result> HandleAsync(GoesOnMessage m, CancellationToken ct) {
        return script.RunAsync(new QueueCall("goes-on", m.Key, [m.Number], [message.Id], message.Attempt, services, null, ct));
    }
}

[Queue("tests.keep", Aliases = ["tests.keep-before"], Key = nameof(Key), OneWaiting = OneWaiting.Keep)]
public sealed record KeepMessage(string Key, int Number);

public sealed class KeepConsumer(QueueScript script, IMessageContext message, IServiceProvider services) : IHandler<KeepMessage> {
    public ValueTask<Result> HandleAsync(KeepMessage m, CancellationToken ct) {
        return script.RunAsync(new QueueCall("keep", m.Key, [m.Number], [message.Id], message.Attempt, services, null, ct));
    }
}

[Queue("tests.replace", Key = nameof(Key), OneWaiting = OneWaiting.Replace)]
public sealed record ReplaceMessage(string Key, int Number);

public sealed class ReplaceConsumer(QueueScript script, IMessageContext message, IServiceProvider services) : IHandler<ReplaceMessage> {
    public ValueTask<Result> HandleAsync(ReplaceMessage m, CancellationToken ct) {
        return script.RunAsync(new QueueCall("replace", m.Key, [m.Number], [message.Id], message.Attempt, services, null, ct));
    }
}

/// <summary>An ordinary job, which knows nothing of the queue below it.</summary>
[Job("queueTests.settle")]
public sealed class SettleInvoice(QueueScript script, IJobContext job, IServiceProvider services) : IHandler<SettleInvoice.Command> {
    public sealed record Command(string Tag, int Number) : ICommand;

    public ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        return script.RunAsync(new QueueCall("job", command.Tag, [command.Number], [job.Id], job.Attempt, services, null, ct));
    }
}

/// <summary>A job whose effect lies in another system.</summary>
[Job("queueTests.notify")]
[NoTransaction]
public sealed class NotifyClient(QueueScript script, IJobContext job, IServiceProvider services) : IHandler<NotifyClient.Command> {
    public sealed record Command(string Tag, int Number) : ICommand;

    public ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        return script.RunAsync(new QueueCall("notify", command.Tag, [command.Number], [job.Id], job.Attempt, services, null, ct));
    }
}
