using Elarion.Tests.Connections.Calls;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Serialization;
using Elarion.Devices;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Devices;

/// <summary>What spec 0120 says of contacts, presence, reports and history, for every store (FR-042).</summary>
public abstract class DeviceRegistryContractTests {
    protected static readonly TimeSpan Limit = TimeSpan.FromMinutes(3);

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract Task<IServiceProvider> ServicesAsync();

    private protected async Task<DeviceCaller> CallerAsync(string? tenant = null) {
        return new DeviceCaller(await ServicesAsync(), tenant);
    }

    [Fact]
    public async Task ADevice_IsUnknownUntilItIsHeard_ThenOnline_ThenOffline_ThenOnlineAgain() {
        await using var caller = await CallerAsync();
        var node = PresenceNode.Of(caller);
        var created = await caller.CreateAsync(DeviceKindsUnderTest.Limited);
        created.Presence.Should().Be(DevicePresence.Unknown);

        var pairing = await caller.PairAsync(created.Id, sendToken: false);
        pairing.Device.Presence.Should().Be(DevicePresence.Online);
        pairing.Device.LastSeenAt.Should().Be(caller.Now);
        await node.RunAsync(Limit);
        (await FindAsync(caller, created.Id)).Presence.Should().Be(DevicePresence.Online, "the limit has not passed");
        await node.RunAsync(TimeSpan.FromSeconds(90));
        var offline = await FindAsync(caller, created.Id);
        offline.Presence.Should().Be(DevicePresence.Offline);
        offline.LastSeenAt.Should().Be(pairing.Device.LastSeenAt);

        (await caller.SignsInAsync(created.Id, pairing.Token!)).Should().BeTrue();
        await node.RunAsync(DevicePresenceService.Tick);
        var back = await FindAsync(caller, created.Id);
        back.Presence.Should().Be(DevicePresence.Online);
        back.LastSeenAt.Should().Be(caller.Now - DevicePresenceService.Tick);
        (await KindsAsync(caller, created.Id)).Should().Equal(DeviceHistoryKinds.CameBack, DeviceHistoryKinds.WentOffline,
            DeviceHistoryKinds.Paired, DeviceHistoryKinds.Created);
    }

    // FR-011: never before the limit, although a contact may wait to be written.
    [Fact]
    public async Task ADeviceThatKeepsJustInsideItsLimit_IsNeverOffline() {
        await using var caller = await CallerAsync();
        var node = PresenceNode.Of(caller);
        var pairing = await caller.PairAsync((await caller.CreateAsync(DeviceKindsUnderTest.Limited)).Id, sendToken: false);

        for (var contact = 0; contact < 6; contact++) {
            await node.RunAsync(Limit - DevicePresenceService.Tick);
            (await FindAsync(caller, pairing.Device.Id)).Presence.Should().Be(DevicePresence.Online);
            (await caller.SignsInAsync(pairing.Device.Id, pairing.Token!)).Should().BeTrue();
        }

        (await KindsAsync(caller, pairing.Device.Id)).Should().NotContain(DeviceHistoryKinds.WentOffline);
    }

