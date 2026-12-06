using Elarion.Abstractions.Messaging;

namespace EdgeTelemetry.Api.Modules.Telemetry.Events;

/// <summary>
/// Announced when a device is registered. The <see cref="IIntegrationEvent"/> marker binds it to the after-commit plane:
/// <c>RegisterDevice</c> publishes it to the outbox inside its transaction, and the outbox worker delivers it once the
/// device row has committed — on the SQL session, with no EF Core in the host (ADR-0145).
/// </summary>
public sealed record DeviceRegistered(string DeviceId, string Name) : IIntegrationEvent;
