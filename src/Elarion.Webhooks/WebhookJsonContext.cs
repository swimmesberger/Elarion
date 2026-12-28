using System.Text.Json.Serialization;
using Elarion.Abstractions.Webhooks;

namespace Elarion.Webhooks;

/// <summary>
/// The JSON contract of the integration event. A module's generated metadata has the events the module declares, not those of a package it
/// consumes, and a durable event bus writes both as JSON, under Native AOT too.
/// </summary>
[JsonSerializable(typeof(WebhookEndpointDisabled))]
internal sealed partial class WebhookEventsJsonContext : JsonSerializerContext;
