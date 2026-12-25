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
