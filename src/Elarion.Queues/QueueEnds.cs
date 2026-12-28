using Elarion.Abstractions.Queues;
using Elarion.AmbientTenant;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Queues;

/// <summary>Tells the layer of a message, and the consumer of its dead ones, that it ended, in the transaction of the end.</summary>
internal static class QueueEnds {
    public static async ValueTask TellAsync(IServiceProvider services, QueueCatalog catalog, QueueHandlerDescriptor consumer, MessageEnd end,
        string body, string? tenantId, CancellationToken ct) {
        var dead = end.Outcome is MessageOutcome.Dead or MessageOutcome.WorkerLost or MessageOutcome.Expired
            ? catalog.DeadConsumerOf(consumer) : null;
        if (consumer.EndedAsync is null && dead is null) return;

        using var tenant = TenantLabel.Enter(services, tenantId);
        if (consumer.EndedAsync is { } ended) await ended(services, end, ct).ConfigureAwait(false);
        if (dead is not null)
            await services.GetRequiredService<IQueueStore>()
                .EnqueueAsync(new StoredMessage { Id = Guid.CreateVersion7(), Name = dead.Name, Body = DeadMessageBody.Write(end, body) }, ct)
                .ConfigureAwait(false);
    }
}
