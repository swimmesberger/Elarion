using Elarion.Abstractions.Queues;

namespace Elarion.Agents.Independent;

/// <summary>The message that makes a task go on: one that waits per task, with the task's id as its key.</summary>
internal sealed class AgentTaskMessages(IQueueStore queue) {
    /// <summary>The queue of the tasks, which has places of its own, so they take none from other messages.</summary>
    public const string Queue = "agents";

    /// <summary>The name of the messages.</summary>
    public const string Name = "elarion.agents.task";

    /// <summary>Makes the task go on at <paramref name="dueAt"/>, or earlier when its waiting message is due before.</summary>
    public async ValueTask SendAsync(Guid taskId, DateTimeOffset dueAt, CancellationToken ct) {
        await queue.EnqueueAsync(new StoredMessage {
            Id = Guid.CreateVersion7(), Name = Name, Key = taskId.ToString("D"), Body = "{}", DueAt = dueAt,
            OneWaiting = OneWaiting.Keep
        }, ct).ConfigureAwait(false);
    }
}
