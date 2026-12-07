using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace EdgeTelemetry.Tests;

/// <summary>
/// The application under test (ADR-0154): the real host, started once per test class against a migrated database of
/// its own on the TimescaleDB server of the test run.
/// </summary>
public sealed class TelemetryHost() : ElarionTestFixture(TestServers.Timescale), IAsyncLifetime {
    private const string DeviceKey = "test-device-key";

    private WebApplicationFactory<Program>? _factory;

    /// <summary>A client without credentials: the caller is anonymous.</summary>
    public HttpClient CreateClient() {
        return _factory?.CreateClient() ?? throw new InvalidOperationException("The host is not started.");
    }

    /// <summary>A client that sends the device key, whose role holds every permission.</summary>
    public HttpClient CreateDeviceClient() {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add("X-Device-Key", DeviceKey);
        return client;
    }

    protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database,
        CancellationToken cancellationToken) {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
            .UseSetting("ConnectionStrings:Telemetry", database.ConnectionString + ";Max Auto Prepare=16")
            .UseSetting("Telemetry:DeviceKey", DeviceKey));
        return ValueTask.FromResult(_factory.Services);
    }

    protected override async ValueTask StopHostAsync() {
        if (_factory is not null) await _factory.DisposeAsync();
    }
}

/// <summary>The database servers of the test run.</summary>
public static class TestServers {
    /// <summary>
    /// The recipe image (ADR-0056): TimescaleDB rides the server image everywhere — dev, tests, production — and the
    /// migration enables it like any other DDL.
    /// </summary>
    public static PostgreSqlTestServer Timescale { get; } =
        new(new PostgreSqlTestServerOptions { Image = "timescale/timescaledb:latest-pg17" });
}
