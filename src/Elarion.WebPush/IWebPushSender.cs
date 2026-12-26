using System.Collections.Concurrent;
using Elarion.Abstractions.Identity;

namespace Elarion.WebPush;

/// <summary>
/// Delivers a <see cref="WebPushMessage"/> to every browser a user subscribed, whether or not the app is open.
/// Subscriptions the push service reports gone (404/410), or whose keys are malformed, are deleted as part of
/// the send; transient failures leave them in place. It sends at once and tries nothing again. A notification that must
/// not be lost, or that belongs to a change in the database, goes through <see cref="IWebPushQueue"/>.
/// </summary>
public interface IWebPushSender {
    /// <summary>Sends to every subscription owned by any of <paramref name="userIds"/>.</summary>
    /// <param name="userIds">The recipients.</param>
    /// <param name="message">The notification.</param>
    /// <param name="cancellationToken">Cancels the fan-out.</param>
    /// <returns>How many subscriptions were attempted, delivered, removed, and failed.</returns>
    /// <exception cref="ArgumentException">The serialized message is larger than one push message can carry.</exception>
    ValueTask<WebPushResult> SendToUsersAsync(IReadOnlyCollection<string> userIds, WebPushMessage message,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends to one subscription and answers what the push service did. A subscription that can never be delivered to is
    /// deleted, as by the other sends.
    /// </summary>
    /// <param name="subscription">The device, as <see cref="IPushSubscriptionStore"/> answers it.</param>
    /// <param name="message">The notification.</param>
    /// <param name="cancellationToken">Cancels the send.</param>
    /// <exception cref="ArgumentException">The serialized message is larger than one push message can carry.</exception>
    ValueTask<WebPushDelivery> SendToSubscriptionAsync(PushSubscription subscription, WebPushMessage message,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends to the current user's subscriptions (<see cref="ICurrentUser"/>) — a "send a test notification"
    /// button. Sends nothing (<see cref="WebPushResult.Empty"/>) when no user is authenticated.
    /// </summary>
    /// <param name="message">The notification.</param>
    /// <param name="cancellationToken">Cancels the fan-out.</param>
    ValueTask<WebPushResult> SendToCurrentUserAsync(WebPushMessage message,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The default <see cref="IWebPushSender"/>: a bounded-concurrency fan-out over the subscription store. The store
/// is only ever called sequentially — it may run on the caller's SQL session, inside its unit of work.
/// </summary>
internal sealed class WebPushSender(
    IPushSubscriptionStore store,
    WebPushClient client,
    WebPushOptions options,
    ICurrentUser? currentUser = null) : IWebPushSender {
    public async ValueTask<WebPushResult> SendToUsersAsync(IReadOnlyCollection<string> userIds,
        WebPushMessage message, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(userIds);
        ArgumentNullException.ThrowIfNull(message);
        // Serialize (and size-check) before touching the store, so an oversized message fails for every caller.
        var payload = message.ToPayload();
        if (userIds.Count == 0) return WebPushResult.Empty;

        var subscriptions = await store.ListByUsersAsync(userIds, cancellationToken).ConfigureAwait(false);
        if (subscriptions.Count == 0) return WebPushResult.Empty;

        int delivered = 0, failed = 0;
        var dead = new ConcurrentQueue<string>();
        await Parallel.ForEachAsync(
                subscriptions,
                new ParallelOptions {
                    MaxDegreeOfParallelism = options.MaxConcurrentSends, CancellationToken = cancellationToken
                },
                async (subscription, ct) => {
                    switch ((await client.SendAsync(subscription, payload, message, ct).ConfigureAwait(false)).Outcome) {
                        case WebPushDeliveryOutcome.Delivered:
                            Interlocked.Increment(ref delivered);
                            break;
                        case WebPushDeliveryOutcome.Removed:
                            dead.Enqueue(subscription.Endpoint);
                            break;
                        default:
                            Interlocked.Increment(ref failed);
                            break;
                    }
                })
            .ConfigureAwait(false);

        // Only the HTTP calls run in parallel. The store may sit on the caller's SQL session, whose connection runs
        // one operation at a time, so the cleanup follows the fan-out, one removal after another. By endpoint
        // regardless of owner: a dead endpoint is dead for whoever holds it now.
        var removed = 0;
        foreach (var endpoint in dead) {
            if (await store.RemoveAsync(endpoint, cancellationToken: cancellationToken).ConfigureAwait(false))
                removed++;
        }

        return new WebPushResult {
            Attempted = subscriptions.Count, Delivered = delivered, Removed = removed, Failed = failed
        };
    }

    public async ValueTask<WebPushDelivery> SendToSubscriptionAsync(PushSubscription subscription, WebPushMessage message,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(message);
        var delivery = await client.SendAsync(subscription, message.ToPayload(), message, cancellationToken).ConfigureAwait(false);
        if (delivery.Outcome == WebPushDeliveryOutcome.Removed)
            await store.RemoveAsync(subscription.Endpoint, cancellationToken: cancellationToken).ConfigureAwait(false);
        return delivery;
    }

    public ValueTask<WebPushResult> SendToCurrentUserAsync(WebPushMessage message,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(message);
        if (currentUser is not { IsAuthenticated: true, UserId: { Length: > 0 } userId })
            return ValueTask.FromResult(WebPushResult.Empty);
        return SendToUsersAsync([userId], message, cancellationToken);
    }
}
