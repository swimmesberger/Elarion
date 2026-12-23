using Elarion.Abstractions;
using Elarion.Abstractions.Messaging;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry.Events;

/// <summary>
/// An integration-event consumer whose request <em>is</em> the event: it queues a newly registered device for
/// provisioning. It runs on a fresh scope after the registration commits, so a failure here never undoes the
/// registration. The delivery is a job that completes in the transaction of this insert, and the insert ignores a row that
/// is already there.
/// </summary>
[ConsumeEvent]
public sealed class ProvisionDevice(ISqlSession db, TimeProvider time) : IHandler<DeviceRegistered> {
    public async ValueTask<Result> HandleAsync(DeviceRegistered e, CancellationToken ct) {
        var row = new ProvisioningRow { DeviceId = e.DeviceId, Name = e.Name, QueuedAt = time.GetUtcNow() };
        await db.InsertManyAsync(new[] { row }, " ON CONFLICT (device_id) DO NOTHING", ct);
        return Result.Success();
    }
}
