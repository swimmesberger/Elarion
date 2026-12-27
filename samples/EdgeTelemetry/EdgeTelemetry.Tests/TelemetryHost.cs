using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using EdgeTelemetry.Api.Modules.Telemetry;
using EdgeTelemetry.Api.Modules.Telemetry.Handlers;
using Elarion.Devices.Client;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace EdgeTelemetry.Tests;

/// <summary>
/// The application under test (ADR-0154): the real host, started once against a migrated database of its own on the
/// TimescaleDB server of the test run.
/// </summary>
public sealed class TelemetryHost() : ElarionTestFixture(TestServers.Timescale), IAsyncLifetime {
    private const string OperatorKey = "test-operator-key";

    private WebApplicationFactory<Program>? _factory;

    private WebApplicationFactory<Program> Factory =>
        _factory ?? throw new InvalidOperationException("The host is not started.");

    /// <summary>What the build of the firmware signs with; the host knows the public half.</summary>
    public ECDsa BuildKey { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    // The client's side of the wire: the module's generated JSON metadata under the web defaults.
    private static readonly JsonSerializerOptions Wire =
        new(JsonSerializerDefaults.Web) { TypeInfoResolver = TelemetryModuleElarionJsonMetadata.Default };

    /// <summary>How a type of the module travels.</summary>
    public static JsonTypeInfo<T> Json<T>() {
        return (JsonTypeInfo<T>)Wire.GetTypeInfo(typeof(T));
    }

    /// <summary>A client without credentials: the caller is anonymous.</summary>
    public HttpClient CreateClient() {
        return Factory.CreateClient();
    }

    /// <summary>A client that sends the operator key.</summary>
    public HttpClient CreateOperatorClient() {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add("X-Operator-Key", OperatorKey);
        return client;
    }

    /// <summary>Registers a device as the operator; the answer holds the code it pairs with.</summary>
    public async Task<RegisterDevice.Response> RegisterAsync(HttpClient operatorClient, RegisterDevice.Command command,
        CancellationToken ct) {
        using var response = await operatorClient.PostAsJsonAsync("/devices", command,
            Json<RegisterDevice.Command>(), ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"{response.StatusCode}: {await response.Content.ReadAsStringAsync(ct)}");
        return (await response.Content.ReadFromJsonAsync(Json<RegisterDevice.Response>(), ct))!;
    }

    /// <summary>Registers and pairs a device; the client sends requests with the device's own token.</summary>
    public async Task<HttpClient> CreateDeviceClientAsync(HttpClient operatorClient, string deviceId, CancellationToken ct) {
        var registered = await RegisterAsync(operatorClient,
            new RegisterDevice.Command { DeviceId = deviceId, Name = "Device " + deviceId, Place = "Cellar" }, ct);
        var memory = new DeviceMemory();
        await using var device = new DeviceClient(CreateDeviceOptions(memory));
        var paired = await device.PairAsync(registered.Code, cancellationToken: ct);
        if (!paired.IsSuccess) throw new InvalidOperationException(paired.Error.Message);

        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", $"{deviceId}.{memory.State.Token}");
        return client;
    }

    /// <summary>The device's side of the protocol, over the test server instead of a network.</summary>
    public DeviceClientOptions CreateDeviceOptions(IDeviceClientMemory? memory = null, string version = "1.0.0") {
        return new DeviceClientOptions {
            Address = new Uri(Factory.Server.BaseAddress, "device"),
            Http = new HttpMessageInvoker(Factory.Server.CreateHandler()),
            Connect = async (address, authorization, ct) => {
                var sockets = Factory.Server.CreateWebSocketClient();
                sockets.SubProtocols.Add("elarion.device.v1");
                sockets.ConfigureRequest = request => request.Headers.Authorization = authorization;
                return await sockets.ConnectAsync(address, ct);
            },
            Memory = memory ?? new DeviceMemory(), SoftwareVersion = version, HardwareModel = "edge-test"
        }.WithStatus(Json<SensorStatus>(), static () => new SensorStatus(-61, 120_000));
    }

    protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database,
        CancellationToken cancellationToken) {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => {
            builder.UseSetting("ConnectionStrings:Telemetry", database.ConnectionString + ";Max Auto Prepare=16")
                .UseSetting("Telemetry:OperatorKey", OperatorKey)
                .UseSetting("Telemetry:ReleaseKey", BuildKey.ExportSubjectPublicKeyInfoPem());
        });
        return ValueTask.FromResult(_factory.Services);
    }

    protected override async ValueTask StopHostAsync() {
        if (_factory is not null) await _factory.DisposeAsync();
    }
}

/// <summary>The test classes that share the host: a process has one, because the SQL tier's JSON options are the process's.</summary>
[CollectionDefinition(nameof(TelemetryCollection))]
public sealed class TelemetryCollection : ICollectionFixture<TelemetryHost>;

/// <summary>The database servers of the test run.</summary>
public static class TestServers {
    /// <summary>
    /// The recipe image (ADR-0056): TimescaleDB rides the server image everywhere — dev, tests, production — and the
    /// migration enables it like any other DDL.
    /// </summary>
    public static PostgreSqlTestServer Timescale { get; } =
        new(new PostgreSqlTestServerOptions { Image = "timescale/timescaledb:latest-pg17" });
}

/// <summary>What a device under test keeps, so that it can restart, and a test can read its token.</summary>
public sealed class DeviceMemory : IDeviceClientMemory {
    /// <summary>What it kept last.</summary>
    public DeviceClientState State { get; private set; } = new();

    /// <inheritdoc />
    public ValueTask<DeviceClientState> LoadAsync(CancellationToken cancellationToken) {
        return ValueTask.FromResult(State);
    }

    /// <inheritdoc />
    public ValueTask SaveAsync(DeviceClientState state, CancellationToken cancellationToken) {
        State = state;
        return ValueTask.CompletedTask;
    }
}
