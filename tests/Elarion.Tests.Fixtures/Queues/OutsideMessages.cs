using Elarion.Abstractions;
using Elarion.Abstractions.Queues;

namespace Elarion.Tests.Queues;

/// <summary>Messages that expire, for a handler of the application (ADR-0291).</summary>
[Queue("tests.expiring", Key = nameof(Key), InOrder = true, Expires = "1m")]
public sealed record ExpiringMessage(string Key, int Number);

[ConsumeQueue(MaxAttempts = 2)]
public sealed class ExpiringConsumer(QueueScript script, IMessageContext message, IServiceProvider services) : IHandler<ExpiringMessage> {
    public ValueTask<Result> HandleAsync(ExpiringMessage m, CancellationToken ct) {
        return script.RunAsync(new QueueCall("expiring", m.Key, [m.Number], [message.Id], message.Attempt, services, null, ct));
    }
}

public sealed class ExpiringDeadConsumer(QueueScript script, IMessageContext message, IServiceProvider services) : IHandler<DeadMessage<ExpiringMessage>> {
    public ValueTask<Result> HandleAsync(DeadMessage<ExpiringMessage> dead, CancellationToken ct) {
        return script.RunAsync(new QueueCall("expiring.dead", dead.Error.Code, [dead.Message.Number], [message.Id], message.Attempt, services, null, ct));
    }
}

/// <summary>Messages of a consumer outside the application: in order, and the one it is tested with most.</summary>
[Queue("tests.labels", Aliases = ["tests.labels-before"], Key = nameof(Printer), InOrder = true)]
[ConsumedOutside(MaxAttempts = 3)]
public sealed record LabelMessage(string Printer, int Number);

public sealed class LabelDeadConsumer(QueueScript script, IMessageContext message, IServiceProvider services) : IHandler<DeadMessage<LabelMessage>> {
    public ValueTask<Result> HandleAsync(DeadMessage<LabelMessage> dead, CancellationToken ct) {
        return script.RunAsync(new QueueCall("labels.dead", dead.Error.Code, [dead.Message.Number], [message.Id], message.Attempt, services, null, ct));
    }
}

/// <summary>Several can run at once, and one must not be done twice.</summary>
[Queue("tests.builds", Expires = "1h")]
[ConsumedOutside(RunsAgainWhenLost = false)]
public sealed record BuildMessage(string Tag, int Number);

/// <summary>One of a key at a time, without an order.</summary>
[Queue("tests.scans", Key = nameof(Scanner))]
[ConsumedOutside]
public sealed record ScanMessage(int Scanner, int Number);

/// <summary>One waits per key: the newest.</summary>
[Queue("tests.syncs", Key = nameof(Site), OneWaiting = OneWaiting.Replace, Expires = "10m")]
[ConsumedOutside(MaxAttempts = 3)]
public sealed record SyncMessage(string Site, int Number);
