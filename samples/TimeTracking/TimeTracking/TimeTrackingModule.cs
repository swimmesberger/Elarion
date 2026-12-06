using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Elarion.Abstractions;
using Elarion.Abstractions.Modules;
using TimeTracking.Contract;

[assembly: UseElarion]

namespace TimeTracking;

/// <summary>
/// The TimeTracking module. Its contract lives in <c>TimeTracking.Contract</c>, its CSV export in the
/// <c>TimeTracking.Csv</c> part; this assembly holds the rest, and only this class is public (ELMOD011): the host's
/// bootstrapper calls it, and everything else registers through the module's generated services class.
/// </summary>
[AppModule("TimeTracking")]
public static partial class TimeTrackingModule {
    /// <summary>The module's source-generated JSON context, covering the contract types its operations return.</summary>
    public static IJsonTypeInfoResolver GetJsonTypeInfoResolver() {
        return TimeTrackingJsonContext.Default;
    }
}

/// <summary>An in-memory timesheet: the sample keeps no database, so a restart forgets the recorded work.</summary>
[Service(typeof(ITimesheet), Scope = ServiceScope.Singleton)]
internal sealed class Timesheet : ITimesheet {
    private readonly ConcurrentDictionary<string, ConcurrentQueue<TimeEntry>> _entries = new(StringComparer.Ordinal);

    public TimeEntry Record(string person, string project, decimal hours) {
        var entry = new TimeEntry(person, project, hours);
        _entries.GetOrAdd(person, static _ => new ConcurrentQueue<TimeEntry>()).Enqueue(entry);
        return entry;
    }

    public IReadOnlyList<TimeEntry> EntriesOf(string person) {
        return _entries.TryGetValue(person, out var entries) ? entries.ToArray() : [];
    }
}

/// <summary>Records a block of work.</summary>
[Handler("timeTracking.record")]
[HttpEndpoint("time-entries")]
internal sealed class RecordTime(ITimesheet timesheet) : IHandler<RecordTimeCommand, Result<TimeEntry>> {
    public ValueTask<Result<TimeEntry>> HandleAsync(RecordTimeCommand command, CancellationToken ct) {
        if (command.Hours <= 0)
            return ValueTask.FromResult<Result<TimeEntry>>(AppError.Validation("Hours must be positive."));

        return ValueTask.FromResult<Result<TimeEntry>>(timesheet.Record(command.Person, command.Project, command.Hours));
    }
}

[JsonSerializable(typeof(RecordTimeCommand))]
[JsonSerializable(typeof(TimeEntry))]
[JsonSerializable(typeof(ExportTimesheetQuery))]
[JsonSerializable(typeof(TimesheetExport))]
internal sealed partial class TimeTrackingJsonContext : JsonSerializerContext;
