namespace Elarion.Webhooks;

/// <summary>The error codes of the endpoints of outgoing webhooks.</summary>
public static class WebhookErrorCodes {
    /// <summary>The URL has not the form of one that is called: <c>https</c>, a name, an allowed port.</summary>
    public const string InvalidUrl = "webhooks.invalid_url";

    /// <summary>The name of the URL has no address, or one that is not public. Which of the two it is, only the log of the host says.</summary>
    public const string Address = "webhooks.address";

    /// <summary>The description is empty or too long.</summary>
    public const string InvalidDescription = "webhooks.invalid_description";

    /// <summary>There is no event type of this name, or none was chosen.</summary>
    public const string InvalidEventType = "webhooks.invalid_event_type";

    /// <summary>There are as many endpoints as the host allows.</summary>
    public const string TooManyEndpoints = "webhooks.too_many_endpoints";

    /// <summary>Somebody else changed the endpoint at the same time.</summary>
    public const string Changed = "concurrency.webhook_endpoint";
}
