using System.Diagnostics;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Webhooks;
using Elarion.AmbientTenant;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Webhooks;

/// <summary>The <see cref="IWebhookPublisher"/>: one event, and one delivery with its message for each endpoint that chose the type.</summary>
internal sealed class WebhookPublisher(
    WebhookCatalog catalog,
    WebhookRecords records,
    IElarionJsonSerialization json,
    ISqlSession session,
    WebhookTestSupport tests,
    IServiceProvider services) : IWebhookPublisher {
    /// <inheritdoc />
    public async ValueTask PublishAsync<TEvent>(TEvent webhookEvent, CancellationToken ct = default) where TEvent : class, IWebhookEvent {
        ArgumentNullException.ThrowIfNull(webhookEvent);
        var clr = webhookEvent.GetType();
        var type = catalog.Find(clr)
                   ?? throw new InvalidOperationException(
                       $"{clr.FullName} is no webhook event of a module that is switched on. Put [WebhookEvent(\"invoice.paid\")] on it, in the "
                       + "namespace of a module.");

        var now = records.Now;
        // Before anybody asks for it: an event that is too large must not fail for the first time when the first customer wants it.
        var body = WebhookBody.Write(type.Name, now, webhookEvent, json.GetTypeInfo(clr));
        var tenant = TenantLabel.Read(services);
        var receivers = await records.FindReceiversAsync(type.Name, tenant, ct).ConfigureAwait(false);
        if (receivers.Count == 0 && !tests.KeepsEveryEvent) return;

        await using var own = session.CurrentTransaction is null
            ? await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false)
            : null;
        await records.AddAsync(new WebhookEventRow {
            Id = Guid.CreateVersion7(), TenantId = tenant, Type = type.Name, Body = body, TraceId = Activity.Current?.TraceId.ToHexString(), CreatedAt = now
        }, receivers, ct).ConfigureAwait(false);
        if (own is not null) await own.CommitAsync(ct).ConfigureAwait(false);
    }
}
