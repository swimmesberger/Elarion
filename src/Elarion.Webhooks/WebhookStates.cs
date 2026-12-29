using System.Text.Json.Serialization;
using Elarion.Webhooks.GuardedHttp;

namespace Elarion.Webhooks;

/// <summary>Whether an endpoint gets its events.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WebhookEndpointState>))]
public enum WebhookEndpointState {
    /// <summary>It gets every event it chose.</summary>
    Enabled,

    /// <summary>It gets nothing; its events are recorded as <see cref="WebhookDeliveryState.Skipped"/>.</summary>
    Disabled
}

/// <summary>What became of an event at one endpoint.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WebhookDeliveryState>))]
public enum WebhookDeliveryState {
    /// <summary>It is sent now, or again later.</summary>
    Waiting,

    /// <summary>The server of the endpoint answered <c>2xx</c>, once at least. That stays true whatever became of a later replay.</summary>
    Delivered,

    /// <summary>No attempt succeeded.</summary>
    Failed,

    /// <summary>It was not sent, because the endpoint was off or had given up the event type, or the event's module was.</summary>
    Skipped
}

/// <summary>Why a call got no answer. What the server answered beyond its status is not kept (spec 0159, FR-030).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WebhookProblem>))]
public enum WebhookProblem {
    /// <summary>The name of the URL has no address, or one that is not public. Both are the same here; the log of the host tells them apart.</summary>
    Address,

    /// <summary>There was no connection, or it ended before an answer.</summary>
    Connection,

    /// <summary>There was no trusted certificate for the name.</summary>
    Certificate,

    /// <summary>There was no answer within 15 seconds.</summary>
    Time
}

internal static class WebhookProblems {
    /// <summary>What a user learns of a call without an answer.</summary>
    public static WebhookProblem? Of(GuardedAnswer answer) {
        return answer.Problem switch {
            null => null,
            GuardedCallProblem.Address => WebhookProblem.Address,
            GuardedCallProblem.Certificate => WebhookProblem.Certificate,
            GuardedCallProblem.Time => WebhookProblem.Time,
            _ => WebhookProblem.Connection
        };
    }
}
