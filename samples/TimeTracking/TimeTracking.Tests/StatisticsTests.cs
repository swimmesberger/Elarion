using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Elarion.Abstractions.Modules;
using Elarion.Hosting;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Payroll;
using Statistics;
using TimeTracking.Contract;
using Xunit;

namespace TimeTracking.Tests;

/// <summary>
/// The Statistics module composes other modules' data through their read surfaces (ADR-0171): it reads TimeTracking's
/// <c>time_tracking.booked_hours</c> as a required source and joins Payroll's <c>payroll.hourly_rates</c> as an optional
/// one, in SQL, without referencing either module's implementation. The build derives both dependencies, and the host's
/// database enforces the boundaries with a role per module (ADR-0172). The tests that need the database run against real
/// PostgreSQL through the test fixture (they skip without a container runtime).
/// </summary>
public sealed class StatisticsTests(TimeTrackingHost host) : IClassFixture<TimeTrackingHost> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void TheCompositionDescription_ShowsWhatStatisticsReads_RequiredAndOptional() {
        host.SkipWhenUnavailable();
        var composition = host.Services.GetRequiredService<ElarionCompositionDescription>();
        var modules = composition.Modules.ToDictionary(static module => module.Name);

        modules["Statistics"].Reads.Should().Equal("TimeTracking");
        modules["Statistics"].OptionalReads.Should().Equal("Payroll");
        modules["Statistics"].DependsOn.Should().BeEmpty("a read is not an injected contract");
        modules["TimeTracking"].ReadSurface.Should().Equal("time_tracking.booked_hours");
        modules["Payroll"].ReadSurface.Should().Equal("payroll.hourly_rates");
    }

    [Fact]
    public async Task StatisticsMigrationStream_RunsAfterTheStreamsOfTheModulesItReads() {
        host.SkipWhenUnavailable();

        // The derived order: the stream of a reader depends on the streams of its sources, a composed optional source
        // included, so the view over TimeTracking's surface is created after the surface.
        var streams = host.Services.GetServices<MigrationStream>().ToList();
        streams.Select(static stream => stream.Name).Should().Equal("TimeTracking", "Payroll", "Statistics");
        streams.Single(static stream => stream.Name == "Statistics").DependsOn.Should().Equal("Payroll", "TimeTracking");

        var connectionString = host.Database.ConnectionString;
        var surfaceAt = await ScalarAsync<DateTime>(connectionString,
            "SELECT applied_at FROM time_tracking.elarion_schema_history WHERE version = '2'");
        var viewAt = await ScalarAsync<DateTime>(connectionString,
            "SELECT applied_at FROM statistics.elarion_schema_history WHERE version = '1'");
        viewAt.Should().BeOnOrAfter(surfaceAt);

        // The stream ran under Statistics's role, so its view belongs to the module (ADR-0172).
        var login = new NpgsqlConnectionStringBuilder(connectionString).Username;
        (await ScalarAsync<string>(connectionString,
                "SELECT pg_get_userbyid(relowner)::text FROM pg_class WHERE oid = 'statistics.hours_by_person'::regclass"))
            .Should().Be(login + "_statistics");
    }

    [Fact]
    public async Task HoursByProject_ReadsTimeTrackingsSurface() {
        host.SkipWhenUnavailable();
        await host.ResetAsync(Ct);
        using var client = host.CreateClient();
        await RecordAsync(client);

        var report = await client.GetFromJsonAsync("/statistics/hours-by-project", Json.Default.HoursByProjectResponse, Ct);

        report!.Projects.Should().Equal(
            new HoursByProject.ProjectHours("engine", 5), new HoursByProject.ProjectHours("notes", 1.5m));
    }

    [Fact]
    public async Task HoursByPerson_ReadsTheModulesOwnViewOverTheRequiredSource() {
        host.SkipWhenUnavailable();
        await host.ResetAsync(Ct);
        using var client = host.CreateClient();
        await RecordAsync(client);

        var report = await client.GetFromJsonAsync("/statistics/hours-by-person", Json.Default.HoursByPersonResponse, Ct);

        report!.People.Should().Equal(
            new HoursByPerson.PersonHours("ada", 4.5m, 2), new HoursByPerson.PersonHours("grace", 2, 1));
    }

    [Fact]
    public async Task Earnings_JoinsBookedHoursWithPayrollsRates() {
        host.SkipWhenUnavailable();
        await host.ResetAsync(Ct);
        using var client = host.CreateClient();
        await RecordAsync(client);
        (await client.PostAsJsonAsync("/rates", new SetRate.Command("ada", 60), Json.Default.Command, Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var report = await client.GetFromJsonAsync("/statistics/earnings", Json.Default.EarningsResponse, Ct);

        // Payroll has no rate for grace, so the join leaves her out.
        report!.People.Should().Equal(new Earnings.PersonEarnings("ada", 4.5m, 60, 270));
    }

    [Fact]
    public async Task WithoutPayrollComposed_EarningsAnswersNotFound_AndTheRequiredSourceStillAnswers() {
        host.SkipWhenUnavailable();
        // Which modules the application composes is fixed by the host's project references, and the sample's host
        // references Payroll. The gate reads the composition from the build's description, so a host handed a
        // description without Payroll is what an application that does not reference Payroll sees from Statistics.
        await using var lease = await PostgreSqlTestServer.Default.LeaseAsync(
            nameof(WithoutPayrollComposed_EarningsAnswersNotFound_AndTheRequiredSourceStillAnswers), Ct);
        await using var withoutPayroll = TimeTrackingHost.Factory(lease.Database.ConnectionString,
            static services => {
                var description = (ElarionCompositionDescription)services
                    .Last(static service => service.ServiceType == typeof(ElarionCompositionDescription))
                    .ImplementationInstance!;
                services.RemoveAll<ElarionCompositionDescription>();
                services.AddSingleton(description with {
                    Modules = [.. description.Modules.Where(static module => module.Name != "Payroll")]
                });
            });
        using var client = withoutPayroll.CreateClient();

        // The generic not-found of a closed feature: the answer does not say which module is missing.
        (await client.GetAsync("/statistics/earnings", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync("/statistics/hours-by-project", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task WithPayrollSwitchedOff_EarningsKeepsReadingTheRatesPayrollKept() {
        host.SkipWhenUnavailable();
        await using var lease = await PostgreSqlTestServer.Default.LeaseAsync(
            nameof(WithPayrollSwitchedOff_EarningsKeepsReadingTheRatesPayrollKept), Ct);
        var connectionString = lease.Database.ConnectionString;

        await using (var payrollOn = TimeTrackingHost.Factory(connectionString)) {
            using var client = payrollOn.CreateClient();
            await RecordAsync(client);
            (await client.PostAsJsonAsync("/rates", new SetRate.Command("ada", 60), Json.Default.Command, Ct))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // A switched-off module is still composed: its tables stay, so the optional source is there to read, while its
        // own operations are off.
        await using var payrollOff = TimeTrackingHost.Factory(connectionString, ("Payroll", "false"));
        using var offClient = payrollOff.CreateClient();
        (await offClient.GetAsync("/payslips/ada", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var report = await offClient.GetFromJsonAsync("/statistics/earnings", Json.Default.EarningsResponse, Ct);
        report!.People.Should().Equal(new Earnings.PersonEarnings("ada", 4.5m, 60, 270));
    }

    [Fact]
    public async Task TheDatabase_RefusesStatistics_ATableTimeTrackingKeepsPrivate() {
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(TimeTrackingHost.Admin, Ct);
        var session = scope.GetRequiredService<ISqlSession>();

        // What the build checks in the SQL text it can read (ELMOD020, ELMOD025), the database enforces whatever the
        // text: Statistics's role reads TimeTracking's surface, not its table.
        using var code = ModuleCode.Enter(typeof(HoursByProject));
        (await session.ExecuteScalarAsync<long>($"SELECT count(*) FROM time_tracking.booked_hours", Ct))
            .Should().BeGreaterThanOrEqualTo(0);
        var privateRead = () => session.ExecuteScalarAsync<long>($"SELECT count(*) FROM time_tracking.time_entries", Ct);
        (await privateRead.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501");
    }

    private static async Task RecordAsync(HttpClient client) {
        foreach (var entry in new[] {
                     new RecordTimeCommand("ada", "engine", 3), new RecordTimeCommand("ada", "notes", 1.5m),
                     new RecordTimeCommand("grace", "engine", 2)
                 })
            (await client.PostAsJsonAsync("/time-entries", entry, Json.Default.RecordTimeCommand, Ct))
                .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }
}
