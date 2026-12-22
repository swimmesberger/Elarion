using Elarion.Abstractions;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry.Handlers;

/// <summary>
/// Latest sample for a device+metric — a declared query (<c>[SqlQuery]</c>, ADR-0194) next to the handler: plain SQL
/// whose text is fixed when the project builds, each placeholder bound to the parameter of its name, the row read into
/// <c>ReadingRow</c>. Full SQL, no translation layer; a miss is a <c>Result</c> failure the HTTP layer renders as 404.
/// </summary>
/// <remarks>
/// The <c>[HttpEndpoint]</c> proves the generated REST tier under NativeAOT: the generator classifies
/// <c>DeviceId</c> as the <c>{deviceId}</c> route token and <c>Metric</c> as a required query parameter at
/// compile time and emits an AOT-safe <c>RequestDelegate</c> registration (ADR-0071) — no reflection-based
/// binding anywhere in the published binary.
/// </remarks>
[Operation("telemetry.latest")]
[HttpEndpoint("devices/{deviceId}/latest")]
public sealed partial class GetLatestReading(ISqlSession db)
    : IHandler<GetLatestReading.Query, Result<ReadingRow>> {
    public sealed record Query(string DeviceId, string Metric) : IQuery;

    public async ValueTask<Result<ReadingRow>> HandleAsync(Query query, CancellationToken ct) {
        var reading = await LatestAsync(db, query.DeviceId, query.Metric, ct);

        return reading is null
            ? AppError.NotFound($"No '{query.Metric}' reading for device '{query.DeviceId}'.")
            : reading;
    }

    [SqlQuery("""
        SELECT device_id, metric, recorded_at, value, meta FROM readings
        WHERE device_id = @deviceId AND metric = @metric
        ORDER BY recorded_at DESC LIMIT 1
        """)]
    private static partial Task<ReadingRow?> LatestAsync(
        ISqlStatementSession db, string deviceId, string metric, CancellationToken ct);
}
