using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using EdgeTelemetry.Api.Modules.Telemetry;
using EdgeTelemetry.Api.Modules.Telemetry.Handlers;
using EdgeTelemetry.Api.Modules.Telemetry.Objects;
using Elarion.Abstractions;
using Elarion.Abstractions.DurableObjects;
using Elarion.Abstractions.Paging;
using Elarion.Migrations;
using Elarion.Spreadsheets;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EdgeTelemetry.Tests;

/// <summary>
/// End-to-end over the real host against real PostgreSQL with TimescaleDB, through the test fixture (ADR-0154; skips
/// without a container runtime): the fixture migrates the database the host runs on, ingest binds through the generated
/// mapper, and the query endpoints read back through interpolated SQL — the whole EF-free tier. Every test sends HTTP
/// requests, which commit, so each starts from a reset database. The NativeAOT publish itself is verified out-of-band
/// (see the README); under the test host the same code runs JIT-compiled.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TelemetryApiTests(TelemetryHost host) : IClassFixture<TelemetryHost> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Readings are dated relative to today: the hypertable's 90-day retention policy drops older chunks, so a
    // fixed date stops working once it is 90 days old, and the retention job then races the test.
    private static readonly DateTimeOffset Yesterday = new(DateTimeOffset.UtcNow.Date.AddDays(-1), TimeSpan.Zero);

    // The client's side of the wire: the module's generated JSON metadata under the web defaults, which serves a client
    // as well as the host, and the module's one context, for the generic page envelopes the generator does not describe.
    private static readonly JsonSerializerOptions Wire =
        new(JsonSerializerDefaults.Web) {
            TypeInfoResolver = JsonTypeInfoResolver.Combine(
                TelemetryJsonContext.Default, TelemetryModuleElarionJsonMetadata.Default)
        };

    private static JsonTypeInfo<T> Json<T>() => (JsonTypeInfo<T>)Wire.GetTypeInfo(typeof(T));

    private async Task<HttpClient> StartAsync() {
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
        await host.ResetAsync(Ct);
        return host.CreateDeviceClient();
    }

    [Fact]
    public async Task IngestThenQuery_RoundTripsThroughMigratedSchema() {
        using var client = await StartAsync();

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

        // Every operation requires its own permission (ADR-0141): without the device key the caller is anonymous
        // and refused, with it the device role holds every permission.
        using var anonymous = host.CreateClient();
        using var refused = await anonymous.GetAsync("/devices/edge-1/history?metric=temperature&limit=1", Ct);
        refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var wrongKey = new HttpRequestMessage(HttpMethod.Get, "/devices/edge-1/latest?metric=temperature");
        wrongKey.Headers.Add("X-Device-Key", "not-the-key");
        (await anonymous.SendAsync(wrongKey, Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Stream startup errors stay ordinary HTTP problems: SSE headers are not committed until the handler
        // accepts the request, so an invalid limit cannot turn into a half-open stream.
        using var invalidStream = await client.GetAsync(
            "/devices/edge-1/history/stream?metric=temperature&limit=0", Ct);
        invalidStream.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var missingLimit = await client.GetAsync(
            "/devices/edge-1/history/stream?metric=temperature", Ct);
        missingLimit.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var recordedAt = Yesterday.AddHours(10);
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

        // Latest per device of several: one array parameter, a device without a reading is simply missing.
        var latestOfDevices = await client.GetFromJsonAsync(
            "/readings/latest?metric=temperature&deviceIds=edge-2&deviceIds=edge-9&deviceIds=edge-1", Json<List<ReadingRow>>(), Ct);
        latestOfDevices!.Select(reading => (reading.DeviceId, reading.Value)).Should().Equal(("edge-1", 23.0), ("edge-2", 19.0));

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
    }

    // The schema the migration plan produced is the one the checked-in snapshot describes (ADR-0150), the same check
    // 'db status' runs in CI. The generator checked the records against that file at build time.
    [Fact]
    public async Task MigratedDatabase_MatchesTheCheckedInSchemaSnapshot() {
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
        var snapshot = await SchemaSnapshot.ReadFileAsync(
            Path.Combine(AppContext.BaseDirectory, "elarion-sql-schema.json"), Ct);
        snapshot.Tables.Should().Contain(table => table.Name == "device_provisioning");

        var differences = await SchemaDrift.CheckAsync(host.Services, snapshot, Ct);
        differences.Should().BeEmpty();
    }

    // Three reads of one screen in one round trip: each result is its own statement's.
    [Fact]
    public async Task DeviceOverview_ReadsTheDeviceItsCountAndItsLatestReadingsTogether() {
        using var client = await StartAsync();
        await client.PostAsJsonAsync("/devices", new RegisterDevice.Command("edge-5", "Cellar", DeviceKind.Sensor),
            Json<RegisterDevice.Command>(), Ct);
        ReadingInput[] batch = [
            new() { DeviceId = "edge-5", Metric = "temperature", Value = 11, RecordedAt = DateTimeOffset.UtcNow.AddMinutes(-2) },
            new() { DeviceId = "edge-5", Metric = "temperature", Value = 12, RecordedAt = DateTimeOffset.UtcNow.AddMinutes(-1) },
            new() { DeviceId = "edge-5", Metric = "humidity", Value = 70, RecordedAt = DateTimeOffset.UtcNow.AddMinutes(-3) }
        ];
        await client.PostAsJsonAsync("/readings", batch, Json<ReadingInput[]>(), Ct);

        var overview = await client.GetFromJsonAsync(
            "/devices/edge-5/overview", Json<GetDeviceOverview.Response>(), Ct);

        overview!.Device.Name.Should().Be("Cellar");
        overview.Readings.Should().Be(3);
        overview.Latest.Select(reading => (reading.Metric, reading.Value)).Should()
            .Equal(("humidity", 70), ("temperature", 12));
        (await client.GetAsync("/devices/edge-none/overview", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // The device registry runs on the generated key statements.
    [Fact]
    public async Task DeviceRegistry_RenamesThroughTheKeyStatementsAndRefusesAStaleVersion() {
        using var client = await StartAsync();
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

        // Eight registrations of one device at once: [Exclusive] runs them one after another, so one registers it and
        // the others see its row and answer the conflict, instead of failing on the key.
        var registrations = await Task.WhenAll(Enumerable.Range(0, 8).Select(caller => client.PostAsJsonAsync(
            "/devices", new RegisterDevice.Command("edge-8", "Gate " + caller), Json<RegisterDevice.Command>(), Ct)));
        var statuses = registrations.Select(response => response.StatusCode).ToList();
        foreach (var response in registrations) response.Dispose();
        statuses.Should().ContainSingle(status => status == HttpStatusCode.OK);
        statuses.Where(status => status != HttpStatusCode.OK).Should().AllBeEquivalentTo(HttpStatusCode.Conflict);
    }

    // Part of the test above: the registration published DeviceRegistered to the outbox in its transaction, with no EF
    // Core in the host; the outbox worker delivers it after commit and the consumer queues the device.
    private async Task DeviceRegistered_IsDeliveredThroughTheOutbox(string deviceId, string name) {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true) {
            await using (var scope = host.Services.CreateAsyncScope()) {
                var db = scope.ServiceProvider.GetRequiredService<ISqlSession>();
                var queued = await db.QueryValueOrDefaultAsync<string>(
                    $"SELECT name FROM device_provisioning WHERE device_id = {deviceId}", Ct);
                if (queued is not null) {
                    queued.Should().Be(name);
                    (await db.QueryValueAsync<long>(
                            $"SELECT count(*) FROM elarion_outbox_messages WHERE processed_on_utc IS NOT NULL", Ct))
                        .Should().BeGreaterThanOrEqualTo(1);
                    return;
                }
            }

            DateTime.UtcNow.Should().BeBefore(deadline, "the outbox worker delivers the event within seconds");
            await Task.Delay(100, Ct);
        }
    }

    // Paging on the SQL session (spec 0031): a numbered list of the device registry and a feed of readings, both over a
    // statement the handler wrote, through the generated HTTP endpoints.
    [Fact]
    public async Task DeviceList_PagesSortsAndFiltersOverTheSqlSession() {
        using var client = await StartAsync();
        foreach (var (id, name, kind) in new[] {
                     ("dev-c", "Cellar", DeviceKind.Sensor), ("dev-a", "Attic", DeviceKind.Gateway),
                     ("dev-e", "Entrance", DeviceKind.Sensor), ("dev-b", "Barn", DeviceKind.Gateway),
                     ("dev-d", "Deck", DeviceKind.Sensor)
                 })
            (await client.PostAsJsonAsync(
                    "/devices", new RegisterDevice.Command(id, name, kind), Json<RegisterDevice.Command>(), Ct))
                .StatusCode.Should().Be(HttpStatusCode.OK);

        var first = await client.GetFromJsonAsync("/devices?size=2", Json<OffsetPage<DeviceRow>>(), Ct);
        first!.Items.Select(static d => d.Name).Should().Equal("Attic", "Barn");
        (first.Total, first.HasNext, first.HasPrevious).Should().Be((5, true, false));

        // Descending by name (a leading + would travel as %2B); the last page holds the one device left.
        var last = await client.GetFromJsonAsync("/devices?page=3&size=2&sort=-name", Json<OffsetPage<DeviceRow>>(), Ct);
        last!.Items.Select(static d => d.Name).Should().Equal("Attic");
        (last.Total, last.HasNext, last.HasPrevious).Should().Be((5, false, true));

        // Two keys: kind, then name descending; the filter counts only what it keeps.
        var byKind = await client.GetFromJsonAsync(
            "/devices?sort=kind,-name&size=10", Json<OffsetPage<DeviceRow>>(), Ct);
        byKind!.Items.Select(static d => d.DeviceId).Should().Equal("dev-b", "dev-a", "dev-e", "dev-d", "dev-c");
        var gateways = await client.GetFromJsonAsync("/devices?kind=Gateway", Json<OffsetPage<DeviceRow>>(), Ct);
        gateways!.Items.Select(static d => d.DeviceId).Should().Equal("dev-a", "dev-b");
        gateways.Total.Should().Be(2);

        // A key the list does not declare is refused, and the text of it never reached a statement.
        using var refused = await client.GetAsync("/devices?sort=name%3B%20DROP%20TABLE%20devices", Ct);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain("paging.sort_key_unknown");
    }

    // Each device of a batch hears of its latest reading through its durable object (spec 0074), in the ingest's
    // transaction; a late batch older than that changes nothing, and the alarm waits a window after the latest reading.
    [Fact]
    public async Task Ingest_TellsEachDeviceItsLatestReading_ThroughItsDurableObject() {
        using var client = await StartAsync();
        var now = DateTimeOffset.UtcNow;
        ReadingInput[] batch = [
            new() { DeviceId = "beat-1", Metric = "temperature", Value = 1, RecordedAt = now.AddMinutes(-2) },
            new() { DeviceId = "beat-1", Metric = "humidity", Value = 2, RecordedAt = now.AddMinutes(-1) },
            new() { DeviceId = "beat-2", Metric = "temperature", Value = 3, RecordedAt = now.AddMinutes(-3) }
        ];
        (await client.PostAsJsonAsync("/readings", batch, Json<ReadingInput[]>(), Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        ReadingInput[] late = [
            new() { DeviceId = "beat-1", Metric = "temperature", Value = 0, RecordedAt = now.AddMinutes(-10) }
        ];
        (await client.PostAsJsonAsync("/readings", late, Json<ReadingInput[]>(), Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        await using var scope = host.Services.CreateAsyncScope();
        var objects = scope.ServiceProvider.GetRequiredService<IDurableObjects>();
        (await objects.Get<IDeviceSilence>("beat-1").HeartbeatAsync(Ct)).Value
            .Should().Be(new DeviceHeartbeat(now.AddMinutes(-1), Silent: false));
        (await objects.Get<IDeviceSilence>("beat-2").HeartbeatAsync(Ct)).Value
            .Should().Be(new DeviceHeartbeat(now.AddMinutes(-3), Silent: false));
        (await objects.Get<IDeviceSilence>("never-heard").HeartbeatAsync(Ct)).Value.Should().BeNull();
    }

    // The job store that runs the alarms brings the Jobs module and its operations onto the operation wire. The device
    // role holds the Telemetry module's permissions only, so a device that holds the shared key is refused them.
    [Theory]
    [InlineData("jobs.list")]
    [InlineData("jobs.queues.list")]
    public async Task ADevice_IsRefusedTheJobsModulesOperations(string operation) {
        using var client = await StartAsync();

        using var response = await client.PostAsync("/rpc/" + operation,
            new StringContent("{}", System.Text.Encoding.UTF8, "application/json"), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ReadingFeed_PagesNewestFirstByCursorOverTheSqlSession() {
        using var client = await StartAsync();
        var start = Yesterday.AddHours(12);
        var readings = Enumerable.Range(0, 5)
            .Select(i => new ReadingInput {
                DeviceId = "feed-1", Metric = "temperature", Value = i, RecordedAt = start.AddMinutes(i)
            })
            .Append(new ReadingInput { DeviceId = "feed-1", Metric = "humidity", Value = 99, RecordedAt = start })
            .ToArray();
        (await client.PostAsJsonAsync("/readings", readings, Json<ReadingInput[]>(), Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        const string feed = "/devices/feed-1/readings?metric=temperature&size=2";
        var newest = await client.GetFromJsonAsync(feed, Json<Page<ReadingRow>>(), Ct);
        newest!.Items.Select(static r => r.Value).Should().Equal(4, 3);
        (newest.HasNext, newest.HasPrevious).Should().Be((true, false));

        var older = await client.GetFromJsonAsync(
            $"{feed}&after={Uri.EscapeDataString(newest.EndCursor!)}", Json<Page<ReadingRow>>(), Ct);
        older!.Items.Select(static r => r.Value).Should().Equal(2, 1);
        (older.HasNext, older.HasPrevious).Should().Be((true, true));

        var back = await client.GetFromJsonAsync(
            $"{feed}&before={Uri.EscapeDataString(older.StartCursor!)}", Json<Page<ReadingRow>>(), Ct);
        back!.Items.Select(static r => r.Value).Should().Equal(4, 3);

        // A cursor a client made up is a 400, not a silent first page.
        using var forged = await client.GetAsync($"{feed}&after=bm90LWEtY3Vyc29y", Ct);
        forged.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task SpreadsheetExportThenImport_RoundTripsReadingsAndRejectsABrokenRow() {
        using var client = await StartAsync();
        var recordedAt = Yesterday.AddHours(8).UtcDateTime;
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

        using (var scope = host.Services.CreateScope()) {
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
