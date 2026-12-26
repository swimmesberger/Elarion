using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Serialization;
using Elarion.AmbientTenant;
using Elarion.Sql;
using Elarion.Sql.Stores;

namespace Elarion.Jobs;

/// <summary>
/// The <see cref="IIntegrationEventBus"/> of a host with the job store (spec 0104, ADR-0232): a publish writes one job per
/// consumer on the scope's SQL session, so the deliveries commit or roll back with the publisher's work, and the job
/// workers run them after the commit.
/// </summary>
/// <remarks>
/// All jobs of a publish are written in one statement and share the event's JSON and its message id. An event no composed
/// module consumes writes nothing: a packaged module announces its events whether or not the application reacts to them
/// (ADR-0195). The jobs carry the tenant of the publish and run in it.
/// </remarks>
internal sealed class JobIntegrationEventBus(EventJobs events, SqlJobs jobs, TimeProvider time, IServiceProvider services) : IJobEventBus {
    /// <inheritdoc />
    public async ValueTask PublishAsync<TEvent>(TEvent @event, CancellationToken ct = default)
        where TEvent : IIntegrationEvent {
        ArgumentNullException.ThrowIfNull(@event);
        EventTelemetry.RecordPublish(typeof(TEvent).Name, EventPlane.Integration);
        var consumers = events.ConsumersOf(typeof(TEvent));
        if (consumers.Length == 0) return;

        var now = time.GetUtcNow();
        var delivery = new EventDelivery(@event, Guid.CreateVersion7(), Guid.CreateVersion7());
        // The first record is made as every enqueue's; the others differ from it in what names their consumer.
        var first = jobs.NewRow(consumers[0].Job, delivery, now, SqlJobs.UserOf(services), TenantLabel.Read(services)) with {
            Role = RoleOf(consumers[0], @event)
        };
        var rows = new JobRow[consumers.Length];
        rows[0] = first;
        for (var index = 1; index < rows.Length; index++)
            rows[index] = first with {
                Id = Guid.CreateVersion7(), Name = consumers[index].Job.Name, Role = RoleOf(consumers[index], @event)
            };

        await using var store = JobStores.Open(services, ownStore: false, consumers[0].Job);
        await using var unit = await store.BeginAsync(ct).ConfigureAwait(false);
        await store.Queue.EnqueueManyAsync([.. rows.Select((row, index) => JobMessages.Of(consumers[index].Job, row, now))], ct)
            .ConfigureAwait(false);
        await store.Session.ExecuteAsync(store.Tables.Insert(rows), ct).ConfigureAwait(false);
        foreach (var row in rows) store.Changed(JobChange.Waiting(row, store.Key));
        await unit.CommitAsync(ct).ConfigureAwait(false);
    }

    private string? RoleOf(EventConsumerJob consumer, object @event) {
        var role = consumer.Subscription.ResolveDeliveryRole?.Invoke(services, @event);
        if (role is not null && (string.IsNullOrWhiteSpace(role) || role.Length > SqlJobs.MaxRoleLength))
            throw new InvalidOperationException(
                $"The consumer '{consumer.Job.HandlerType.FullName}' names a role that cannot be one: a role is the name of a "
                + $"role lease, not blank and at most {SqlJobs.MaxRoleLength} characters long.");

        return role;
    }
}
