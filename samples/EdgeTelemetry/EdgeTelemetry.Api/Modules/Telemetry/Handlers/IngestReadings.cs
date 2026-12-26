using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Devices;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry.Handlers;

/// <summary>
/// Batch ingest, called by a device over its link, by <c>POST</c> on the device protocol or at <c>/readings</c>. Whose
/// readings they are is who calls: the request has no device id that a device could get wrong. <c>InsertManyAsync</c> reuses
/// one prepared command per row, so the handler just projects inputs to rows. Because this command handler injects
/// <see cref="ISqlSession"/>, which is the unit of work, the framework transaction decorator wraps the whole batch in one
/// transaction. <c>ON CONFLICT DO NOTHING</c> makes retransmits idempotent by constraint: devices resend batches they are not
/// sure were received, and a replayed row hits the hypertable's composite key; the response reports how many were new.
/// </summary>
[Operation("telemetry.ingest")]
public sealed class IngestReadings(ISqlSession db, TimeProvider time, ICurrentUser user)
    : IHandler<IngestReadings.Command, Result<IngestResult>> {
    public sealed record Command(ReadingInput[] Readings) : ICommand;

    public async ValueTask<Result<IngestResult>> HandleAsync(Command command, CancellationToken ct) {
        if (user.GetDeviceId() is not { } deviceId)
            return AppError.Forbidden("Only a device sends readings; import those of another source as a spreadsheet.");
        if (command.Readings.Length == 0) return AppError.Validation("The batch is empty; send at least one reading.");

        var rows = command.Readings.Select(input => new ReadingRow {
            DeviceId = deviceId,
            Metric = input.Metric,
            // PostgreSQL timestamptz stores an instant; normalize whatever offset the device sent.
            RecordedAt = (input.RecordedAt ?? time.GetUtcNow()).ToUniversalTime(),
            Value = input.Value,
            Meta = input.Meta
        });

        return new IngestResult(await db.InsertManyAsync(rows, " ON CONFLICT DO NOTHING", ct));
    }
}
