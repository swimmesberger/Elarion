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
        // Under each name the receiver has had: a webhook that was taken before a rename, or by a node that still has the former name, is the same one.
        // In one order, so two calls do not wait for each other.
        var keys = receiver.Aliases.Append(receiver.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(name => new IdempotencyStoreKey(Operation, IdempotencyScope.Global,
                Fit(webhook.Account is null ? name : $"{name}/{webhook.Account}", MaxOwner), Fit(webhook.Id, MaxKey))).ToArray();
        var unitOfWork = services.GetRequiredService<IUnitOfWork>();
        var brief = new UnitOfWorkOptions { LockTimeout = WebhookTimes.WaitForOther };
        await using var work = await unitOfWork.BeginAsync(brief, ct).ConfigureAwait(false);
        for (var i = 0; i < keys.Length; i++) {
            // A claim takes the limit of the wait back when it is through, so each one after the first gets its own.
            await using var claim = i == 0 ? null : await unitOfWork.BeginAsync(brief, ct).ConfigureAwait(false);
            // A sender that repeats an id with another body repeats it, so there is no fingerprint.
            var begun = await ids.TryBeginAsync(keys[i], "", IdempotencyConflictBehavior.WaitThenReplay, ct).ConfigureAwait(false);
            // Nothing is committed, so what was claimed until here goes back.
            if (begun.Status != IdempotencyBeginStatus.Began)
                return begun.Status == IdempotencyBeginStatus.Replay ? WebhookIntakeResult.Repeated : WebhookIntakeResult.Busy;

            if (claim is not null) await claim.CommitAsync(ct).ConfigureAwait(false);
        }

        await receiver.EnqueueAsync(services, webhook, ct).ConfigureAwait(false);
        var remembered = webhook.SentAt is null ? WebhookTimes.RememberedWithoutTime : WebhookTimes.Remembered;
        foreach (var key in keys) await ids.CompleteAsync(key, "", false, remembered, ct).ConfigureAwait(false);
        await work.CommitAsync(ct).ConfigureAwait(false);
        return WebhookIntakeResult.Stored;
    }

    private static string Fit(string text, int length) {
        return text.Length <= length ? text : "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