    [Fact]
    public async Task TheLastContact_IsAtMostThirtySecondsLate() {
        await using var caller = await CallerAsync();
        var node = PresenceNode.Of(caller);
        var pairing = await caller.PairAsync((await caller.CreateAsync(DeviceKindsUnderTest.Limited)).Id, sendToken: false);

        for (var second = 0; second < 120; second += 2) {
            (await caller.SignsInAsync(pairing.Device.Id, pairing.Token!)).Should().BeTrue();
            await node.RunAsync(DevicePresenceService.Tick);
            var late = caller.Now - (await FindAsync(caller, pairing.Device.Id)).LastSeenAt!.Value;
            late.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task ARefusedCredential_IsNoContact() {
        await using var caller = await CallerAsync();
        var node = PresenceNode.Of(caller);
        var pairing = await caller.PairAsync((await caller.CreateAsync(DeviceKindsUnderTest.Limited)).Id, sendToken: false);
        var seen = caller.Now;

        caller.Time.Advance(TimeSpan.FromMinutes(1));
        (await caller.SignsInAsync(pairing.Device.Id, DeviceToken.Create())).Should().BeFalse();
        await caller.Devices.BlockAsync(pairing.Device.Id, Ct);
        (await caller.SignsInAsync(pairing.Device.Id, pairing.Token!)).Should().BeFalse();
        await node.RunAsync(TimeSpan.FromSeconds(30));

        (await FindAsync(caller, pairing.Device.Id)).LastSeenAt.Should().Be(seen);
    }

    [Fact]
    public async Task OnlyAnActiveDeviceOfALimitedKind_HasAPresence() {
        await using var caller = await CallerAsync();
        var node = PresenceNode.Of(caller);
        var free = (await caller.PairAsync((await caller.CreateAsync("greenhouse.free")).Id)).Device;
        var blocked = (await caller.PairAsync((await caller.CreateAsync(DeviceKindsUnderTest.Limited)).Id)).Device;
        var retired = (await caller.PairAsync((await caller.CreateAsync(DeviceKindsUnderTest.Limited)).Id)).Device;

        (await caller.Devices.BlockAsync(blocked.Id, Ct)).Value.Presence.Should().Be(DevicePresence.Unknown);
        (await caller.Devices.RetireAsync(retired.Id, Ct)).Value.Presence.Should().Be(DevicePresence.Unknown);
        await node.RunAsync(Limit * 2);

        foreach (var id in new[] { free.Id, blocked.Id, retired.Id }) {
            (await FindAsync(caller, id)).Presence.Should().Be(DevicePresence.Unknown);
            (await KindsAsync(caller, id)).Should().NotContain(DeviceHistoryKinds.WentOffline);
        }
    }

    // A replaced credential is a contact, so it ends the silence as any other does: with an entry and an event.
    [Fact]
    public async Task PairingAnOfflineDeviceAgain_BringsItBack() {
        await using var caller = await CallerAsync();
        var node = PresenceNode.Of(caller);
        var device = (await caller.PairAsync((await caller.CreateAsync(DeviceKindsUnderTest.Limited)).Id)).Device;
        await node.RunAsync(Limit + TimeSpan.FromSeconds(90));

        await caller.PairAsync(device.Id);
        await node.RunAsync(DevicePresenceService.Tick);

        (await FindAsync(caller, device.Id)).Presence.Should().Be(DevicePresence.Online);
        (await KindsAsync(caller, device.Id)).Should().Equal(DeviceHistoryKinds.CameBack, DeviceHistoryKinds.Paired,
            DeviceHistoryKinds.WentOffline, DeviceHistoryKinds.Paired, DeviceHistoryKinds.Created);
    }

    // FR-013: its time blocked does not count as silence.
    [Fact]
    public async Task Unblocking_StartsTheTimeAnew() {
        await using var caller = await CallerAsync();
        var node = PresenceNode.Of(caller);
        var device = (await caller.PairAsync((await caller.CreateAsync(DeviceKindsUnderTest.Limited)).Id)).Device;
        await caller.Devices.BlockAsync(device.Id, Ct);
        await node.RunAsync(Limit * 2);

        (await caller.Devices.UnblockAsync(device.Id, Ct)).Value.Presence.Should().Be(DevicePresence.Unknown);
        await node.RunAsync(Limit);
        (await FindAsync(caller, device.Id)).Presence.Should().Be(DevicePresence.Unknown);
        await node.RunAsync(TimeSpan.FromSeconds(90));
        (await FindAsync(caller, device.Id)).Presence.Should().Be(DevicePresence.Offline);
    }

    // FR-012: a node that has just started, and one that could not listen, give a device its whole time again.
    [Fact]
    public async Task ANodeThatWasAway_JudgesNobodyBeforeTheFullLimit() {
        await using var caller = await CallerAsync();
        var device = (await caller.PairAsync((await caller.CreateAsync(DeviceKindsUnderTest.Limited)).Id)).Device;
        caller.Time.Advance(TimeSpan.FromHours(2));

        var node = PresenceNode.Of(caller);
        await node.RunAsync(Limit);
        (await FindAsync(caller, device.Id)).Presence.Should().Be(DevicePresence.Online);
        caller.Time.Advance(TimeSpan.FromHours(2));
        await node.RunAsync(Limit);
        (await FindAsync(caller, device.Id)).Presence.Should().Be(DevicePresence.Online, "the machine was suspended");
        await node.RunAsync(TimeSpan.FromSeconds(90));
        (await FindAsync(caller, device.Id)).Presence.Should().Be(DevicePresence.Offline);
    }

    [Fact]
    public async Task Devices_AreFoundByPresenceVersionAndText() {
        await using var caller = await CallerAsync();
        var node = PresenceNode.Of(caller);
        var tag = Guid.CreateVersion7().ToString("N");
        var chip = "chip_" + tag;
        var silent = await PairAsync($"{tag} Nord 100%", chip);
        var pending = (await caller.Devices.CreateAsync(
            new DeviceCreateOptions { Kind = DeviceKindsUnderTest.Limited, Name = tag + " pending" }, Ct)).Value;
        await node.RunAsync(Limit + TimeSpan.FromSeconds(90));
        var online = await PairAsync($"{tag} Süd 1000", null);
        (await caller.Devices.ReportAsync(online.Id, new DeviceReport { SoftwareVersion = tag }, Ct)).IsSuccess.Should().BeTrue();

        (await IdsAsync(new DeviceQuery { Search = tag, Presence = DevicePresence.Offline })).Should().Equal(silent.Id);
        (await IdsAsync(new DeviceQuery { Search = tag, Presence = DevicePresence.Online })).Should().Equal(online.Id);
        (await IdsAsync(new DeviceQuery { Search = tag, Presence = DevicePresence.Unknown })).Should().Equal(pending.Id);
        (await IdsAsync(new DeviceQuery { SoftwareVersion = tag })).Should().Equal(online.Id);
        (await IdsAsync(new DeviceQuery { Search = tag.ToUpperInvariant() })).Should().BeEquivalentTo(
            [silent.Id, pending.Id, online.Id]);
        (await IdsAsync(new DeviceQuery { Search = tag + " nord 100%" })).Should().Equal(silent.Id);
        (await IdsAsync(new DeviceQuery { Search = tag + " Süd 100%" })).Should().BeEmpty("% is a character like any other");
        (await IdsAsync(new DeviceQuery { Search = "CHIP_" + tag })).Should().Equal(silent.Id);
        (await IdsAsync(new DeviceQuery { Search = "chipX" + tag })).Should().BeEmpty();
        (await IdsAsync(new DeviceQuery { Search = "chip\\" + tag })).Should().BeEmpty();
        (await IdsAsync(new DeviceQuery { Search = online.Id.ToUpperInvariant() })).Should().Equal(online.Id);

        async Task<Device> PairAsync(string name, string? hardwareId) {
            var created = (await caller.Devices.CreateAsync(
                new DeviceCreateOptions { Kind = DeviceKindsUnderTest.Limited, Name = name }, Ct)).Value;
            return (await caller.PairAsync(created.Id, hardwareId: hardwareId)).Device;
        }

        async Task<string[]> IdsAsync(DeviceQuery query) {
            return [.. (await caller.Devices.ListAsync(query with { Limit = 100 }, Ct)).Items.Select(static device => device.Id)];
        }
    }

    [Fact]
    public async Task AReport_ChangesWhatItNames_AndNothingElse() {
        await using var caller = await CallerAsync();
        var device = await caller.InStateAsync(DeviceState.Active);

        (await ReportAsync(new DeviceReport {
            SoftwareVersion = "2.4.0", HardwareModel = "esp32-c3", ProtocolVersion = "1", RestartReason = "power on",
            Uptime = TimeSpan.FromMinutes(5)
        })).Should().BeNull();
        var started = caller.Now - TimeSpan.FromMinutes(5);
        (await ReportAsync(new DeviceReport { SoftwareVersion = "2.4.1" })).Should().BeNull();

        var read = await FindAsync(caller, device.Id);
        read.SoftwareVersion.Should().Be("2.4.1");
        read.HardwareModel.Should().Be("esp32-c3");
        read.ProtocolVersion.Should().Be("1");
        read.RestartReason.Should().Be("power on");
        read.StartedAt.Should().Be(started);
        (await caller.Devices.GetStatusAsync<JsonElement>(device.Id, Ct)).Should().BeNull();

        async Task<string?> ReportAsync(DeviceReport report) {
            var result = await caller.Devices.ReportAsync(device.Id, report, Ct);
            return result.IsSuccess ? null : result.Error.Code;
        }
    }

    [Fact]
    public async Task AReport_IsAContact() {
        await using var caller = await CallerAsync();
        var node = PresenceNode.Of(caller);
        var device = await caller.InStateAsync(DeviceState.Active);
        caller.Time.Advance(TimeSpan.FromMinutes(1));
        await caller.Devices.ReportAsync(device.Id, new DeviceReport(), Ct);
        var at = caller.Now;

        await node.RunAsync(DevicePresenceService.Tick);

        (await FindAsync(caller, device.Id)).LastSeenAt.Should().Be(at);
    }

    [Fact]
    public async Task AStatus_IsReplacedAsAWhole_AndReadInItsType() {
        await using var caller = await CallerAsync();
        var device = (await caller.PairAsync((await caller.CreateAsync(DeviceKindsUnderTest.Limited)).Id)).Device;

        await caller.Devices.ReportAsync(device.Id, new DeviceReport { Status = new ValveState { Open = true, Pressure = 2 } }, Ct);
        caller.Time.Advance(TimeSpan.FromSeconds(5));
        await caller.Devices.ReportAsync(device.Id, new DeviceReport { Status = new ValveState { Open = false } }, Ct);
        var at = caller.Now;
        caller.Time.Advance(TimeSpan.FromSeconds(5));
        await caller.Devices.ReportAsync(device.Id, new DeviceReport { SoftwareVersion = "2" }, Ct);

        var status = (await caller.Devices.GetStatusAsync<ValveState>(device.Id, Ct))!;
        status.Value.Should().Be(new ValveState { Open = false });
        status.ReportedAt.Should().Be(at);

        // As it came over a wire, with a member the type does not know.
        var sent = JsonDocument.Parse("""{"open":true,"newer":"\u0000"}""").RootElement;
        (await caller.Devices.ReportAsync(device.Id, new DeviceReport { Status = sent }, Ct)).IsSuccess.Should().BeTrue();
        (await caller.Devices.GetStatusAsync<ValveState>(device.Id, Ct))!.Value.Open.Should().BeTrue();
        (await caller.Devices.GetStatusAsync<JsonElement>(device.Id, Ct))!.Value.GetProperty("newer").GetString()
            .Should().Be("\0");
    }

    [Fact]
    public async Task AStatusThatIsNone_IsRefused_AndTheEarlierOneStays() {
        await using var caller = await CallerAsync();
        var device = (await caller.PairAsync((await caller.CreateAsync(DeviceKindsUnderTest.Limited)).Id)).Device;
        var undeclared = await caller.InStateAsync(DeviceState.Active);
        await caller.Devices.ReportAsync(device.Id, new DeviceReport { Status = new ValveState { Open = true } }, Ct);

        foreach (var json in new[] { "[1]", "1", "null", """{"open":"maybe"}""", Padded(16 * 1024 + 1) })
            (await caller.Devices.ReportAsync(device.Id, new DeviceReport { Status = Parse(json) }, Ct)).Error!.Code
                .Should().Be(DeviceErrorCodes.StatusInvalid, json[..Math.Min(json.Length, 40)]);
        await caller.Awaiting(c => c.Devices.ReportAsync(device.Id, new DeviceReport { Status = new OtherState() }, Ct).AsTask())
            .Should().ThrowAsync<ArgumentException>();

        (await caller.Devices.GetStatusAsync<ValveState>(device.Id, Ct))!.Value.Open.Should().BeTrue();
        (await caller.Devices.ReportAsync(undeclared.Id, new DeviceReport { Status = Parse(Padded(16 * 1024)) }, Ct))
            .IsSuccess.Should().BeTrue();
        (await caller.Devices.ReportAsync(undeclared.Id, new DeviceReport { Status = new OtherState() }, Ct))
            .IsSuccess.Should().BeTrue("nobody declared this kind");

        static string Padded(int bytes) {
            return $$"""{"a":"{{new string('x', bytes - 8)}}"}""";
        }
    }

    [Theory]
    [InlineData(DeviceState.Pending)]
    [InlineData(DeviceState.Blocked)]
    [InlineData(DeviceState.Retired)]
    public async Task ADeviceThatIsNotActive_ReportsNothing(DeviceState state) {
        await using var caller = await CallerAsync();
        var device = await caller.InStateAsync(state);

        var result = await caller.Devices.ReportAsync(device.Id, new DeviceReport { SoftwareVersion = "2" }, Ct);

        result.Error!.Code.Should().Be(DeviceErrorCodes.State);
        (await FindAsync(caller, device.Id)).SoftwareVersion.Should().BeNull();
        (await caller.Devices.ReportAsync("nobody", new DeviceReport(), Ct)).Error!.Code.Should().Be(DeviceErrorCodes.NotFound);
    }

    [Fact]
    public async Task AReportOutsideItsBounds_IsRefusedAsAWhole() {
        await using var caller = await CallerAsync();
        var device = await caller.InStateAsync(DeviceState.Active);
        DeviceReport[] wrong = [
            new() { SoftwareVersion = new string('1', 65) }, new() { HardwareModel = new string('1', 65) },
            new() { ProtocolVersion = new string('1', 65) }, new() { SoftwareVersion = "1\0" },
            new() { RestartReason = new string('r', 201) }, new() { Uptime = TimeSpan.FromSeconds(-1) },
            new() { Uptime = TimeSpan.MaxValue }, Of(new DeviceReportEntry { Kind = "Sensor" }),
            Of(new DeviceReportEntry { Kind = new string('a', 65) }), Of(new DeviceReportEntry { Kind = "" }),
            Of(new DeviceReportEntry { Kind = "a", Message = new string('m', 501) }),
            Of(new DeviceReportEntry { Kind = "a", Key = new string('k', 65) }), Of(new DeviceReportEntry { Kind = "a", Key = "" }),
            Of(new DeviceReportEntry { Kind = "a", Data = Parse("[1]") }),
            Of(new DeviceReportEntry { Kind = "a", Data = Parse($$"""{"a":"{{new string('x', 4 * 1024)}}"}""") })
        ];

        foreach (var report in wrong)
            (await caller.Devices.ReportAsync(device.Id, report with { ProtocolVersion = report.ProtocolVersion ?? "9" }, Ct))
                .Error!.Code.Should().Be(DeviceErrorCodes.ReportInvalid);

        (await FindAsync(caller, device.Id)).ProtocolVersion.Should().BeNull();
        (await KindsAsync(caller, device.Id)).Should().Equal(DeviceHistoryKinds.Paired, DeviceHistoryKinds.Created);

        static DeviceReport Of(DeviceReportEntry entry) {
            return new DeviceReport { Entries = [new DeviceReportEntry { Kind = "fine" }, entry] };
        }
    }

    [Fact]
    public async Task ADevicesEntries_KeepBothTimes_AndAKeyIsStoredOnce() {
        await using var caller = await CallerAsync();
        var device = await caller.InStateAsync(DeviceState.Active);
        var other = await caller.InStateAsync(DeviceState.Active);
        var failed = new DeviceReportEntry {
            Kind = "sensor.failed", Message = "no answer", Key = "boot-7:1", Data = Parse("""{"address":68}"""),
            At = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(2))
        };
        var report = new DeviceReport { Entries = [failed, failed, new DeviceReportEntry { Kind = "valve.stuck" }] };

        await caller.Devices.ReportAsync(device.Id, report, Ct);
        await caller.Devices.ReportAsync(device.Id, new DeviceReport { Entries = [failed] }, Ct);
        await caller.Devices.ReportAsync(other.Id, new DeviceReport { Entries = [failed] }, Ct);

        var entries = (await caller.Devices.ListHistoryAsync(device.Id, cancellationToken: Ct)).Items;
        entries.Select(static entry => entry.Kind).Should().Equal("valve.stuck", "sensor.failed", DeviceHistoryKinds.Paired,
            DeviceHistoryKinds.Created);
        var entry = entries[1];
        entry.Source.Should().Be(DeviceHistorySource.Device);
        entry.At.Should().Be(caller.Now);
        entry.DeviceAt.Should().Be(failed.At);
        entry.Message.Should().Be("no answer");
        entry.Data!.Value.GetProperty("address").GetInt32().Should().Be(68);
        (await KindsAsync(caller, other.Id)).Should().Contain("sensor.failed");
    }

    [Fact]
    public async Task ARestart_IsOneEntry() {
        await using var caller = await CallerAsync();
        var device = await caller.InStateAsync(DeviceState.Active);

        await ReportAsync(TimeSpan.FromMinutes(1));
        for (var minute = 0; minute < 10; minute++) {
            caller.Time.Advance(TimeSpan.FromMinutes(1));
            // Its clock is slow, and some reports take a while to arrive.
            await ReportAsync(TimeSpan.FromMinutes(minute + 2) - TimeSpan.FromSeconds(minute % 3 * 4));
        }

        await ReportAsync(null);
        Restarts().Should().BeEmpty();

        caller.Time.Advance(TimeSpan.FromMinutes(1));
        await ReportAsync(TimeSpan.FromSeconds(30), "brownout");
        caller.Time.Advance(TimeSpan.FromMinutes(1));
        await ReportAsync(TimeSpan.FromSeconds(90), "brownout");
        Restarts().Should().Equal("brownout");
        (await FindAsync(caller, device.Id)).StartedAt.Should().Be(caller.Now - TimeSpan.FromSeconds(90));

        async Task ReportAsync(TimeSpan? uptime, string? reason = null) {
            (await caller.Devices.ReportAsync(device.Id, new DeviceReport { Uptime = uptime, RestartReason = reason }, Ct))
                .IsSuccess.Should().BeTrue();
        }

        IEnumerable<string?> Restarts() {
            return caller.Devices.ListHistoryAsync(device.Id, cancellationToken: Ct).AsTask().GetAwaiter().GetResult().Items
                .Where(static entry => entry.Kind == DeviceHistoryKinds.Restarted).Select(static entry => entry.Message);
        }
    }

    // A new start within the time a slow network may add.
    [Fact]
    public async Task AFastBootLoop_IsSeen_AndARepeatedReportIsNone() {
        await using var caller = await CallerAsync();
        var device = await caller.InStateAsync(DeviceState.Active);
        foreach (var milliseconds in new[] { 3000, 2900, 2900, 2500 }) {
            await caller.Devices.ReportAsync(device.Id, new DeviceReport { Uptime = TimeSpan.FromMilliseconds(milliseconds) }, Ct);
            caller.Time.Advance(TimeSpan.FromSeconds(4));
        }

        (await KindsAsync(caller, device.Id)).Count(static kind => kind == DeviceHistoryKinds.Restarted).Should().Be(2);
    }

    [Fact]
    public async Task ADeviceThatReportsWithoutEnd_FillsNoTable() {
        await using var caller = await CallerAsync();
        var device = await caller.InStateAsync(DeviceState.Active);
        var dropped = 0;

        for (var report = 0; report < 10; report++) dropped += await ReportAsync(25);
        dropped.Should().Be(150);
        var kinds = await KindsAsync(caller, device.Id);
        kinds.Count(static kind => kind == "noise").Should().Be(100);
        kinds.Count(static kind => kind == DeviceHistoryKinds.EntriesDropped).Should().Be(1);

        caller.Time.Advance(TimeSpan.FromMinutes(61));
        (await ReportAsync(25)).Should().Be(0);

        async Task<int> ReportAsync(int entries) {
            return (await caller.Devices.ReportAsync(device.Id, new DeviceReport {
                Entries = [.. Enumerable.Repeat(new DeviceReportEntry { Kind = "noise" }, entries)]
            }, Ct)).Value.DroppedEntries;
        }
    }

    [Fact]
    public async Task ABootLoop_FillsNoTableEither() {
        await using var caller = await CallerAsync();
        var device = await caller.InStateAsync(DeviceState.Active);

        for (var boot = 0; boot < 150; boot++) {
            await caller.Devices.ReportAsync(device.Id, new DeviceReport { Uptime = TimeSpan.FromSeconds(1) }, Ct);
            caller.Time.Advance(TimeSpan.FromSeconds(15));
        }

        (await KindsAsync(caller, device.Id)).Count(static kind => kind == DeviceHistoryKinds.Restarted).Should().Be(100);
    }

    [Fact]
    public async Task WhatOperatorsDo_IsInTheHistory() {
        await using var caller = await CallerAsync();
        var chip = "chip-" + Guid.CreateVersion7().ToString("N");
        var known = await caller.CreateAsync();
        await caller.PairAsync(known.Id, hardwareId: chip);
        var device = await caller.CreateAsync();
        var code = await caller.IssueAsync(device.Id);
        (await caller.Devices.PairAsync(new DevicePairingRequest { Code = code.Code, HardwareId = chip }, Ct)).IsSuccess
            .Should().BeFalse();
        await caller.Devices.RenameAsync(device.Id, "South 1", Ct);
        await caller.Devices.RenameAsync(device.Id, "South 1", Ct);
        await caller.PairAsync(device.Id);
        await caller.Devices.BlockAsync(device.Id, Ct);
        await caller.Devices.BlockAsync(device.Id, Ct);
        await caller.Devices.UnblockAsync(device.Id, Ct);
        await caller.Devices.RetireAsync(device.Id, Ct);

        var entries = (await caller.Devices.ListHistoryAsync(device.Id, cancellationToken: Ct)).Items;
        entries.Select(static entry => (entry.Kind, entry.Message)).Should().Equal(
            (DeviceHistoryKinds.Retired, null), (DeviceHistoryKinds.Unblocked, null), (DeviceHistoryKinds.Blocked, null),
            (DeviceHistoryKinds.Paired, null), (DeviceHistoryKinds.Renamed, device.Name),
            (DeviceHistoryKinds.Refused, known.Id), (DeviceHistoryKinds.Created, null));
        entries.Should().OnlyContain(static entry => entry.Source == DeviceHistorySource.Elarion);
    }

    [Fact]
    public async Task History_IsReadInPages_AndDeletedAfterItsTime() {
        await using var caller = await CallerAsync();
        var node = PresenceNode.Of(caller);
        var device = await caller.InStateAsync(DeviceState.Active);
        await AddAsync("first", "second", "third");

        var newest = await caller.Devices.ListHistoryAsync(device.Id, new DeviceHistoryQuery { Limit = 2 }, Ct);
        await AddAsync("fourth");
        var next = await caller.Devices.ListHistoryAsync(device.Id, new DeviceHistoryQuery { Limit = 2, Before = newest.Next }, Ct);
        var last = await caller.Devices.ListHistoryAsync(device.Id, new DeviceHistoryQuery { Limit = 2, Before = next.Next }, Ct);
        newest.Items.Select(static entry => entry.Kind).Should().Equal("third", "second");
        next.Items.Select(static entry => entry.Kind).Should().Equal("first", DeviceHistoryKinds.Paired);
        last.Items.Select(static entry => entry.Kind).Should().Equal(DeviceHistoryKinds.Created);
        last.Next.Should().BeNull();

        caller.Time.Advance(TimeSpan.FromDays(89));
        await node.RunAsync(DevicePresenceService.Tick);
        (await KindsAsync(caller, device.Id)).Should().HaveCount(6);
        await AddAsync("fresh");
        caller.Time.Advance(TimeSpan.FromDays(2));
        await node.RunAsync(TimeSpan.FromSeconds(30));
        (await KindsAsync(caller, device.Id)).Should().Equal("fresh");

        async Task AddAsync(params string[] kinds) {
            foreach (var kind in kinds)
                await caller.Devices.ReportAsync(device.Id, new DeviceReport { Entries = [new DeviceReportEntry { Kind = kind }] }, Ct);
        }
    }

    [Fact]
    public async Task AnotherTenantsDevice_CannotBeReadOrReported() {
        await using var acme = await CallerAsync("acme-" + Guid.CreateVersion7().ToString("N"));
        await using var other = await CallerAsync("other");
        var device = await acme.InStateAsync(DeviceState.Active);
        await acme.Devices.ReportAsync(device.Id, new DeviceReport { Status = Parse("{}"), SoftwareVersion = device.Id }, Ct);

        (await other.Devices.ReportAsync(device.Id, new DeviceReport(), Ct)).Error!.Code.Should().Be(DeviceErrorCodes.NotFound);
        (await other.Devices.GetStatusAsync<JsonElement>(device.Id, Ct)).Should().BeNull();
        (await other.Devices.ListHistoryAsync(device.Id, cancellationToken: Ct)).Items.Should().BeEmpty();
        (await other.Devices.ListAsync(new DeviceQuery { SoftwareVersion = device.Id }, Ct)).Items.Should().BeEmpty();
        (await acme.Devices.GetStatusAsync<JsonElement>(device.Id, Ct)).Should().NotBeNull();
    }

    private static JsonElement Parse(string json) {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private protected static async Task<Device> FindAsync(DeviceCaller caller, string deviceId) {
        return (await caller.Devices.FindAsync(deviceId, Ct))!;
    }

    private protected static async Task<string[]> KindsAsync(DeviceCaller caller, string deviceId) {
        return [
            .. (await caller.Devices.ListHistoryAsync(deviceId, new DeviceHistoryQuery { Limit = 200 }, Ct)).Items
            .Select(static entry => entry.Kind)
        ];
    }
}

/// <summary>The kinds the registry tests declare, as a module's generated registration would.</summary>
internal static class DeviceKindsUnderTest {
    /// <summary>A kind whose devices may be silent for three minutes.</summary>
    public const string Limited = "test.limited";

    /// <summary>A kind with a configuration, which <see cref="ValveSettingsSource"/> answers, and with commands.</summary>
    public const string Configured = "test.configured";

    public static IServiceCollection Add(IServiceCollection services) {
        services.AddSingleton(new DeviceKindDescriptor {
            Name = Configured, Type = typeof(OtherState), StatusType = typeof(ValveState),
            Configuration = DeviceConfigurationDescriptor.For<ValveSettingsSource, ValveSettings>()
        });
        services.AddScoped<ValveSettingsSource>();
        services.AddSingleton<ValveContents>();
        services.AddSingleton(new DeviceCommandDescriptor {
            Name = "open", Kind = Configured, Type = typeof(OpenValve), Expires = TimeSpan.FromMinutes(2),
            RunsFor = TimeSpan.FromMinutes(10)
        });
        services.AddSingleton(new DeviceCommandDescriptor {
            Name = "blink", Kind = Configured, Type = typeof(Blink), Expires = TimeSpan.FromMinutes(2),
            RunsFor = TimeSpan.FromMinutes(10), Replace = true
        });
        services.AddSingleton(new DeviceKindDescriptor {
            Name = Limited, Type = typeof(ValveState), StatusType = typeof(ValveState), OfflineAfter = TimeSpan.FromMinutes(3)
        });
        return services.ConfigureElarionJson(static options =>
            options.TypeInfoResolvers.Add(DeviceTestJsonContext.Default));
    }
}

internal sealed record ValveState {
    public bool Open { get; init; }

    public double? Pressure { get; init; }
}

internal sealed record OtherState {
    public int Level { get; init; }
}

internal sealed record ValveSettings {
    public required string Text { get; init; }
}

internal sealed record OpenValve : IDeviceCommand<OtherState, ValveOpened> {
    public int Percent { get; init; }

    public string? Note { get; init; }
}

internal sealed record ValveOpened {
    public required int Percent { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Log { get; init; }
}

internal sealed record Blink : IDeviceCommand<OtherState>;

/// <summary>What <see cref="ValveSettingsSource"/> answers, by the id of the device: "on" unless a test sets it.</summary>
internal sealed class ValveContents {
    private readonly ConcurrentDictionary<string, Func<IServiceProvider, Result<ValveSettings>>> _answers = new();

    public void Set(string deviceId, Func<IServiceProvider, Result<ValveSettings>> answer) {
        _answers[deviceId] = answer;
    }

    public void Set(string deviceId, string text) {
        Set(deviceId, _ => new ValveSettings { Text = text });
    }

    public Result<ValveSettings> Get(IServiceProvider services, string deviceId) {
        return _answers.TryGetValue(deviceId, out var answer) ? answer(services) : new ValveSettings { Text = "on" };
    }
}

internal sealed class ValveSettingsSource(ValveContents contents, IServiceProvider services)
    : IDeviceConfigurationSource<ValveSettings> {
    public ValueTask<Result<ValveSettings>> GetAsync(DeviceIdentity device, CancellationToken ct) {
        return ValueTask.FromResult(contents.Get(services, device.Id));
    }
}

// Web: the .NET client uses this context as it is, and the wire is camel case.
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ValveState))]
[JsonSerializable(typeof(OtherState))]
[JsonSerializable(typeof(ValveSettings))]
[JsonSerializable(typeof(OpenValve))]
[JsonSerializable(typeof(ValveOpened))]
[JsonSerializable(typeof(Blink))]
[JsonSerializable(typeof(ReadValve))]
[JsonSerializable(typeof(ValveReading))]
internal sealed partial class DeviceTestJsonContext : JsonSerializerContext;

