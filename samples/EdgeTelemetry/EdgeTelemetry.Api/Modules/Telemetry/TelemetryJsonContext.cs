using System.Text.Json.Serialization;
using Elarion.Abstractions.Paging;

namespace EdgeTelemetry.Api.Modules.Telemetry;

/// <summary>
/// The page envelopes of the list handlers: generic types, which Elarion's generator does not describe, so the module
/// lists them in a source-generated context of its own. The module's registration finds it and contributes it; a client
/// that reads the wire without the canonical options combines it with the generated metadata.
/// </summary>
[JsonSerializable(typeof(OffsetPage<InstallationRow>), TypeInfoPropertyName = "InstallationPage")]
[JsonSerializable(typeof(Page<ReadingRow>), TypeInfoPropertyName = "ReadingPage")]
public sealed partial class TelemetryJsonContext : JsonSerializerContext;
