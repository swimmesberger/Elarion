using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;

namespace Elarion.Tests.Queues;

/// <summary>Three queues that share a node's places, for the tests of limits, priorities and weights.</summary>
[Queue("limits.first")]
public sealed record FirstMessage(string Tag, int Number);

[NoTransaction]
public sealed class FirstConsumer(QueueScript script, IMessageContext message, IServiceProvider services) : IHandler<FirstMessage> {
    public ValueTask<Result> HandleAsync(FirstMessage m, CancellationToken ct) {
        return script.RunAsync(new QueueCall("first", m.Tag, [m.Number], [message.Id], message.Attempt, services, null, ct));
    }
}

[Queue("limits.second")]
public sealed record SecondMessage(string Tag, int Number);

[NoTransaction]
public sealed class SecondConsumer(QueueScript script, IMessageContext message, IServiceProvider services) : IHandler<SecondMessage> {
    public ValueTask<Result> HandleAsync(SecondMessage m, CancellationToken ct) {
        return script.RunAsync(new QueueCall("second", m.Tag, [m.Number], [message.Id], message.Attempt, services, null, ct));
    }
}

[Queue("limits.batch")]
public sealed record LimitedBatchMessage(string Tag, int Number);

[ConsumeQueue(BatchSize = 4)]
public sealed class LimitedBatchConsumer(QueueScript script, IServiceProvider services) : IHandler<Batch<LimitedBatchMessage>> {
    public ValueTask<Result> HandleAsync(Batch<LimitedBatchMessage> batch, CancellationToken ct) {
        return script.RunAsync(new QueueCall("limited-batch", batch[0].Tag, [.. batch.Select(m => m.Number)], [], 0, services, batch.Fail, ct));
    }
}

/// <summary>A queue whose dead messages the application handles.</summary>
[Queue("tests.fragile", Aliases = ["tests.fragile-before"])]
public sealed record FragileMessage(string Tag, int Number);

[ConsumeQueue(MaxAttempts = 2)]
public sealed class FragileConsumer(QueueScript script, IMessageContext message, IServiceProvider services) : IHandler<FragileMessage> {
    public ValueTask<Result> HandleAsync(FragileMessage m, CancellationToken ct) {
        return script.RunAsync(new QueueCall("fragile", m.Tag, [m.Number], [message.Id], message.Attempt, services, null, ct));
    }
}

public sealed class FragileFailed(QueueScript script, IMessageContext message, IServiceProvider services) : IHandler<DeadMessage<FragileMessage>> {
    public ValueTask<Result> HandleAsync(DeadMessage<FragileMessage> dead, CancellationToken ct) {
        return script.RunAsync(new QueueCall("failed", $"{dead.Message.Tag}|{dead.Attempts}|{dead.Error.Message}", [dead.Message.Number], [dead.Id],
            message.Attempt, services, null, ct));
    }
}
