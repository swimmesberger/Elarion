using Elarion.Abstractions;
using Elarion.Abstractions.Modules;
using Elarion.Sql;

namespace Statistics;

/// <summary>
/// The Statistics module: a composing module that reports over what other modules publish, in one assembly, the
/// single-project shape, where the handlers and their request types stay public for the host. It reads in SQL and
/// injects nothing of another module: TimeTracking's read surface <c>time_tracking.booked_hours</c>, which makes
/// TimeTracking a required source, and Payroll's <c>payroll.hourly_rates</c>, only in a handler marked
/// <c>[OptionalSource("Payroll")]</c>, which makes Payroll an optional source (ADR-0171). Nothing declares either
/// dependency; the build derives both from the schema-qualified names in the module's SQL.
/// </summary>
/// <remarks>
/// Its own schema, <c>statistics</c>, holds a view over TimeTracking's surface, created by the module's own migration
/// stream; the stream runs after TimeTracking's because the module reads it. A view over Payroll's surface is not
/// allowed (<c>ELMOD022</c>): the module must start on a database where Payroll never existed.
/// </remarks>
[AppModule("Statistics", Schema = "statistics")]
public static partial class StatisticsModule;

/// <summary>The hours booked on each project, by everyone (<c>GET /statistics/hours-by-project</c>).</summary>
/// <remarks>Reads TimeTracking's read surface only, so it answers wherever Statistics is composed.</remarks>
[Operation("statistics.hoursByProject")]
[HttpEndpoint("statistics/hours-by-project")]
public sealed partial class HoursByProject(ISqlSession db) : IHandler<HoursByProject.Query, Result<HoursByProject.Response>> {
    /// <summary>Every project.</summary>
    public sealed record Query : IQuery;

    /// <summary>The projects, by name.</summary>
    public sealed record Response(IReadOnlyList<ProjectHours> Projects);

    /// <summary>The hours booked on one project.</summary>
    public sealed record ProjectHours(string Project, decimal Hours);

    /// <inheritdoc />
    public async ValueTask<Result<Response>> HandleAsync(Query query, CancellationToken ct) {
        var rows = await ByProjectAsync(db, ct);
        return new Response(rows.ConvertAll(static row => new ProjectHours(row.Project, row.Hours)));
    }

    [SqlQuery("SELECT project, sum(hours) AS hours FROM time_tracking.booked_hours GROUP BY project ORDER BY project")]
    private static partial Task<List<ProjectHoursRow>> ByProjectAsync(ISqlStatementSession db, CancellationToken ct);
}

/// <summary>
/// What each person earned: their booked hours at the rate Payroll pays them (<c>GET /statistics/earnings</c>). A person
/// Payroll has no rate for is not listed.
/// </summary>
/// <remarks>
/// It joins TimeTracking's surface with Payroll's, and Payroll is an optional source: in an application that does not
/// compose Payroll the operation answers the generic not-found, and the client shows its empty state. A composed Payroll
/// that configuration switches off keeps its tables, so the operation keeps reading the rates it kept.
/// </remarks>
[Operation("statistics.earnings")]
[HttpEndpoint("statistics/earnings")]
[OptionalSource("Payroll")]
public sealed partial class Earnings(ISqlSession db) : IHandler<Earnings.Query, Result<Earnings.Response>> {
    /// <summary>Every person with a rate.</summary>
    public sealed record Query : IQuery;

    /// <summary>The people, by name.</summary>
    public sealed record Response(IReadOnlyList<PersonEarnings> People);

    /// <summary>One person's hours, rate and earnings.</summary>
    public sealed record PersonEarnings(string Person, decimal Hours, decimal HourlyRate, decimal Amount);

    /// <inheritdoc />
    public async ValueTask<Result<Response>> HandleAsync(Query query, CancellationToken ct) {
        var rows = await ByPersonAsync(db, ct);
        return new Response(rows.ConvertAll(static row =>
            new PersonEarnings(row.Person, row.Hours, row.HourlyRate, row.Amount)));
    }

    [SqlQuery("""
        SELECT b.person, sum(b.hours) AS hours, r.hourly_rate, sum(b.hours) * r.hourly_rate AS amount
        FROM time_tracking.booked_hours b
        JOIN payroll.hourly_rates r ON r.person = b.person
        GROUP BY b.person, r.hourly_rate
        ORDER BY b.person
        """)]
    private static partial Task<List<EarningsRow>> ByPersonAsync(ISqlStatementSession db, CancellationToken ct);
}

/// <summary>
/// The hours each person booked and on how many projects (<c>GET /statistics/hours-by-person</c>), read from the
/// module's own view over TimeTracking's surface.
/// </summary>
[Operation("statistics.hoursByPerson")]
[HttpEndpoint("statistics/hours-by-person")]
public sealed partial class HoursByPerson(ISqlSession db) : IHandler<HoursByPerson.Query, Result<HoursByPerson.Response>> {
    /// <summary>Every person.</summary>
    public sealed record Query : IQuery;

    /// <summary>The people, by name.</summary>
    public sealed record Response(IReadOnlyList<PersonHours> People);

    /// <summary>One person's hours and the number of projects they booked them on.</summary>
    public sealed record PersonHours(string Person, decimal Hours, long Projects);

    /// <inheritdoc />
    public async ValueTask<Result<Response>> HandleAsync(Query query, CancellationToken ct) {
        var rows = await ByPersonAsync(db, ct);
        return new Response(rows.ConvertAll(static row => new PersonHours(row.Person, row.Hours, row.Projects)));
    }

    [SqlQuery("SELECT person, hours, projects FROM statistics.hours_by_person ORDER BY person")]
    private static partial Task<List<PersonHoursRow>> ByPersonAsync(ISqlStatementSession db, CancellationToken ct);
}

/// <summary>A row of the hours-by-project query.</summary>
[SqlRecord]
internal sealed partial record ProjectHoursRow {
    public required string Project { get; init; }

    public required decimal Hours { get; init; }
}

/// <summary>A row of the earnings query.</summary>
[SqlRecord]
internal sealed partial record EarningsRow {
    public required string Person { get; init; }

    public required decimal Hours { get; init; }

    public required decimal HourlyRate { get; init; }

    public required decimal Amount { get; init; }
}

/// <summary>A row of the module's own view, <c>statistics.hours_by_person</c>.</summary>
[SqlRecord("statistics.hours_by_person")]
internal sealed partial record PersonHoursRow {
    public required string Person { get; init; }

    public required decimal Hours { get; init; }

    public required long Projects { get; init; }
}
