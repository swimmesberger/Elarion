namespace Elarion.WebPush;

/// <summary>
/// Sends a <see cref="WebPushMessage"/> durably, one message of a queue for each device (spec 0123): it is stored in the
/// caller's transaction, so nothing is sent for a change that is rolled back, and a device whose push service fails is
/// tried again alone. Use <see cref="IWebPushSender"/> to send at once and learn the outcome.
/// </summary>
/// <remarks>
/// <c>AddElarionSqlWebPush()</c> (Elarion.WebPush.Sql) registers the durable queue. <c>AddElarionWebPush()</c> alone, with its
/// in-memory stores, sends within the call and tries nothing again.
/// </remarks>
/// <example>
/// <code>
/// await push.EnqueueToUsersAsync(operators, new WebPushMessage {
///     Title = "Deploy failed",
///     Body = "api@4f2c1e failed its health check.",
///     Tag = "deploy-4f2c1e",
/// }, ct);
/// </code>
/// </example>
public interface IWebPushQueue {
    /// <summary>
    /// Enqueues the notification for every subscription owned by any of <paramref name="userIds"/>. A device subscribed
    /// later does not get it, and neither does one that changes its owner before it is sent.
    /// </summary>
    /// <param name="userIds">The recipients.</param>
    /// <param name="message">
    /// The notification. Once its time to live (<see cref="WebPushMessage.TimeToLive"/>) has passed, it is not tried again.
    /// </param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>How many devices it is for.</returns>
    /// <exception cref="ArgumentException">The serialized message is larger than one push message can carry.</exception>
    ValueTask<int> EnqueueToUsersAsync(IReadOnlyCollection<string> userIds, WebPushMessage message,
        CancellationToken cancellationToken = default);
}

/// <summary>The <see cref="IWebPushQueue"/> of a host without a durable store: it sends at once.</summary>
internal sealed class DirectWebPushQueue(IWebPushSender sender) : IWebPushQueue {
    public async ValueTask<int> EnqueueToUsersAsync(IReadOnlyCollection<string> userIds, WebPushMessage message,
        CancellationToken cancellationToken = default) {
        return (await sender.SendToUsersAsync(userIds, message, cancellationToken).ConfigureAwait(false)).Attempted;
    }
}
