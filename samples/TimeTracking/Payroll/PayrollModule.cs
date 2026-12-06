using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Elarion.Abstractions;
using Elarion.Abstractions.Modules;
using TimeTracking.Contract;

[assembly: UseElarion]

namespace Payroll;

/// <summary>
/// The Payroll module: one assembly, the single-project shape, where the handler and its request types stay public
/// for the host. Its handler injects <see cref="ITimesheet"/> from TimeTracking's contract assembly, which makes
/// Payroll depend on TimeTracking; nothing declares that.
/// </summary>
[AppModule("Payroll")]
public static partial class PayrollModule {
    /// <summary>The module's source-generated JSON context.</summary>
    public static IJsonTypeInfoResolver GetJsonTypeInfoResolver() {
        return PayrollJsonContext.Default;
    }
}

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
    public ValueTask<Result<Response>> HandleAsync(Query query, CancellationToken ct) {
        var hours = timesheet.EntriesOf(query.Person).Sum(static entry => entry.Hours);
        return ValueTask.FromResult<Result<Response>>(new Response(query.Person, hours, hours * HourlyRate));
    }
}

[JsonSerializable(typeof(GetPayslip.Query))]
[JsonSerializable(typeof(GetPayslip.Response))]
internal sealed partial class PayrollJsonContext : JsonSerializerContext;
