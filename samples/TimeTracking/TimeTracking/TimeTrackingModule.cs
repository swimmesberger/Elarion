using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Elarion.Abstractions;
using Elarion.Abstractions.Modules;
using Elarion.Sql;
using TimeTracking.Contract;

[assembly: UseElarion]

namespace TimeTracking;

/// <summary>
/// The TimeTracking module. Its contract lives in <c>TimeTracking.Contract</c>, its CSV export in the
/// <c>TimeTracking.Csv</c> part; this assembly holds the rest, and only this class is public (ELMOD011): the host's
/// bootstrapper calls it, and everything else registers through the module's generated services class.
/// </summary>
/// <remarks>
/// The module owns the <c>time_tracking</c> schema, so its migrations are a stream of their own (ADR-0143): the
/// scripts in <c>Migrations/</c> have their own version sequence and their own history,
/// <c>time_tracking.elarion_schema_history</c>. The host registers no script of the module; referencing the module is
/// enough.
/// </remarks>
[AppModule("TimeTracking", Schema = "time_tracking")]
public static partial class TimeTrackingModule {
    /// <summary>The module's source-generated JSON context, covering the contract types its operations return.</summary>
    public static IJsonTypeInfoResolver GetJsonTypeInfoResolver() {
        return TimeTrackingJsonContext.Default;
    }
}

/// <summary>A row of the module's <c>time_entries</c> table, in the module's schema.</summary>
[SqlRecord("time_tracking.time_entries")]
internal sealed partial record TimeEntryRow {
    [SqlKey] [SqlGenerated] public long Id { get; init; }

    public required string Person { get; init; }

    public required string Project { get; init; }

    public required decimal Hours { get; init; }

    public TimeEntry ToEntry() => new(Person, Project, Hours);
}

/// <summary>The timesheet, kept in the module's own table.</summary>
[Service(typeof(ITimesheet))]
internal sealed class Timesheet(ISqlSession db) : ITimesheet {
    public async Task<TimeEntry> RecordAsync(string person, string project, decimal hours,
        CancellationToken cancellationToken) {
        var row = await db.InsertAsync(
            new TimeEntryRow { Person = person, Project = project, Hours = hours }, cancellationToken);
        return row.ToEntry();
    }

    public async Task<IReadOnlyList<TimeEntry>> EntriesOfAsync(string person, CancellationToken cancellationToken) {
        var rows = await db.QueryAsync<TimeEntryRow>(
            $"{TimeEntryRow.Select} WHERE person = {person} ORDER BY id", cancellationToken);
        return rows.ConvertAll(static row => row.ToEntry());
    }
}

/// <summary>Records a block of work.</summary>
[Handler("timeTracking.record")]
[HttpEndpoint("time-entries")]
internal sealed class RecordTime(ITimesheet timesheet) : IHandler<RecordTimeCommand, Result<TimeEntry>> {
    public async ValueTask<Result<TimeEntry>> HandleAsync(RecordTimeCommand command, CancellationToken ct) {
        if (command.Hours <= 0) return AppError.Validation("Hours must be positive.");

        return await timesheet.RecordAsync(command.Person, command.Project, command.Hours, ct);
    }
}

[JsonSerializable(typeof(RecordTimeCommand))]
[JsonSerializable(typeof(TimeEntry))]
[JsonSerializable(typeof(ExportTimesheetQuery))]
[JsonSerializable(typeof(TimesheetExport))]
internal sealed partial class TimeTrackingJsonContext : JsonSerializerContext;