/// <summary>A node's presence loop, one tick after the other by the test's clock.</summary>
internal sealed class PresenceNode(DevicePresenceService service, FakeTimeProvider time) {
    /// <summary>A node that starts now, on the contacts of the caller's host.</summary>
    public static PresenceNode Of(DeviceCaller caller) {
        return Of(caller.Services.GetRequiredService<IServiceProvider>(), caller.Time);
    }

    public static PresenceNode Of(IServiceProvider services, FakeTimeProvider time) {
        return new PresenceNode(new DevicePresenceService(services,
            services.GetRequiredService<DeviceContacts>(), services.GetRequiredService<DeviceKinds>(),
            services.GetRequiredService<DeviceOptions>(), time, NullLogger<DevicePresenceService>.Instance), time);
    }

    /// <summary>Runs it for <paramref name="duration"/>.</summary>
    public async Task RunAsync(TimeSpan duration) {
        await service.RunOnceAsync(TestContext.Current.CancellationToken);
        for (var end = time.GetUtcNow() + duration; time.GetUtcNow() < end;) {
            time.Advance(DevicePresenceService.Tick);
            await service.RunOnceAsync(TestContext.Current.CancellationToken);
        }
    }
}

/// <summary>The registry's contract in memory.</summary>
public sealed class InMemoryDeviceRegistryTests : DeviceRegistryContractTests, IAsyncDisposable {
    private readonly ServiceProvider _services = DeviceKindsUnderTest.Add(new ServiceCollection()
            .AddSingleton<TimeProvider>(DeviceClock.Create())
            .AddSingleton<ITenantResolver, NoTenantResolver>()
            .AddElarionTenantScoping()
            .AddElarionInMemoryDevices())
        .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

