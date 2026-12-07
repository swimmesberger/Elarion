using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using EdgeTelemetry.Api.Modules.Telemetry;
using EdgeTelemetry.Api.Modules.Telemetry.Handlers;
using Elarion.Abstractions;
using Elarion.Migrations;
using Elarion.Spreadsheets;
using Elarion.Sql;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using Xunit;

namespace EdgeTelemetry.Tests;

/// <summary>
/// End-to-end over the real host against real PostgreSQL (Docker-gated; skips without a container
/// runtime): startup applies the embedded migrations, ingest binds through the generated mapper, and
/// the query endpoints read back through interpolated SQL — the whole EF-free tier in one pass.
/// The NativeAOT publish itself is verified out-of-band (see the README); under the test host the
/// same code runs JIT-compiled.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TelemetryApiTests : IAsyncLifetime {
    private const string DeviceKey = "test-device-key";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The client's side of the wire: the module's generated JSON metadata under the web defaults. The module declares
    // no JSON context; the metadata Elarion writes for its contract types serves a client as well as the host.
    private static readonly JsonSerializerOptions Wire =
        new(JsonSerializerDefaults.Web) { TypeInfoResolver = TelemetryModuleElarionJsonMetadata.Default };

    private static JsonTypeInfo<T> Json<T>() => (JsonTypeInfo<T>)Wire.GetTypeInfo(typeof(T));

    private PostgreSqlContainer? _container;
    private WebApplicationFactory<Program>? _factory;
    private string _skipReason = "";

    public async ValueTask InitializeAsync() {
        try {
            // The recipe image (ADR-0056): TimescaleDB rides the server image everywhere — dev,
            // Testcontainers, production — and the migration enables it like any other DDL.
            var container = new PostgreSqlBuilder("timescale/timescaledb:latest-pg17").Build();
            await container.StartAsync();
            _container = container;

            var connectionString = container.GetConnectionString() + ";Max Auto Prepare=16";
            _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
                .UseSetting("ConnectionStrings:Telemetry", connectionString)
                .UseSetting("Telemetry:DeviceKey", DeviceKey));
        }
        catch (Exception ex) {
            _skipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync() {
        if (_factory is not null) await _factory.DisposeAsync();

        if (_container is not null) await _container.DisposeAsync();
    }

    [Fact]
    public async Task IngestThenQuery_RoundTripsThroughMigratedSchema() {
        Assert.SkipUnless(_factory is not null, _skipReason);

        // Handler tracing is always-on (the registration generator applies the ObservabilityDecorator as
        // the outermost decorator for every handler, attributes or not) — a listener on the Elarion and
        // Npgsql sources proves the dashboard's trace story: HTTP → handler span → SQL command span.
        var spans = new ConcurrentBag<(string Source, string Name)>();
        using var listener = new ActivityListener {
            ShouldListenTo = source => source.Name is "Elarion.Handlers" or "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => spans.Add((activity.Source.Name, activity.DisplayName))
        };
        ActivitySource.AddActivityListener(listener);

        // Every handler requires its operation's permission (ADR-0141): without the device key the caller is anonymous
        // and refused, with it the device role holds every permission.
        using var anonymous = _factory!.CreateClient();
        using var refused = await anonymous.GetAsync("/devices/edge-1/history?metric=temperature&limit=1", Ct);
        refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var wrongKey = new HttpRequestMessage(HttpMethod.Get, "/devices/edge-1/latest?metric=temperature");
        wrongKey.Headers.Add("X-Device-Key", "not-the-key");
        (await anonymous.SendAsync(wrongKey, Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Add("X-Device-Key", DeviceKey);

        // Stream startup errors stay ordinary HTTP problems: SSE headers are not committed until the handler
        // accepts the request, so an invalid limit cannot turn into a half-open stream.
        using var invalidStream = await client.GetAsync(
            "/devices/edge-1/history/stream?metric=temperature&limit=0", Ct);
        invalidStream.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var missingLimit = await client.GetAsync(
            "/devices/edge-1/history/stream?metric=temperature", Ct);
        missingLimit.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var recordedAt = new DateTimeOffset(2026, 7, 14, 10, 0, 0, TimeSpan.Zero);
        ReadingInput[] batch = [
            new() { DeviceId = "edge-1", Metric = "temperature", Value = 21.5, RecordedAt = recordedAt },
            new() {
                DeviceId = "edge-1", Metric = "temperature", Value = 23.0, RecordedAt = recordedAt.AddMinutes(30),
                Meta = new ReadingMeta { Unit = "°C", Source = "sensor-a", Quality = 3 }
            },
            new() { DeviceId = "edge-1", Metric = "humidity", Value = 40.0, RecordedAt = recordedAt.AddMinutes(5) },
            new() { DeviceId = "edge-2", Metric = "temperature", Value = 19.0, RecordedAt = recordedAt }
        ];

        var ingest =
            await client.PostAsJsonAsync("/readings", batch, Json<ReadingInput[]>(), Ct);
        ingest.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await ingest.Content.ReadFromJsonAsync(Json<IngestResult>(), Ct);
        result!.Written.Should().Be(4);

        // A retransmitted batch is idempotent by constraint: every row hits the hypertable's
        // composite key and ON CONFLICT DO NOTHING inserts nothing.
        var retransmit =
            await client.PostAsJsonAsync("/readings", batch, Json<ReadingInput[]>(), Ct);
        var retransmitResult =
            await retransmit.Content.ReadFromJsonAsync(Json<IngestResult>(), Ct);
        retransmitResult!.Written.Should().Be(0);

        // Latest per device+metric: the mapper materializes the row, jsonb meta included.
        var latest = await client.GetFromJsonAsync(
            "/devices/edge-1/latest?metric=temperature", Json<ReadingRow>(), Ct);
        latest!.Value.Should().Be(23.0);
        latest.Meta.Should().BeEquivalentTo(new ReadingMeta { Unit = "°C", Source = "sensor-a", Quality = 3 });

        var missing = await client.GetAsync("/devices/edge-9/latest?metric=temperature", Ct);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // History, newest first, limit honored.
        var history = await client.GetFromJsonAsync(
            "/devices/edge-1/history?metric=temperature&limit=1", Json<List<ReadingRow>>(), Ct);
        history.Should().ContainSingle(reading => reading.Value == 23.0);

        // The export is finite SSE, not a buffered JSON array: consume it to completion and parse every row
        // through the same source-generated ReadingRow metadata as the rest of the sample.
        using var streamRequest = new HttpRequestMessage(
            HttpMethod.Get, "/devices/edge-1/history/stream?metric=temperature&limit=2");
        using var streamResponse = await client.SendAsync(streamRequest, HttpCompletionOption.ResponseHeadersRead, Ct);
        streamResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        streamResponse.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");

        var exported = new List<ReadingRow>();
        var streamLines = new List<string>();
        string? eventType = null;
        await using var stream = await streamResponse.Content.ReadAsStreamAsync(Ct);
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(Ct) is { } line) {
            streamLines.Add(line);
            if (line.StartsWith("event: ", StringComparison.Ordinal)) {
                eventType = line["event: ".Length..];
                continue;
            }

            if (!line.StartsWith("data: ", StringComparison.Ordinal)
                || eventType == "elarion.keepAlive"
                || line.Length == "data: ".Length) {
                if (line.Length == 0) eventType = null;
                continue;
            }

            var reading = JsonSerializer.Deserialize(line["data: ".Length..], Json<ReadingRow>());
            exported.Add(reading!);
        }

        exported.Select(reading => reading.Value).Should().Equal(23.0, 21.5);
        streamLines.Should().NotContain(line => line.StartsWith("id: ", StringComparison.Ordinal));

        // Hourly stats: the projection [SqlRecord] binds the aggregate SELECT.
        var stats = await client.GetFromJsonAsync(
            "/devices/edge-1/stats?metric=temperature&hours=87600", Json<List<MetricBucket>>(), Ct);
        stats.Should().ContainSingle();
        stats![0].Samples.Should().Be(2);
        stats[0].MinValue.Should().Be(21.5);
        stats[0].MaxValue.Should().Be(23.0);
        stats[0].AvgValue.Should().BeApproximately(22.25, 0.0001);

        // Every handler on the path emitted its span; the ingest ran its SQL inside one.
        var handlerSpans = spans.Where(s => s.Source == "Elarion.Handlers").Select(s => s.Name).ToList();
        handlerSpans.Should().Contain("handle IngestReadings");
        handlerSpans.Should().Contain("handle GetLatestReading");
        handlerSpans.Should().Contain("handle GetReadingHistory");
        handlerSpans.Should().Contain("stream ExportReadingHistory");
        handlerSpans.Should().Contain("handle GetMetricStats");
        spans.Should().Contain(s => s.Source == "Npgsql", "the SQL command spans nest under the handler spans");

        await SpreadsheetExportThenImport_RoundTripsReadingsAndRejectsABrokenRow(client);
        await DeviceRegistry_RenamesThroughTheKeyStatementsAndRefusesAStaleVersion(client);
        await MigratedDatabase_MatchesTheCheckedInSchemaSnapshot();
    }

    // Part of the one test above: the schema the migration plan produced at startup is the one the checked-in snapshot
    // describes (ADR-0150), the same check 'db status' runs in CI. The generator checked the records against that file
    // at build time.
    private async Task MigratedDatabase_MatchesTheCheckedInSchemaSnapshot() {
        var snapshot = await SchemaSnapshot.ReadFileAsync(
            Path.Combine(AppContext.BaseDirectory, "elarion-sql-schema.json"), Ct);
        snapshot.Tables.Should().Contain(table => table.Name == "device_provisioning");

        var differences = await SchemaDrift.CheckAsync(_factory!.Services, snapshot, Ct);
        differences.Should().BeEmpty();
    }

    // Part of the one test above: the device registry runs on the generated key statements.
    private async Task DeviceRegistry_RenamesThroughTheKeyStatementsAndRefusesAStaleVersion(HttpClient client) {
        var register = await client.PostAsJsonAsync(
            "/devices", new RegisterDevice.Command("edge-7", "Roof sensor", DeviceKind.Gateway),
            Json<RegisterDevice.Command>(), Ct);
        register.StatusCode.Should().Be(HttpStatusCode.OK);
        var registered = await register.Content.ReadAsStringAsync(Ct);
        registered.Should().Contain("\"kind\":\"Gateway\"").And.Contain("\"version\":1");
        await DeviceRegistered_IsDeliveredThroughTheOutbox("edge-7", "Roof sensor");

        var renamed = await client.PostAsJsonAsync(
            "/devices/rename", new RenameDevice.Command("edge-7", "Roof sensor (north)", 1),
            Json<RenameDevice.Command>(), Ct);
        renamed.StatusCode.Should().Be(HttpStatusCode.OK);
        var device = await renamed.Content.ReadFromJsonAsync(Json<DeviceRow>(), Ct);
        // The kind went to the database as its name and came back through the generated mapper.
        device.Should().Be(new DeviceRow {
            DeviceId = "edge-7", Name = "Roof sensor (north)", Kind = DeviceKind.Gateway, Version = 2
        });
        (await client.GetFromJsonAsync("/devices/edge-7", Json<DeviceRow>(), Ct))
            .Should().Be(device);

        // A rename from a screen that still shows version 1 is refused, not applied over the first one.
        var stale = await client.PostAsJsonAsync(
            "/devices/rename", new RenameDevice.Command("edge-7", "Stale", 1),
            Json<RenameDevice.Command>(), Ct);
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await stale.Content.ReadAsStringAsync(Ct)).Should().Contain(ErrorCodes.ConcurrencyConflict);

        (await client.GetAsync("/devices/edge-unknown", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // Part of the one test above: the registration published DeviceRegistered to the outbox in its transaction, with no
    // EF Core in the host; the outbox worker delivers it after commit and the consumer queues the device.
    private async Task DeviceRegistered_IsDeliveredThroughTheOutbox(string deviceId, string name) {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true) {
            await using (var scope = _factory!.Services.CreateAsyncScope()) {
                var db = scope.ServiceProvider.GetRequiredService<ISqlSession>();
                var queued = await db.ExecuteScalarAsync<string>(
                    $"SELECT name FROM device_provisioning WHERE device_id = {deviceId}", Ct);
                if (queued is not null) {
                    queued.Should().Be(name);
                    (await db.ExecuteScalarAsync<long>(
                            $"SELECT count(*) FROM elarion_outbox_messages WHERE processed_on_utc IS NOT NULL", Ct))
                        .Should().BeGreaterThanOrEqualTo(1);
                    return;
                }
            }

            DateTime.UtcNow.Should().BeBefore(deadline, "the outbox worker delivers the event within seconds");
            await Task.Delay(100, Ct);
        }
    }

    // Part of the one test above: the canonical JSON accessor is installed once per process, so the class runs one host.
    private async Task SpreadsheetExportThenImport_RoundTripsReadingsAndRejectsABrokenRow(HttpClient client) {

        var recordedAt = new DateTime(2026, 7, 15, 8, 0, 0, DateTimeKind.Utc);
        foreach (var (value, minutes) in new[] { (1013.25, 0), (1009.5, 10) }) {
            ReadingInput[] reading = [
                new() { DeviceId = "sheet-1", Metric = "pressure", Value = value, RecordedAt = recordedAt.AddMinutes(minutes) }
            ];
            (await client.PostAsJsonAsync("/readings", reading, Json<ReadingInput[]>(), Ct))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // The export streams a workbook; reading it back through the registered reader gives the stored readings.
        using var export = await client.GetAsync("/devices/sheet-1/readings.xlsx?metric=pressure", Ct);
        export.StatusCode.Should().Be(HttpStatusCode.OK);
        export.Content.Headers.ContentType!.MediaType.Should().Be(SpreadsheetWorkbook.ContentType);
        var workbook = await export.Content.ReadAsByteArrayAsync(Ct);

        using (var scope = _factory!.Services.CreateScope()) {
            var reader = scope.ServiceProvider.GetRequiredService<SpreadsheetReader>();
            var read = await reader.ReadAsync<ReadingSheetRow>(new MemoryStream(workbook), cancellationToken: Ct);
            read.HasErrors.Should().BeFalse();
            read.Records.Select(record => (record.RecordedAt, record.Value))
                .Should().Equal((recordedAt, 1013.25), (recordedAt.AddMinutes(10), 1009.5));
        }

        // Importing a workbook stores its readings.
        var import = await ImportAsync(client, [
            new ReadingSheetRow { DeviceId = "sheet-2", Metric = "pressure", RecordedAt = recordedAt, Value = 1001 }
        ]);
        import.StatusCode.Should().Be(HttpStatusCode.OK);
        (await import.Content.ReadFromJsonAsync(Json<IngestResult>(), Ct))!.Written.Should().Be(1);
        var imported = await client.GetFromJsonAsync(
            "/devices/sheet-2/latest?metric=pressure", Json<ReadingRow>(), Ct);
        imported!.RecordedAt.Should().Be(new DateTimeOffset(recordedAt));
        imported.Value.Should().Be(1001);

        // A row that breaks the record's validation attributes rejects the file with a located problem.
        var broken = await ImportAsync(client, [
            new ReadingSheetRow { DeviceId = "sheet-3", Metric = "pressure", RecordedAt = recordedAt, Value = 1 },
            new ReadingSheetRow { DeviceId = new string('x', 65), Metric = "pressure", RecordedAt = recordedAt, Value = 2 }
        ]);
        broken.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await broken.Content.ReadAsStringAsync(Ct)).Should().Contain("A3");
    }

    private static async Task<HttpResponseMessage> ImportAsync(HttpClient client, ReadingSheetRow[] rows) {
        using var content = new MemoryStream();
        await SpreadsheetWorkbook.WriteAsync(content, rows, cancellationToken: Ct);
        var command = new ImportReadingsSpreadsheet.Command {
            Workbook = new ElarionFile(content.ToArray(), SpreadsheetWorkbook.ContentType) { FileName = "readings.xlsx" }
        };

        return await client.PostAsJsonAsync(
            "/readings/import", command, Json<ImportReadingsSpreadsheet.Command>(), Ct);
    }
}
