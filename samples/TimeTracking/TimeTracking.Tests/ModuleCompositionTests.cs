using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Payroll;
using Statistics;
using TimeTracking.Api;
using TimeTracking.Contract;
using Xunit;

namespace TimeTracking.Tests;

/// <summary>
/// One module in three assemblies (contract, implementation, CSV part) and a second module that depends on it
/// through the contract, composed by a host that only references them (ADR-0140); the module's tables and their
/// migrations live in its own schema, as a migration stream of their own (ADR-0143). The tests that need the database
/// run against real PostgreSQL through the test fixture (ADR-0154; they skip without a container runtime): the host with
/// the default configuration is shared by the class, and a test that switches modules leases a database of its own.
/// </summary>
public sealed class ModuleCompositionTests(TimeTrackingHost host) : IClassFixture<TimeTrackingHost> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void TheModulesStartInDependencyOrder() {
        // By name Payroll would come first; it injects TimeTracking's contract, so TimeTracking starts before it.
        // Statistics injects nothing of either: the SQL it reads of their read surfaces orders it after both (ADR-0171).
        ElarionBootstrapper.GetAllModuleNames().Should().Equal("TimeTracking", "Payroll", "Statistics");
    }

    [Fact]
    public async Task RecordedTime_InATestScope_IsReadThroughTheContract_AndRolledBack() {
        host.SkipWhenUnavailable();

        await using (var scope = await host.BeginScopeAsync(TimeTrackingHost.Admin, Ct)) {
            var recorded = await scope.SendAsync<RecordTimeCommand, TimeEntry>(new RecordTimeCommand("grace", "compiler", 2), Ct);

            recorded.IsSuccess.Should().BeTrue();
            (await scope.GetRequiredService<ITimesheet>().EntriesOfAsync("grace", Ct))
                .Should().Equal(new TimeEntry("grace", "compiler", 2));
        }

        await using var next = await host.BeginScopeAsync(TimeTrackingHost.Admin, Ct);
        (await next.GetRequiredService<ITimesheet>().EntriesOfAsync("grace", Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task ATestScope_ChecksTheCallersPermissions_AsATransportDoes() {
        host.SkipWhenUnavailable();

        await using var scope = await host.BeginScopeAsync(cancellationToken: Ct);
        var refused = await scope.SendAsync<RecordTimeCommand, TimeEntry>(new RecordTimeCommand("grace", "compiler", 2), Ct);

        refused.IsSuccess.Should().BeFalse("an anonymous caller holds no permission");
    }

    [Fact]
    public async Task PayrollReadsTheTimesheetThroughTheContract_AndThePartExportsIt() {
        host.SkipWhenUnavailable();
        // HTTP requests commit: the test starts from emptied tables.
        await host.ResetAsync(Ct);
        using var client = host.CreateClient();

        foreach (var entry in new[] { new RecordTimeCommand("ada", "engine", 3), new RecordTimeCommand("ada", "notes", 1.5m) })
            (await client.PostAsJsonAsync("/time-entries", entry, Json.Default.RecordTimeCommand, Ct))
                .StatusCode.Should().Be(HttpStatusCode.OK);

        var payslip = await client.GetFromJsonAsync("/payslips/ada", Json.Default.PayslipBody, Ct);
        payslip.Should().Be(new PayslipBody("ada", 4.5m, 225m));

        // The export handler and its CSV writer live in the part assembly, under a namespace of their own; they
        // belong to the module all the same.
        var export = await client.GetFromJsonAsync("/time-entries/ada/csv", Json.Default.TimesheetExport, Ct);
        export!.Csv.Should().Be("project,hours\nengine,3\nnotes,1.5\n");
    }

    [Fact]
    public async Task PayrollPaysAPersonsRate_FromItsOwnSchema_AndRefusesANegativeRate() {
        host.SkipWhenUnavailable();
        await host.ResetAsync(Ct);
        using var client = host.CreateClient();
        (await client.PostAsJsonAsync("/time-entries", new RecordTimeCommand("ada", "engine", 3),
            Json.Default.RecordTimeCommand, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await client.PostAsJsonAsync("/rates", new SetRate.Command("ada", 60), Json.Default.Command, Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/rates", new SetRate.Command("ada", -1), Json.Default.Command, Ct))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Payroll reads the hours through TimeTracking's contract, whose implementation runs as TimeTracking's code, and
        // the rate from its own table.
        (await client.GetFromJsonAsync("/payslips/ada", Json.Default.PayslipBody, Ct))
            .Should().Be(new PayslipBody("ada", 3, 180m));
    }

    [Fact]
    public async Task TheHostWideDecorator_WrapsTheHandlersOfEveryReferencedAssembly() {
        host.SkipWhenUnavailable();
        await host.ResetAsync(Ct);
        using var client = host.CreateClient();
        var log = host.Services.GetRequiredService<OperationLog>();
        var before = log.Handlers.Count;

        (await client.PostAsJsonAsync("/time-entries", new RecordTimeCommand("ada", "engine", 2),
            Json.Default.RecordTimeCommand, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/time-entries/ada/csv", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/payslips/ada", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        // Declared in the host, it wrapped the handlers of the module assembly, of its part and of the second module,
        // none of which references it (ADR-0146).
        log.Handlers.Skip(before).Should().Equal("RecordTime", "ExportTimesheet", "GetPayslip");
    }

    [Fact]
    public async Task TheModuleMigratesAsAStreamOfItsOwn_InItsSchema() {
        host.SkipWhenUnavailable();
        var connectionString = host.Database.ConnectionString;

        // The host names no script: the module's stream brought its own, with its own history in its own schema.
        (await StepsAsync(connectionString, "time_tracking.elarion_schema_history"))
            .Should().Equal("1:V1__create_time_entries.sql", "2:V2__publish_booked_hours.sql");
        (await StepsAsync(connectionString, "public.elarion_schema_history")).Should().BeEmpty();

        var runner = host.Services.GetRequiredService<IMigrationRunner>();
        var validation = await runner.ValidateAsync(Ct);
        validation.IsValid.Should().BeTrue();
        validation.Pending.Should().BeEmpty();
    }

    [Fact]
    public async Task SwitchingTimeTrackingOff_WhilePayrollIsOn_RefusesToStart() {
        // The start check runs while the services are composed, before anything opens the database.
        await using var factory = TimeTrackingHost.Factory("Host=unused", ("TimeTracking", "false"));

        var start = () => factory.CreateClient();

        start.Should().Throw<InvalidOperationException>()
            .WithMessage("*Module 'Payroll' depends on module 'TimeTracking'*");
    }

    [Fact]
    public async Task AHostWithoutTheRequiredPort_RefusesToStart_NamingTheModuleAndThePort() {
        // TimeTracking requires IWorkerDirectory, and the host implements it; without that implementation the host does
        // not start, before anything opens the database (ADR-0153).
        await using var factory = TimeTrackingHost.Factory("Host=unused",
            static services => services.RemoveAll<IWorkerDirectory>());

        var start = () => factory.CreateClient();

        start.Should().Throw<InvalidOperationException>()
            .WithMessage("*Module TimeTracking requires IWorkerDirectory, and no implementation is registered.*");
    }

    [Fact]
    public async Task TheRequiredPort_IsTheHostsImplementation() {
        host.SkipWhenUnavailable();
        using var client = host.CreateClient();

        // StaffDirectory knows ada, not mallory.
        (await client.PostAsJsonAsync("/time-entries", new RecordTimeCommand("mallory", "engine", 1),
            Json.Default.RecordTimeCommand, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PayrollsContributionToTheExtensionPoint_RefusesABlockBeyondADay() {
        host.SkipWhenUnavailable();
        using var client = host.CreateClient();

        (await client.PostAsJsonAsync("/time-entries", new RecordTimeCommand("ada", "engine", 30),
            Json.Default.RecordTimeCommand, Ct)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task WithPayrollOff_TheExtensionPointHasNoContribution_AndTheModuleRecordsOnItsOwnRules() {
        host.SkipWhenUnavailable();
        await using var lease = await PostgreSqlTestServer.Default.LeaseAsync(
            nameof(WithPayrollOff_TheExtensionPointHasNoContribution_AndTheModuleRecordsOnItsOwnRules), Ct);
        await using var payrollOff = TimeTrackingHost.Factory(lease.Database.ConnectionString, ("Payroll", "false"));
        using var client = payrollOff.CreateClient();

        // No rule is contributed: an extension point without contributions is a designed empty state, not a gap.
        using (var scope = payrollOff.Services.CreateScope())
            scope.ServiceProvider.GetServices<ITimeEntryRule>().Should().BeEmpty();
        (await client.PostAsJsonAsync("/time-entries", new RecordTimeCommand("ada", "engine", 30),
            Json.Default.RecordTimeCommand, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task SwitchingTheModuleOff_SwitchesItsPartOffToo_ButItsMigrationsStillRun() {
        host.SkipWhenUnavailable();
        // A configuration of its own needs a host of its own, and that host a database of its own, leased empty.
        await using var lease = await PostgreSqlTestServer.Default.LeaseAsync(nameof(SwitchingTheModuleOff_SwitchesItsPartOffToo_ButItsMigrationsStillRun), Ct);
        await using var switchedOff = TimeTrackingHost.Factory(lease.Database.ConnectionString,
            ("TimeTracking", "false"), ("Payroll", "false"));
        using var client = switchedOff.CreateClient();

        (await client.GetAsync("/time-entries/ada/csv", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        switchedOff.Services.GetService<ITimesheet>().Should().BeNull();

        // A switched-off module keeps its schema: its tables are there for the day it is switched on again.
        (await StepsAsync(lease.Database.ConnectionString, "time_tracking.elarion_schema_history"))
            .Should().Equal("1:V1__create_time_entries.sql", "2:V2__publish_booked_hours.sql");
    }

    private static async Task<List<string>> StepsAsync(string connectionString, string history) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            $"SELECT version || ':' || step_name FROM {history} ORDER BY installed_rank", connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var steps = new List<string>();
        while (await reader.ReadAsync(Ct)) steps.Add(reader.GetString(0));
        return steps;
    }
}

internal sealed record PayslipBody(string Person, decimal Hours, decimal Amount);

// The application disables reflection-based JSON, so the test client serializes through a context of its own.
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(RecordTimeCommand))]
[JsonSerializable(typeof(PayslipBody))]
[JsonSerializable(typeof(TimesheetExport))]
[JsonSerializable(typeof(SetRate.Command))]
[JsonSerializable(typeof(HoursByProject.Response), TypeInfoPropertyName = "HoursByProjectResponse")]
[JsonSerializable(typeof(HoursByPerson.Response), TypeInfoPropertyName = "HoursByPersonResponse")]
[JsonSerializable(typeof(Earnings.Response), TypeInfoPropertyName = "EarningsResponse")]
internal sealed partial class Json : JsonSerializerContext;
