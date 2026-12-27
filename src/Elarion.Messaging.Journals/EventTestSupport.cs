using Elarion.Abstractions.Serialization;
using Elarion.Journals;
using Elarion.Queues;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Messaging.Journals;

/// <summary>The bus's side of the test support (spec 0127, FR-012): the journal's and the queue's, for events alone.</summary>
internal sealed class EventTestSupport(IServiceProvider services, EventCatalog events) : IEventTestSupport {
    /// <inheritdoc />
    public async Task<IReadOnlyList<PublishedEvent>> ListAsync(IServiceProvider scope, Type eventType, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(eventType);
        var stored = events.Of(eventType);
        var options = services.GetRequiredService<IElarionJsonSerialization>().Options;
        var entries = await services.GetRequiredService<IJournalTestSupport>().ListAsync(scope, stored.Journal, ct).ConfigureAwait(false);
        return [
            .. entries.Where(entry => entry.Name == stored.Name || stored.Aliases.Contains(entry.Name))
                .Select(entry => new PublishedEvent(entry.Id, stored.Deserialize(entry.Body, options), entry.AppendedAt))
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DeliveryReport>> DeliverAsync(IServiceScopeFactory scopes, int maxDeliveries, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(scopes);
        var journals = services.GetRequiredService<IJournalTestSupport>();
        var queues = services.GetRequiredService<IQueueTestSupport>();
        string[] consumers = [.. events.Consumers.Select(static consumer => consumer.Subscription.Name)];
        string[] names = [
            .. events.Consumers.SelectMany(static consumer => consumer.Subscription.Aliases.Prepend(consumer.Subscription.Name)).Select(EventDeliveries.NameOf)
        ];
        List<DeliveryReport> reports = [];
        while (true) {
            // A reader that fails sent nothing on: its error is told like one of the consumer.
            var read = await journals.RunAsync(scopes, maxDeliveries, ct, consumers).ConfigureAwait(false);
            reports.AddRange(read.Where(static call => call.Error is not null)
                .Select(static call => new DeliveryReport(call.Consumer, null, call.Attempt, call.Error)));
            var calls = await queues.RunDueAsync(scopes, Math.Max(1, maxDeliveries - reports.Count), ct, names).ConfigureAwait(false);
            if (calls.Count == 0) return reports;

            reports.AddRange(calls.Select(static call => new DeliveryReport(
                call.Name[EventDeliveries.Prefix.Length..], call.Request, call.Attempt, call.Error)));
            if (reports.Count >= maxDeliveries && (await journals.RunAsync(scopes, maxDeliveries, ct, consumers).ConfigureAwait(false)).Count > 0)
                throw new InvalidOperationException(
                    $"After {maxDeliveries} deliveries the consumers still publish events. Does '{reports[^1].Consumer}' publish the event it consumes?");
        }
    }
}
