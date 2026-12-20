using Elarion.Abstractions;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Validation;
using Elarion.Sql;
using TimeTracking.Contract;

namespace Payroll;

/// <summary>
/// The Payroll module: one assembly, the single-project shape, where the handlers and their request types stay public
/// for the host. Its payslip injects <see cref="ITimesheet"/> from TimeTracking's contract assembly, which makes Payroll
/// depend on TimeTracking; nothing declares that.
/// </summary>
/// <remarks>
/// Payroll keeps its rates in a schema of its own, <c>payroll</c>, migrated as a stream of its own (ADR-0143): the table
/// <c>rates</c> is private, and the view <c>hourly_rates</c> over it is the module's read surface (ADR-0171), which other
/// modules may read and join without depending on the table.
/// </remarks>
[AppModule("Payroll", Schema = "payroll")]
[ReadSurface("payroll.hourly_rates")]
public static partial class PayrollModule;

/// <summary>A row of Payroll's private <c>rates</c> table: a person's hourly rate.</summary>
[SqlRecord("payroll.rates")]
internal sealed partial record RateRow {
    [SqlKey] public required string Person { get; init; }

    public required decimal HourlyRate { get; init; }
}

/// <summary>
/// A person's payslip over everything they recorded, paid at their rate, or at <see cref="DefaultHourlyRate"/> while
/// Payroll has none for them.
/// </summary>
[Operation("payroll.payslip")]
[HttpEndpoint("payslips/{person}")]
public sealed class GetPayslip(ITimesheet timesheet, ISqlSession db)
    : IHandler<GetPayslip.Query, Result<GetPayslip.Response>> {
    /// <summary>The hourly rate of a person Payroll has no rate for.</summary>
    public const decimal DefaultHourlyRate = 50m;

    /// <summary>Whose payslip.</summary>
    public sealed record Query(string Person) : IQuery;

    /// <summary>The hours recorded and the amount they earn.</summary>
    public sealed record Response(string Person, decimal Hours, decimal Amount);

    /// <inheritdoc />
    public async ValueTask<Result<Response>> HandleAsync(Query query, CancellationToken ct) {
        var hours = (await timesheet.EntriesOfAsync(query.Person, ct)).Sum(static entry => entry.Hours);
        var rate = (await db.FindAsync(RateRow.ByKey(query.Person), ct))?.HourlyRate ?? DefaultHourlyRate;
        return new Response(query.Person, hours, hours * rate);
    }
}

/// <summary>Sets the hourly rate Payroll pays a person (<c>POST /rates</c>).</summary>
[Operation("payroll.setRate")]
[HttpEndpoint("rates")]
public sealed class SetRate(ISqlSession db) : IHandler<SetRate.Command, Result<SetRate.Response>> {
    /// <summary>The lowest rate.</summary>
    public const decimal MinRate = 0m;

    /// <summary>The highest rate.</summary>
    public const decimal MaxRate = 10_000m;

    /// <summary>Whose rate, and the rate.</summary>
    public sealed record Command(
        string Person,
        [property: DecimalRange(typeof(SetRate), nameof(MinRate), nameof(MaxRate))] decimal HourlyRate) : ICommand;

    /// <summary>The rate as stored.</summary>
    public sealed record Response(string Person, decimal HourlyRate);

    /// <inheritdoc />
    public async ValueTask<Result<Response>> HandleAsync(Command command, CancellationToken ct) {
        var stored = await db.UpsertAsync(new RateRow { Person = command.Person, HourlyRate = command.HourlyRate }, ct);
        return new Response(stored.Person, stored.HourlyRate);
    }
}

/// <summary>
/// Payroll's contribution to TimeTracking's extension point: a day has 24 hours, so no block of work is paid beyond
/// that. Registered with the module, so it applies only while Payroll is on.
/// </summary>
[Service(typeof(ITimeEntryRule))]
internal sealed class NoBlockBeyondADay : ITimeEntryRule {
    /// <summary>The most hours one block of work may record.</summary>
    public const decimal MaxHours = 24m;

    public string? Refuse(RecordTimeCommand command) {
        return command.Hours > MaxHours ? $"Payroll pays at most {MaxHours} hours for one block of work." : null;
    }
}
