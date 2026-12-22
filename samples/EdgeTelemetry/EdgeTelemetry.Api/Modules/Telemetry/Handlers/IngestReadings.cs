using EdgeTelemetry.Api.Modules.Telemetry.Objects;
using Elarion.Abstractions;
using Elarion.Abstractions.DurableObjects;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry.Handlers;

/// <summary>
/// Batch ingest: <c>InsertManyAsync</c> reuses one prepared command per row, so the handler just projects
/// inputs to rows. Because this command handler injects <see cref="ISqlSession"/>, which is the unit of work the
/// host's <c>AddElarionPostgreSql</c> registered, the framework transaction decorator wraps the whole batch in one
/// transaction on the session's connection. <c>ON CONFLICT DO NOTHING</c> makes retransmits idempotent by
/// constraint — device gateways resend batches they are not sure were received, and a replayed row hits
/// the hypertable's composite key; the response reports how many rows were actually new. Each device of the batch then
/// hears of its latest reading through its <see cref="DeviceSilence"/> object, in the same transaction, in the order of
/// the device ids, so two batches that share devices lock them in the same order.
/// </summary>
[Operation("telemetry.ingest")]
public sealed class IngestReadings(ISqlSession db, TimeProvider time, IDurableObjects objects)
    : IHandler<IngestReadings.Command, Result<IngestResult>> {
    public sealed record Command(ReadingInput[] Readings) : ICommand;

    public async ValueTask<Result<IngestResult>> HandleAsync(Command command, CancellationToken ct) {
        if (command.Readings.Length == 0) return AppError.Validation("The batch is empty; send at least one reading.");

        var rows = command.Readings.Select(input => new ReadingRow {
            DeviceId = input.DeviceId,
            Metric = input.Metric,
            // PostgreSQL timestamptz stores an instant; normalize whatever offset the device sent.
            RecordedAt = (input.RecordedAt ?? time.GetUtcNow()).ToUniversalTime(),
            Value = input.Value,
            Meta = input.Meta
        });

        var written = await db.InsertManyAsync(rows, " ON CONFLICT DO NOTHING", ct);

        var latest = command.Readings
            .GroupBy(static input => input.DeviceId, StringComparer.Ordinal)
            .Select(group => (Device: group.Key, At: group.Max(input => (input.RecordedAt ?? time.GetUtcNow()).ToUniversalTime())))
            .OrderBy(static device => device.Device, StringComparer.Ordinal);
        foreach (var (device, at) in latest) {
            var heard = await objects.Get<IDeviceSilence>(device).HeardAsync(at, ct);
            if (!heard.IsSuccess) return heard.Error;
        }

        return new IngestResult(written);
    }
}
