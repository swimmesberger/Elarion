using System.Globalization;
using System.Text;
using Elarion.Abstractions;
using Elarion.Abstractions.Modules;
using TimeTracking.Contract;

// Everything in this assembly belongs to the TimeTracking module whatever its namespace: its services and handlers
// register through the generated TimeTracking.Csv.TimeTrackingModulePartElarionModuleServices, which the host calls
// inside the module's switch (ADR-0140).
[assembly: ModulePart("TimeTracking")]
[assembly: UseElarion]

namespace TimeTracking.Csv;

/// <summary>Writes a timesheet as CSV, one line per entry.</summary>
[Service(Scope = ServiceScope.Singleton)]
internal sealed class CsvTimesheetWriter {
    public string Write(IReadOnlyList<TimeEntry> entries) {
        var csv = new StringBuilder("project,hours\n");
        foreach (var entry in entries)
            csv.Append(entry.Project).Append(',').Append(entry.Hours.ToString(CultureInfo.InvariantCulture)).Append('\n');
        return csv.ToString();
    }
}

/// <summary>Exports a person's timesheet as CSV.</summary>
[Handler("timeTracking.exportCsv")]
[HttpEndpoint("time-entries/{person}/csv")]
internal sealed class ExportTimesheet(ITimesheet timesheet, CsvTimesheetWriter writer)
    : IHandler<ExportTimesheetQuery, Result<TimesheetExport>> {
    public ValueTask<Result<TimesheetExport>> HandleAsync(ExportTimesheetQuery query, CancellationToken ct) {
        return ValueTask.FromResult<Result<TimesheetExport>>(
            new TimesheetExport(query.Person, writer.Write(timesheet.EntriesOf(query.Person))));
    }
}
