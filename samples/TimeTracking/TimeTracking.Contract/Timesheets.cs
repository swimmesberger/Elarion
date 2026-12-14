using Elarion.Abstractions;
using Elarion.Abstractions.Modules;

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

/// <summary>A person who may record time.</summary>
public sealed record Worker(string Person, string Name);

/// <summary>
/// The error of <c>timeTracking.record</c> for a person the host's directory does not know: a declared error (ADR-0170),
/// so the operation's contract, the schema and the generated client name it, and a caller in process switches over it.
/// It lives in the contract, beside the command, so callers of other modules can name it.
/// </summary>
[DeclaredError("time_tracking.worker_unknown", ErrorKind.NotFound, Message = "Nobody of that name works here.")]
public sealed partial record WorkerUnknown(string Person);

/// <summary>The error of <c>timeTracking.record</c> when a rule another module contributes refuses the work.</summary>
[DeclaredError("time_tracking.entry_refused", ErrorKind.Validation)]
public sealed partial record EntryRefused(string Reason) {
    /// <summary>The rule's reason, which is the error's message as well.</summary>
    public string Message => Reason;
}

/// <summary>
/// Who works here. TimeTracking requires it and does not implement it: the application knows its staff, so the host
/// implements it, exactly once, and refuses to start without it (ADR-0153).
/// </summary>
[RequiredPort]
public interface IWorkerDirectory {
    /// <summary>The worker called <paramref name="person"/>, or <see langword="null"/> when nobody is.</summary>
    ValueTask<Worker?> FindAsync(string person, CancellationToken cancellationToken);
}

/// <summary>
/// A rule a block of work must satisfy before TimeTracking records it. Other modules contribute rules; TimeTracking
/// checks every contribution, and with none it records whatever is valid on its own (ADR-0153).
/// </summary>
[ExtensionPoint]
public interface ITimeEntryRule {
    /// <summary>Why <paramref name="command"/> may not be recorded, or <see langword="null"/> when it may.</summary>
    string? Refuse(RecordTimeCommand command);
}
