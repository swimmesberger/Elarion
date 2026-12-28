using System.Security.Cryptography;
using System.Text;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Webhooks;
using Elarion.AmbientTenant;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.WebhookReceivers.AspNetCore;

/// <summary>What became of a webhook that was checked.</summary>
internal enum WebhookIntakeResult {
    /// <summary>It waits in the queue of its receiver.</summary>
    Stored,

    /// <summary>It was stored before.</summary>
    Repeated,

    /// <summary>Another call with its id is not done.</summary>
    Busy
}

/// <summary>
/// Stores a webhook that was checked: the memory of its id and the message of its receiver, in one transaction (spec 0160, FR-011). It calls
/// no handler.
/// </summary>
internal sealed class WebhookIntake(IServiceScopeFactory scopes) {
    private const string Operation = "webhooks.receive";

    // What the idempotency store takes.
    private const int MaxOwner = 128;
    private const int MaxKey = 256;

    public async Task<WebhookIntakeResult> StoreAsync(WebhookReceiverDescriptor receiver, ReceivedWebhook webhook, string? tenantId, CancellationToken ct) {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (tenantId is not null && services.GetService<ITenantContext>() is null)
            throw new InvalidOperationException("The sources of webhooks answered a tenant, and this host has no tenants.");
        using var tenant = TenantLabel.Enter(services, tenantId);

        var ids = services.GetRequiredService<IIdempotencyStore>();
        var key = new IdempotencyStoreKey(Operation, IdempotencyScope.Global,
            Fit(webhook.Account is null ? receiver.Name : $"{receiver.Name}/{webhook.Account}", MaxOwner), Fit(webhook.Id, MaxKey));
        await using var work = await services.GetRequiredService<IUnitOfWork>()
            .BeginAsync(new UnitOfWorkOptions { LockTimeout = WebhookTimes.WaitForOther }, ct).ConfigureAwait(false);
        // A sender that repeats an id with another body repeats it, so there is no fingerprint.
        var begun = await ids.TryBeginAsync(key, "", IdempotencyConflictBehavior.WaitThenReplay, ct).ConfigureAwait(false);
        if (begun.Status != IdempotencyBeginStatus.Began) {
            await work.RollbackAsync(ct).ConfigureAwait(false);
            return begun.Status == IdempotencyBeginStatus.Replay ? WebhookIntakeResult.Repeated : WebhookIntakeResult.Busy;
        }

        await receiver.EnqueueAsync(services, webhook, ct).ConfigureAwait(false);
        await ids.CompleteAsync(key, "", false, webhook.SentAt is null ? WebhookTimes.RememberedWithoutTime : WebhookTimes.Remembered, ct)
            .ConfigureAwait(false);
        await work.CommitAsync(ct).ConfigureAwait(false);
        return WebhookIntakeResult.Stored;
    }

    private static string Fit(string text, int length) {
        return text.Length <= length ? text : "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