    protected override Task<IServiceProvider> ServicesAsync() {
        return Task.FromResult<IServiceProvider>(_services);
    }

    public ValueTask DisposeAsync() {
        return _services.DisposeAsync();
    }
}

/// <summary>The registry's contract on PostgreSQL, on a host that is one node and writes the contacts seldom (ADR-0322).</summary>
[Trait("Category", "Integration")]
public sealed class OneNodeDeviceRegistryTests(PostgreSqlDevicesFixture fixture)
    : DeviceRegistryContractTests, IClassFixture<PostgreSqlDevicesFixture>, IAsyncDisposable {
    private StoreTestHost? _host;

    protected override async Task<IServiceProvider> ServicesAsync() {
        _host ??= await fixture.CreateHostAsync(StoreHost.Sql, static services =>
            services.AddElarionNodeHints(static options => options.SeveralNodes = false));
        return _host.Services;
    }

    public async ValueTask DisposeAsync() {
        if (_host is not null) await _host.DisposeAsync();
    }
}

/// <summary>The registry's contract on PostgreSQL.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlDeviceRegistryTests(PostgreSqlDevicesFixture fixture)
    : DeviceRegistryContractTests, IClassFixture<PostgreSqlDevicesFixture> {
    protected override async Task<IServiceProvider> ServicesAsync() {
        return (await fixture.GetHostAsync(StoreHost.Sql)).Services;
    }
}
