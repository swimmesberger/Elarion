namespace Elarion.WebPush;

/// <summary>
/// The stable codes of the <c>AppError</c>s of Web Push. <see cref="SubscriptionInvalid"/> is what
/// <see cref="WebPushSubscriptionService"/> returns, so a client branches on the code instead of the English message:
/// declare it with <c>[ProducesError]</c> on a handler that forwards it. The others are the last error of an enqueued
/// notification (<see cref="IWebPushQueue"/>), which an operator sees.
/// </summary>
public static class WebPushErrorCodes {
    /// <summary>
    /// The subscription cannot be kept: its endpoint is missing, too long, not an absolute https URL or not on an
    /// allowed push service, its keys are missing or not valid, or the store refused it; a validation error. One code
    /// for all of them, so nothing tells a caller that an endpoint belongs to someone else.
    /// </summary>
    public const string SubscriptionInvalid = "web_push.subscription_invalid";

    /// <summary>The push service refused an enqueued notification for a reason another attempt does not heal.</summary>
    public const string Refused = "web_push.refused";

    /// <summary>The push service was not reached or had an error of its own; the notification is tried again.</summary>
    public const string Failed = "web_push.failed";
}
