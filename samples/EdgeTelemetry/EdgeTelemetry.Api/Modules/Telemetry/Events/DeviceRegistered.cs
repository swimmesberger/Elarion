using Elarion.Abstractions.Messaging;

namespace EdgeTelemetry.Api.Modules.Telemetry.Events;

/// <summary>
/// Announced when a device is registered. The <see cref="IIntegrationEvent"/> marker binds it to the after-commit plane:
/// <c>RegisterDevice</c> publishes it inside its transaction, and the durable bus delivers it once the device row has
/// committed — on the SQL session, with no EF Core in the host (ADR-0232).
/// </summary>
public sealed record DeviceRegistered(string DeviceId, string Name) : IIntegrationEvent;
