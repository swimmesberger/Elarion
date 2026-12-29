namespace Elarion.Webhooks;

/// <summary>The error codes of the module Webhooks.</summary>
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

    /// <summary>The caller does not meet the requirements of an event type the endpoint has or would get.</summary>
    public const string EventTypeForbidden = "webhooks.event_type_forbidden";

    /// <summary>The application does not send an event type of the endpoint any more, or the endpoint does not get it any more.</summary>
    public const string EventTypeGone = "webhooks.event_type_gone";

    /// <summary>The endpoint is off, so a replay would only be skipped again.</summary>
    public const string EndpointOff = "webhooks.endpoint_off";

    /// <summary>No endpoint has the id, or, called in a tenant, it is another one's.</summary>
    public const string EndpointNotFound = "webhooks.endpoint_not_found";

    /// <summary>No delivery has the id, or, called in a tenant, it is another one's.</summary>
    public const string DeliveryNotFound = "webhooks.delivery_not_found";

    /// <summary>A cursor that the list did not answer.</summary>
    public const string MalformedCursor = "webhooks.malformed_cursor";

    /// <summary>
    /// The host has tenants, the call is in none, and the caller does not hold <see cref="Operations.WebhooksModule.AllTenants"/>, with
    /// which a person reaches the webhooks of every tenant. Under a store per tenant also with it: the application's own store has none.
    /// </summary>
    public const string TenantRequired = "webhooks.tenant_required";
}
