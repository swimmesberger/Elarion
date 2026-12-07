using System.Text.Json.Serialization;
using EdgeTelemetry.Api.Modules.Telemetry.Events;
using EdgeTelemetry.Api.Modules.Telemetry.Handlers;
using Elarion.Sql;

namespace EdgeTelemetry.Api.Modules.Telemetry;

/// <summary>
/// The stored reading — a row of the TimescaleDB hypertable. <c>[SqlRecord]</c> generates
/// <c>ReadingRowSqlMapper</c> at compile time: ordinal-cached typed reads, typed parameter binding,
/// and the <c>TableName</c>/<c>Columns</c> constants the handlers compose their SQL from. The
/// composite natural key (device, metric, instant) is TimescaleDB's partition-column rule and the
/// ingest idempotency constraint in one — no surrogate id.
/// </summary>
[SqlRecord("readings")]
public sealed partial record ReadingRow {
    public required string DeviceId { get; init; }

    public required string Metric { get; init; }

    public required DateTimeOffset RecordedAt { get; init; }

    public required double Value { get; init; }

    /// <summary>Optional structured metadata, stored as jsonb through the canonical JSON accessor.</summary>
    [SqlJson]
    public ReadingMeta? Meta { get; init; }
}

public sealed record ReadingMeta {
    public string? Unit { get; init; }

    public string? Source { get; init; }

    public int? Quality { get; init; }
}

/// <summary>
/// A projection row for the hourly-stats query — a <c>[SqlRecord]</c> does not need a physical table;
/// the mapper binds whatever the SELECT produces, by column name (the derived table name is unused).
/// </summary>
[SqlRecord]
public sealed partial record MetricBucket {
    public required DateTimeOffset Bucket { get; init; }

    public required long Samples { get; init; }

    public required double AvgValue { get; init; }

    public required double MinValue { get; init; }

    public required double MaxValue { get; init; }
}

/// <summary>
/// A registered device — a row with a key and a version (ADR-0137). The generator adds <c>DeviceRow.ByKey(id)</c>
/// and the key statements, so the handlers load, change and save a device without writing a statement, and a save
/// from a stale read answers <c>409</c> with the code <c>concurrency.conflict</c> instead of overwriting.
/// </summary>
[SqlRecord("devices")]
public sealed partial record DeviceRow {
    [SqlKey] public required string DeviceId { get; init; }

    public required string Name { get; init; }

    /// <summary>Stored by its name in a <c>text</c> column; the generated mapper converts it both ways.</summary>
    public DeviceKind Kind { get; init; }

    [SqlVersion] public int Version { get; init; }
}

/// <summary>
/// A device waiting to be provisioned: a record from the schema (ADR-0150). It declares nothing; the generator writes
/// <c>DeviceId</c>, <c>Name</c> and <c>QueuedAt</c> from the <c>device_provisioning</c> table in the schema snapshot
/// (<c>elarion-sql-schema.json</c>, written by <c>dotnet run -- db snapshot</c>), and its primary key is the key.
/// </summary>
[SqlRecord("device_provisioning", FromSchema = true)]
public sealed partial record ProvisioningRow;

/// <summary>What a device is: written to the database and to JSON by its name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeviceKind>))]
public enum DeviceKind {
    Sensor,
    Gateway
}

/// <summary>One ingested sample; the server defaults the timestamp.</summary>
public sealed record ReadingInput {
    public required string DeviceId { get; init; }

    public required string Metric { get; init; }

    public required double Value { get; init; }

    public DateTimeOffset? RecordedAt { get; init; }

    public ReadingMeta? Meta { get; init; }
}

public sealed record IngestResult(int Written);

/// <summary>
/// The module's source-generated JSON context — the bootstrapper collects it into the canonical
/// options (ADR-0023), so minimal-API binding, the <c>Result&lt;T&gt;</c> error envelope, and the
/// <c>[SqlJson]</c> column all read one configuration. Reflection stays off everywhere
/// (<c>JsonSerializerIsReflectionEnabledByDefault=false</c>).
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ReadingInput[]))]
[JsonSerializable(typeof(ReadingRow))]
[JsonSerializable(typeof(List<ReadingRow>))]
[JsonSerializable(typeof(List<MetricBucket>))]
[JsonSerializable(typeof(IngestResult))]
[JsonSerializable(typeof(ImportReadingsSpreadsheet.Command), TypeInfoPropertyName = "ImportReadingsSpreadsheetCommand")]
[JsonSerializable(typeof(DeviceRow))]
[JsonSerializable(typeof(RegisterDevice.Command), TypeInfoPropertyName = "RegisterDeviceCommand")]
[JsonSerializable(typeof(RenameDevice.Command), TypeInfoPropertyName = "RenameDeviceCommand")]
[JsonSerializable(typeof(DeviceRegistered))]
[JsonSerializable(typeof(GetDevice.Query), TypeInfoPropertyName = "GetDeviceQuery")]
[JsonSerializable(typeof(GetLatestReading.Query), TypeInfoPropertyName = "GetLatestReadingQuery")]
[JsonSerializable(typeof(GetMetricStats.Query), TypeInfoPropertyName = "GetMetricStatsQuery")]
[JsonSerializable(typeof(GetReadingHistory.Query), TypeInfoPropertyName = "GetReadingHistoryQuery")]
[JsonSerializable(typeof(IngestReadings.Command), TypeInfoPropertyName = "IngestReadingsCommand")]
public sealed partial class TelemetryJsonContext : JsonSerializerContext;
