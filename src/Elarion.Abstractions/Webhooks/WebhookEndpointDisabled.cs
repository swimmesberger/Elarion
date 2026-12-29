using System.Text.Json.Serialization;
using Elarion.Abstractions.Messaging;

namespace Elarion.Abstractions.Webhooks;

/// <summary>
/// An endpoint was switched off because its server is gone, not by a person: published once, in the transaction that switches it off, and
/// consumed in the tenant of the endpoint. Nothing more is sent to it until somebody switches it on, so tell its owner.
/// </summary>
/// <example>
/// <code>
/// [ConsumeEvent]
/// public sealed class TellOwnerOfEndpoint(ISqlSession db, IMailer mailer) : IHandler&lt;WebhookEndpointDisabled&gt; { … }
/// </code>
/// </example>
public sealed record WebhookEndpointDisabled : IIntegrationEvent {
    /// <summary>The endpoint.</summary>
    public required Guid EndpointId { get; init; }

    /// <summary>Its URL.</summary>
    public required string Url { get; init; }

    /// <summary>Why.</summary>
    public required WebhookDisabledReason Reason { get; init; }
}

/// <summary>Why an endpoint is off.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WebhookDisabledReason>))]
public enum WebhookDisabledReason {
    /// <summary>A person switched it off.</summary>
    Person,

    /// <summary>Its server answered <c>410 Gone</c>.</summary>
    Gone,

    /// <summary>It failed for five days without a success.</summary>
    Failing
}
