using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using TimeTracking.Api;
using TimeTracking.Contract;
using Xunit;

namespace TimeTracking.Tests;

/// <summary>
/// One module in three assemblies (contract, implementation, CSV part) and a second module that depends on it
/// through the contract, composed by a host that only references them (ADR-0140).
/// </summary>
public sealed class ModuleCompositionTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static WebApplicationFactory<Program> Host(params (string Module, string Enabled)[] switches) {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder => {
            foreach (var (module, enabled) in switches)
                builder.UseSetting($"Modules:{module}:Enabled", enabled);
        });
    }

    [Fact]
    public void TheModulesStartInDependencyOrder() {
        // By name Payroll would come first; it injects TimeTracking's contract, so TimeTracking starts before it.
        ElarionBootstrapper.GetAllModuleNames().Should().Equal("TimeTracking", "Payroll");
    }

    [Fact]
    public async Task PayrollReadsTheTimesheetThroughTheContract_AndThePartExportsIt() {
        await using var host = Host();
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
    public async Task SwitchingTimeTrackingOff_WhilePayrollIsOn_RefusesToStart() {
        await using var host = Host(("TimeTracking", "false"));

        var start = () => host.CreateClient();

        start.Should().Throw<InvalidOperationException>()
            .WithMessage("*Module 'Payroll' depends on module 'TimeTracking'*");
    }

    [Fact]
    public async Task SwitchingTheModuleOff_SwitchesItsPartOffToo() {
        await using var host = Host(("TimeTracking", "false"), ("Payroll", "false"));
        using var client = host.CreateClient();

        (await client.GetAsync("/time-entries/ada/csv", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        host.Services.GetService<ITimesheet>().Should().BeNull();
    }
}

internal sealed record PayslipBody(string Person, decimal Hours, decimal Amount);

// The application disables reflection-based JSON, so the test client serializes through a context of its own.
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(RecordTimeCommand))]
[JsonSerializable(typeof(PayslipBody))]
[JsonSerializable(typeof(TimesheetExport))]
internal sealed partial class Json : JsonSerializerContext;
