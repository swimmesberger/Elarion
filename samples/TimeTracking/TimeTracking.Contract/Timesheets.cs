using Elarion.Abstractions;

namespace TimeTracking.Contract;

/// <summary>One block of recorded work.</summary>
public sealed record TimeEntry(string Person, string Project, decimal Hours);

/// <summary>The recorded work of every person, for the modules that build on it.</summary>
public interface ITimesheet {
    /// <summary>Records <paramref name="hours"/> of work by <paramref name="person"/> on <paramref name="project"/>.</summary>
    Task<TimeEntry> RecordAsync(string person, string project, decimal hours, CancellationToken cancellationToken);

    /// <summary>The work <paramref name="person"/> recorded, oldest first.</summary>
    Task<IReadOnlyList<TimeEntry>> EntriesOfAsync(string person, CancellationToken cancellationToken);
}

/// <summary>Records a block of work (<c>POST /time-entries</c>).</summary>
public sealed record RecordTimeCommand(string Person, string Project, decimal Hours) : ICommand;

/// <summary>Exports a person's timesheet as CSV (<c>GET /time-entries/{person}/csv</c>).</summary>
public sealed record ExportTimesheetQuery(string Person) : IQuery;

/// <summary>A person's timesheet as CSV text.</summary>
public sealed record TimesheetExport(string Person, string Csv);
