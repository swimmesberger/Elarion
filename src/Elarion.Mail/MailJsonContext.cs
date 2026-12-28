using System.Text.Json.Serialization;
using Elarion.Abstractions.Mail;

namespace Elarion.Mail;

/// <summary>
/// The JSON contract of the event. A module's generated metadata has the events the module declares, not those of a package it
/// consumes, and a durable event bus writes both as JSON, under Native AOT too.
/// </summary>
[JsonSerializable(typeof(MailUndelivered))]
internal sealed partial class MailEventsJsonContext : JsonSerializerContext;

/// <summary>The JSON of the package's own stored values, whatever the host's options say.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(MailContent))]
internal sealed partial class MailStoredJson : JsonSerializerContext;
