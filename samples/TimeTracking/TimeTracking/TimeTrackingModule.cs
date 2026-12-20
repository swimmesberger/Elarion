using Elarion.Abstractions;
using Elarion.Abstractions.Modules;
using Elarion.Sql;
using TimeTracking.Contract;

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
/// enough. Of the schema, only the view <c>time_tracking.booked_hours</c> is published as the module's read surface
/// (ADR-0171), declared in the contract assembly; <c>time_entries</c> is private.
/// </remarks>
[AppModule("TimeTracking", Schema = "time_tracking")]
public static partial class TimeTrackingModule;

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
/// <remarks>
/// Payroll calls it through the contract, and it reaches the database itself instead of forwarding to a handler. It does
/// nothing about the module boundary: the contract call switches to TimeTracking's module code (ADR-0172), so on a host
/// that enforces module boundaries its statements run under TimeTracking's role, which may read <c>time_entries</c>, and
/// not under the role of the calling module, which may not.
/// </remarks>
[Service(typeof(ITimesheet))]
internal sealed partial class Timesheet(ISqlSession db) : ITimesheet {
    public async Task<TimeEntry> RecordAsync(string person, string project, decimal hours,
        CancellationToken cancellationToken) {
        var row = await db.InsertAsync(
            new TimeEntryRow { Person = person, Project = project, Hours = hours }, cancellationToken);
        return row.ToEntry();
    }

    public async Task<IReadOnlyList<TimeEntry>> EntriesOfAsync(string person, CancellationToken cancellationToken) {
        var rows = await EntriesAsync(db, person, cancellationToken);
        return rows.ConvertAll(static row => row.ToEntry());
    }

    [SqlQuery("SELECT id, person, project, hours FROM time_tracking.time_entries WHERE person = @person ORDER BY id")]
    private static partial Task<List<TimeEntryRow>> EntriesAsync(
        ISqlStatementSession db, string person, CancellationToken ct);
}

/// <summary>
/// Records a block of work by a worker the host's directory knows (the module's required port), if every rule other
/// modules contribute (the module's extension point) lets it.
/// </summary>
[Operation("timeTracking.record")]
[HttpEndpoint("time-entries")]
internal sealed class RecordTime(ITimesheet timesheet, IWorkerDirectory workers, IEnumerable<ITimeEntryRule> rules)
    : IHandler<RecordTimeCommand, Result<TimeEntry, WorkerUnknown, EntryRefused>> {
    public async ValueTask<Result<TimeEntry, WorkerUnknown, EntryRefused>> HandleAsync(
        RecordTimeCommand command, CancellationToken ct) {
        if (command.Hours <= 0) return AppError.Validation("Hours must be positive.");

        if (await workers.FindAsync(command.Person, ct) is null)
            return new WorkerUnknown(command.Person);

        foreach (var rule in rules)
            if (rule.Refuse(command) is { } reason)
                return new EntryRefused(reason);

        return await timesheet.RecordAsync(command.Person, command.Project, command.Hours, ct);
    }
}
