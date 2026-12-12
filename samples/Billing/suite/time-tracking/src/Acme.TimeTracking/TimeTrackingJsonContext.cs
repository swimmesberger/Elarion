using System.Text.Json.Serialization;
using Acme.TimeTracking.Contract;
using Elarion.Abstractions.Paging;

namespace Acme.TimeTracking;

/// <summary>
/// The page envelope of the entry list: a generic type, which Elarion's generator does not describe, so the module lists
/// it in a source-generated context of its own. The module's registration finds it and contributes it.
/// </summary>
[JsonSerializable(typeof(OffsetPage<TimeEntry>), TypeInfoPropertyName = "TimeEntryPage")]
internal sealed partial class TimeTrackingJsonContext : JsonSerializerContext;
