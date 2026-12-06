using Elarion.Abstractions;
using Elarion.Abstractions.Messaging;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry.Events;

/// <summary>
/// An integration-event consumer whose request <em>is</em> the event: it queues a newly registered device for
/// provisioning. It runs on a fresh scope after the registration commits, so a failure here never undoes the
/// registration. Delivery is at-least-once; the inbox (the PostgreSQL idempotency store) absorbs a redelivery, and the
/// insert ignores a row that is already there.
/// </summary>
[ConsumeEvent]
public sealed class ProvisionDevice(ISqlSession db, TimeProvider time) : IHandler<DeviceRegistered> {
    public async ValueTask<Result> HandleAsync(DeviceRegistered e, CancellationToken ct) {
        var queuedAt = time.GetUtcNow();
        await db.ExecuteAsync(
            $"""
             INSERT INTO device_provisioning (device_id, name, queued_at)
             VALUES ({e.DeviceId}, {e.Name}, {queuedAt})
             ON CONFLICT (device_id) DO NOTHING
             """,
            ct);
        return Result.Success();
    }
}
