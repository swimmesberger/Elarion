using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Migrations;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using TimeTracking.Api;
using TimeTracking.Contract;
using Xunit;

namespace TimeTracking.Tests;

/// <summary>
/// One module in three assemblies (contract, implementation, CSV part) and a second module that depends on it
/// through the contract, composed by a host that only references them (ADR-0140); the module's tables and their
/// migrations live in its own schema, as a migration stream of their own (ADR-0143). The tests that need the database
/// run against real PostgreSQL (Docker-gated; they skip without a container runtime), each on a database of its own.
/// </summary>
public sealed class ModuleCompositionTests(PostgreSqlDatabases databases) : IClassFixture<PostgreSqlDatabases> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static WebApplicationFactory<Program> Host(string connectionString, params (string Module, string Enabled)[] switches) {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder => {
            builder.UseSetting("ConnectionStrings:TimeTracking", connectionString);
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
        await using var host = Host(await databases.CreateAsync(Ct));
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
    public async Task TheHostWideDecorator_WrapsTheHandlersOfEveryReferencedAssembly() {
        await using var host = Host(await databases.CreateAsync(Ct));
        using var client = host.CreateClient();

        (await client.PostAsJsonAsync("/time-entries", new RecordTimeCommand("ada", "engine", 2),
            Json.Default.RecordTimeCommand, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/time-entries/ada/csv", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/payslips/ada", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        // Declared in the host, it wrapped the handlers of the module assembly, of its part and of the second module,
        // none of which references it (ADR-0146).
        host.Services.GetRequiredService<OperationLog>().Handlers
            .Should().Equal("RecordTime", "ExportTimesheet", "GetPayslip");
    }

    [Fact]
    public async Task TheModuleMigratesAsAStreamOfItsOwn_InItsSchema() {
        var connectionString = await databases.CreateAsync(Ct);
        await using var host = Host(connectionString);
        using var client = host.CreateClient();

        // The host names no script: the module's stream brought its own, with its own history in its own schema.
        (await StepsAsync(connectionString, "time_tracking.elarion_schema_history"))
            .Should().Equal("1:V1__create_time_entries.sql");
        (await StepsAsync(connectionString, "public.elarion_schema_history")).Should().BeEmpty();

        var runner = host.Services.GetRequiredService<IMigrationRunner>();
        var validation = await runner.ValidateAsync(Ct);
        validation.IsValid.Should().BeTrue();
        validation.Pending.Should().BeEmpty();
    }

    [Fact]
    public async Task SwitchingTimeTrackingOff_WhilePayrollIsOn_RefusesToStart() {
        // The start check runs while the services are composed, before anything opens the database.
        await using var host = Host("Host=unused", ("TimeTracking", "false"));

        var start = () => host.CreateClient();

        start.Should().Throw<InvalidOperationException>()
            .WithMessage("*Module 'Payroll' depends on module 'TimeTracking'*");
    }

    [Fact]
    public async Task SwitchingTheModuleOff_SwitchesItsPartOffToo_ButItsMigrationsStillRun() {
        var connectionString = await databases.CreateAsync(Ct);
        await using var host = Host(connectionString, ("TimeTracking", "false"), ("Payroll", "false"));
        using var client = host.CreateClient();

        (await client.GetAsync("/time-entries/ada/csv", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        host.Services.GetService<ITimesheet>().Should().BeNull();

        // A switched-off module keeps its schema: its tables are there for the day it is switched on again.
        (await StepsAsync(connectionString, "time_tracking.elarion_schema_history"))
            .Should().Equal("1:V1__create_time_entries.sql");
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

/// <summary>A PostgreSQL container for the test class, and a fresh database per test.</summary>
public sealed class PostgreSqlDatabases : IAsyncLifetime {
    private PostgreSqlContainer? _container;
    private string _skipReason = "";
    private int _count;

    public async ValueTask InitializeAsync() {
        try {
            var container = new PostgreSqlBuilder("postgres:17-alpine").Build();
            await container.StartAsync();
            _container = container;
        }
        catch (Exception ex) {
            _skipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync() {
        if (_container is not null) await _container.DisposeAsync();
    }

    /// <summary>Creates an empty database and returns its connection string; skips the test without Docker.</summary>
    public async Task<string> CreateAsync(CancellationToken cancellationToken) {
        Assert.SkipUnless(_container is not null, _skipReason);
        var name = $"time_tracking_{Interlocked.Increment(ref _count)}";
        await using (var connection = new NpgsqlConnection(_container!.GetConnectionString())) {
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand($"CREATE DATABASE {name}", connection);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        return new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = name }.ConnectionString;
    }
}

internal sealed record PayslipBody(string Person, decimal Hours, decimal Amount);

// The application disables reflection-based JSON, so the test client serializes through a context of its own.
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(RecordTimeCommand))]
[JsonSerializable(typeof(PayslipBody))]
[JsonSerializable(typeof(TimesheetExport))]
internal sealed partial class Json : JsonSerializerContext;
