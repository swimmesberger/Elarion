using Elarion.Abstractions;
using Elarion.Abstractions.Modules;
using TimeTracking.Contract;

namespace Payroll;

/// <summary>
/// The Payroll module: one assembly, the single-project shape, where the handler and its request types stay public
/// for the host. Its handler injects <see cref="ITimesheet"/> from TimeTracking's contract assembly, which makes
/// Payroll depend on TimeTracking; nothing declares that.
/// </summary>
[AppModule("Payroll")]
public static partial class PayrollModule;

/// <summary>A person's payslip over everything they recorded, paid at one flat rate.</summary>
[Handler("payroll.payslip")]
[HttpEndpoint("payslips/{person}")]
public sealed class GetPayslip(ITimesheet timesheet) : IHandler<GetPayslip.Query, Result<GetPayslip.Response>> {
    /// <summary>The flat hourly rate.</summary>
    public const decimal HourlyRate = 50m;

    /// <summary>Whose payslip.</summary>
    public sealed record Query(string Person) : IQuery;

    /// <summary>The hours recorded and the amount they earn.</summary>
    public sealed record Response(string Person, decimal Hours, decimal Amount);

    /// <inheritdoc />
    public async ValueTask<Result<Response>> HandleAsync(Query query, CancellationToken ct) {
        var hours = (await timesheet.EntriesOfAsync(query.Person, ct)).Sum(static entry => entry.Hours);
        return new Response(query.Person, hours, hours * HourlyRate);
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

