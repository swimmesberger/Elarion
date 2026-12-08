extern alias lite;
using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Elarion.Hosting;
using Elarion.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Statistics;
using TimeTracking.Contract;
using Xunit;
using LiteBootstrapper = lite::TimeTracking.Lite.ElarionBootstrapper;

namespace TimeTracking.Tests;

/// <summary>
/// An application that does not compose Payroll: the second host, <c>TimeTracking.Lite</c>, references TimeTracking and
/// Statistics only. It builds, as Statistics's required source is composed (without it the build fails with
/// <c>ELMOD024</c>), starts on a database where Payroll never existed, and closes the handler that reads Payroll's
/// surface, marked <c>[OptionalSource("Payroll")]</c> (ADR-0171). The tests that need the database run against real
/// PostgreSQL through the test fixture (they skip without a container runtime).
/// </summary>
public sealed class WithoutPayrollTests(TimeTrackingLiteHost host) : IClassFixture<TimeTrackingLiteHost> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void TheHostComposesWhatItReferences() {
        LiteBootstrapper.GetAllModuleNames().Should().Equal("TimeTracking", "Statistics");
    }

    [Fact]
    public void TheCompositionDescription_ListsNoPayroll_AndStatisticsStillNamesItsOptionalSource() {
        host.SkipWhenUnavailable();
        var composition = host.Services.GetRequiredService<ElarionCompositionDescription>();
        var modules = composition.Modules.ToDictionary(static module => module.Name);

        modules.Keys.Should().BeEquivalentTo("TimeTracking", "Statistics");
        modules["Statistics"].Reads.Should().Equal("TimeTracking");
        // What the module may read, composed or not: the description names the optional source the host lacks.
        modules["Statistics"].OptionalReads.Should().Equal("Payroll");
    }

    [Fact]
    public async Task TheDatabase_HasNoPayrollSchema_AndStatisticsRunsAfterTimeTracking() {
        host.SkipWhenUnavailable();

        var streams = host.Services.GetServices<MigrationStream>().ToList();
        streams.Select(static stream => stream.Name).Should().Equal("TimeTracking", "Statistics");
        streams.Single(static stream => stream.Name == "Statistics").DependsOn.Should().Equal("TimeTracking");

        await using var connection = new NpgsqlConnection(host.Database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_namespace WHERE nspname = 'payroll'", connection);
        ((long)(await command.ExecuteScalarAsync(Ct))!).Should().Be(0);
    }

    [Fact]
    public async Task Earnings_AnswersNotFound_AndTheRequiredSourceStillAnswers() {
        host.SkipWhenUnavailable();
        await host.ResetAsync(Ct);
        using var client = host.CreateClient();
        (await client.PostAsJsonAsync("/time-entries", new RecordTimeCommand("ada", "engine", 3),
            Json.Default.RecordTimeCommand, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        // The generic not-found of a closed feature: the answer does not say which module is missing.
        (await client.GetAsync("/statistics/earnings", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var report = await client.GetFromJsonAsync("/statistics/hours-by-project", Json.Default.HoursByProjectResponse, Ct);
        report!.Projects.Should().Equal(new HoursByProject.ProjectHours("engine", 3));
    }
}
