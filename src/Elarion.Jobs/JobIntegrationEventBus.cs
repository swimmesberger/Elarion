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
internal sealed class JobIntegrationEventBus(
    EventJobs events,
    ISqlSession session,
    ISqlDatabase database,
    IElarionJsonSerialization json,
    TimeProvider time,
    IServiceProvider services) : IJobEventBus {
    /// <inheritdoc />
    public async ValueTask PublishAsync<TEvent>(TEvent @event, CancellationToken ct = default)
        where TEvent : IIntegrationEvent {
        ArgumentNullException.ThrowIfNull(@event);

        EventTelemetry.RecordPublish(typeof(TEvent).Name, EventPlane.Integration);
        var consumers = events.ConsumersOf(typeof(TEvent));
        if (consumers.Length == 0) return;

        var now = time.GetUtcNow();
        var delivery = new EventDelivery(@event, Guid.CreateVersion7(), Guid.CreateVersion7());
        // The first row is made as every enqueue's; the others differ from it in what names their consumer.
        var first = SqlJobs.NewRow(consumers[0].Job, delivery, json.Options, now, now,
            services.GetService(typeof(ICurrentUser)) is ICurrentUser { IsAuthenticated: true } user ? user.UserId : null,
            TenantLabel.Read(services), role: RoleOf(consumers[0], @event));
        var rows = new JobRow[consumers.Length];
        rows[0] = first;
        for (var index = 1; index < rows.Length; index++)
            rows[index] = first with {
                Id = Guid.CreateVersion7(), Name = consumers[index].Job.Name, Role = RoleOf(consumers[index], @event)
            };

        await using var store = JobStores.Open(services, session, database, ownStore: false, consumers[0].Job);
        if (rows.Length == 1)
            await store.Tables.InsertAsync(store.Session, first, ct).ConfigureAwait(false);
        else
            await store.Session.ExecuteAsync(store.Tables.Insert(rows), ct).ConfigureAwait(false);

        // One wake-up for the publish, and one for each further role, which another node may hold.
        foreach (var role in rows.Select(static row => row.Role).Distinct(StringComparer.Ordinal))
            SqlJobs.EnqueuedAfterCommit(store.Session, store.Services, store.Key, EventJobs.Queue, now, role);
        foreach (var row in rows) JobChangeFeed.AfterCommit(store.Session, store.Services, JobChange.Of(row, store.Key));
    }

    private string? RoleOf(EventConsumerJob consumer, object @event) {
        var role = consumer.Subscription.ResolveDeliveryRole?.Invoke(services, @event);
        if (role is not null && (string.IsNullOrWhiteSpace(role) || role.Length > JobRoles.MaxLength))
            throw new InvalidOperationException(
                $"The consumer '{consumer.Job.HandlerType.FullName}' names a role that cannot be one: a role is the name of a "
                + $"role lease, not blank and at most {JobRoles.MaxLength} characters long.");

        return role;
    }
}
