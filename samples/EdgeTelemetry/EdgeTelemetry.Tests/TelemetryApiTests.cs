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
[Collection(nameof(TelemetryCollection))]
public sealed class TelemetryApiTests(TelemetryHost host) {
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

    // A device sends its own readings only, so a test of readings has a device for each id it needs.
    private async Task SendReadingsAsync(HttpClient client, string deviceId, params ReadingInput[] readings) {
        using var device = await host.CreateDeviceClientAsync(client, deviceId, Ct);
        using var response = await device.PostAsJsonAsync("/readings", readings, Json<ReadingInput[]>(), Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static JsonTypeInfo<T> Json<T>() => (JsonTypeInfo<T>)Wire.GetTypeInfo(typeof(T));

    private async Task<HttpClient> StartAsync() {
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
        await host.ResetAsync(Ct);
        return host.CreateOperatorClient();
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

        // Every operation requires its own permission (ADR-0141): without a credential the caller is anonymous and
        // refused, with the operator key the role holds the permissions of the module.
        using var anonymous = host.CreateClient();
        using var refused = await anonymous.GetAsync("/devices/edge-1/history?metric=temperature&limit=1", Ct);
        refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var wrongKey = new HttpRequestMessage(HttpMethod.Get, "/devices/edge-1/latest?metric=temperature");
        wrongKey.Headers.Add("X-Operator-Key", "not-the-key");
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
            new() { Metric = "temperature", Value = 21.5, RecordedAt = recordedAt },
            new() {
                Metric = "temperature", Value = 23.0, RecordedAt = recordedAt.AddMinutes(30),
                Meta = new ReadingMeta { Unit = "°C", Source = "sensor-a", Quality = 3 }
            },
            new() { Metric = "humidity", Value = 40.0, RecordedAt = recordedAt.AddMinutes(5) }
        ];
        await SendReadingsAsync(client, "edge-2", new ReadingInput { Metric = "temperature", Value = 19.0, RecordedAt = recordedAt });
        using var device = await host.CreateDeviceClientAsync(client, "edge-1", Ct);

        var ingest = await device.PostAsJsonAsync("/readings", batch, Json<ReadingInput[]>(), Ct);
        ingest.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await ingest.Content.ReadFromJsonAsync(Json<IngestResult>(), Ct);
        result!.Written.Should().Be(3);

        // A retransmitted batch is idempotent by constraint: every row hits the hypertable's
        // composite key and ON CONFLICT DO NOTHING inserts nothing.
        var retransmit = await device.PostAsJsonAsync("/readings", batch, Json<ReadingInput[]>(), Ct);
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
        // The snapshot is the schema of a node without a release key. The host under test has one, and with it the tables of
        // Elarion.Devices.Updates.
        string[] updates = [
            "public.elarion_device_releases", "public.elarion_device_rollouts", "public.elarion_device_updates"
        ];
        differences.Where(difference => !updates.Contains(difference.Object)).Should().BeEmpty();
    }

    // Three reads of one screen in one round trip: each result is its own statement's. The name and the presence are Elarion's.
    [Fact]
    public async Task DeviceOverview_ReadsTheInstallationTheCountAndTheLatestReadingsTogether() {
        using var client = await StartAsync();
        await SendReadingsAsync(client, "edge-5",
            new ReadingInput { Metric = "temperature", Value = 11, RecordedAt = DateTimeOffset.UtcNow.AddMinutes(-2) },
            new ReadingInput { Metric = "temperature", Value = 12, RecordedAt = DateTimeOffset.UtcNow.AddMinutes(-1) },
            new ReadingInput { Metric = "humidity", Value = 70, RecordedAt = DateTimeOffset.UtcNow.AddMinutes(-3) });

        var overview = await client.GetFromJsonAsync(
            "/devices/edge-5/overview", Json<GetDeviceOverview.Response>(), Ct);

        overview!.Name.Should().Be("Device edge-5");
        overview.Installation.Place.Should().Be("Cellar");
        overview.Readings.Should().Be(3);
        overview.Latest.Select(reading => (reading.Metric, reading.Value)).Should()
            .Equal(("humidity", 70), ("temperature", 12));
        (await client.GetAsync("/devices/edge-none/overview", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // The installations run on the generated key statements.
    [Fact]
    public async Task Installation_ChangesThroughTheKeyStatementsAndRefusesAStaleVersion() {
        using var client = await StartAsync();
        var registered = await host.RegisterAsync(client, new RegisterDevice.Command {
            DeviceId = "edge-7", Name = "Roof sensor", Place = "Roof", Mount = Mount.Outdoor
        }, Ct);
        (registered.DeviceId, registered.Code.Length > 0).Should().Be(("edge-7", true));
        await DeviceRegistered_IsDeliveredThroughTheOutbox("edge-7", "Roof sensor");

        var change = new ChangeInstallation.Command {
            DeviceId = "edge-7", Place = "Roof (north)", Mount = Mount.Outdoor, IntervalSeconds = 30, Version = 1
        };
        var changed = await client.PostAsJsonAsync("/devices/change", change, Json<ChangeInstallation.Command>(), Ct);
        changed.StatusCode.Should().Be(HttpStatusCode.OK);
        var installation = await changed.Content.ReadFromJsonAsync(Json<InstallationRow>(), Ct);
        // The mount went to the database as its name and came back through the generated mapper.
        installation.Should().Be(new InstallationRow {
            DeviceId = "edge-7", Place = "Roof (north)", Mount = Mount.Outdoor, IntervalSeconds = 30, Version = 2
        });
        (await client.GetFromJsonAsync("/devices/edge-7", Json<InstallationRow>(), Ct))
            .Should().Be(installation);

        // A change from a screen that still shows version 1 is refused, not applied over the first one.
        var stale = await client.PostAsJsonAsync(
            "/devices/change", change with { Place = "Stale" }, Json<ChangeInstallation.Command>(), Ct);
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await stale.Content.ReadAsStringAsync(Ct)).Should().Contain(ErrorCodes.ConcurrencyConflict);

        (await client.GetAsync("/devices/edge-unknown", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Eight registrations of one device at once: one registers it, the others are told that the id is taken, and leave
        // nothing behind.
        var registrations = await Task.WhenAll(Enumerable.Range(0, 8).Select(caller => client.PostAsJsonAsync(
            "/devices", new RegisterDevice.Command { DeviceId = "edge-8", Name = "Gate " + caller, Place = "Gate" },
            Json<RegisterDevice.Command>(), Ct)));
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

    // Paging on the SQL session (spec 0031): a numbered list of the installations and a feed of readings, both over a
    // statement the handler wrote, through the generated HTTP endpoints.
    [Fact]
    public async Task InstallationList_PagesSortsAndFiltersOverTheSqlSession() {
        using var client = await StartAsync();
        foreach (var (id, place, mount) in new[] {
                     ("dev-c", "Cellar", Mount.Indoor), ("dev-a", "Attic", Mount.Outdoor),
                     ("dev-e", "Entrance", Mount.Indoor), ("dev-b", "Barn", Mount.Outdoor),
                     ("dev-d", "Deck", Mount.Indoor)
                 })
            await host.RegisterAsync(client,
                new RegisterDevice.Command { DeviceId = id, Name = id, Place = place, Mount = mount }, Ct);

        var first = await client.GetFromJsonAsync("/devices?size=2", Json<OffsetPage<InstallationRow>>(), Ct);
        first!.Items.Select(static d => d.Place).Should().Equal("Attic", "Barn");
        (first.Total, first.HasNext, first.HasPrevious).Should().Be((5, true, false));

        // Descending by place (a leading + would travel as %2B); the last page holds the one device left.
        var last = await client.GetFromJsonAsync(
            "/devices?page=3&size=2&sort=-place", Json<OffsetPage<InstallationRow>>(), Ct);
        last!.Items.Select(static d => d.Place).Should().Equal("Attic");
        (last.Total, last.HasNext, last.HasPrevious).Should().Be((5, false, true));

        // Two keys: mount, then place descending; the filter counts only what it keeps.
        var byMount = await client.GetFromJsonAsync(
            "/devices?sort=mount,-place&size=10", Json<OffsetPage<InstallationRow>>(), Ct);
        byMount!.Items.Select(static d => d.DeviceId).Should().Equal("dev-e", "dev-d", "dev-c", "dev-b", "dev-a");
        var outdoor = await client.GetFromJsonAsync("/devices?mount=Outdoor", Json<OffsetPage<InstallationRow>>(), Ct);
        outdoor!.Items.Select(static d => d.DeviceId).Should().Equal("dev-a", "dev-b");
        outdoor.Total.Should().Be(2);

        // A key the list does not declare is refused, and the text of it never reached a statement.
        using var refused = await client.GetAsync("/devices?sort=place%3B%20DROP%20TABLE%20installations", Ct);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain("paging.sort_key_unknown");
    }

    [Fact]
    public async Task ReadingFeed_PagesNewestFirstByCursorOverTheSqlSession() {
        using var client = await StartAsync();
        var start = Yesterday.AddHours(12);
        var readings = Enumerable.Range(0, 5)
            .Select(i => new ReadingInput {
                Metric = "temperature", Value = i, RecordedAt = start.AddMinutes(i)
            })
            .Append(new ReadingInput { Metric = "humidity", Value = 99, RecordedAt = start })
            .ToArray();
        await SendReadingsAsync(client, "feed-1", readings);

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
        await SendReadingsAsync(client, "sheet-1",
            new ReadingInput { Metric = "pressure", Value = 1013.25, RecordedAt = recordedAt },
            new ReadingInput { Metric = "pressure", Value = 1009.5, RecordedAt = recordedAt.AddMinutes(10) });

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
