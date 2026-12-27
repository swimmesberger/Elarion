using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Devices;
using Elarion.Devices.Updates;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Devices;

/// <summary>Spec 0131 on PostgreSQL: releases, and what a rollout offers to whom.</summary>
[Trait("Category", "Integration")]
public sealed class DeviceUpdatesTests(DeviceUpdatesFixture fixture) : IClassFixture<DeviceUpdatesFixture> {
    private const string Kind = DeviceKindsUnderTest.Configured;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DeviceBuild Build => fixture.Build;

    // FR-001, FR-004, FR-005.
    [Fact]
    public async Task ARelease_IsKeptAsTheBuildMadeIt_AndIsRefusedWhenAnythingDoesNotFit() {
        await using var fleet = await FleetAsync();
        var good = Build.Release(5, models: ["valve-r3"]);
        using var other = new DeviceBuild();

        var added = (await fleet.Releases.AddAsync(good, Ct)).Value;

        added.Should().BeEquivalentTo(new { Kind, Version = "1.5.0", Number = 5L, Models = new[] { "valve-r3" }, Size = 10 });
        (await fleet.Releases.ListAsync(Kind, Ct)).Value.Should().ContainSingle().Which.Should().BeEquivalentTo(added);
        (await fleet.Releases.ListAsync("other", Ct)).Value.Should().BeEmpty();
        (await RefusalAsync(other.Release(6))).Should().Be(DeviceUpdateErrorCodes.SignatureInvalid);
        (await RefusalAsync(good with { Signature = new byte[] { 1, 2, 3 } })).Should().Be(DeviceUpdateErrorCodes.SignatureInvalid);
        (await RefusalAsync(Build.Release(6) with { Image = new byte[11] })).Should().Be(DeviceUpdateErrorCodes.ReleaseInvalid);
        (await RefusalAsync(Build.Release(6, image: new byte[8 * 1024 * 1024 + 1]))).Should().Be(DeviceUpdateErrorCodes.ReleaseInvalid);
        (await RefusalAsync(Build.Release(6, "nobody.declared"))).Should().Be(DeviceUpdateErrorCodes.ReleaseInvalid);
        (await RefusalAsync(Build.Sign("{}", [1]))).Should().Be(DeviceUpdateErrorCodes.ReleaseInvalid);
        (await RefusalAsync(good)).Should().Be(DeviceUpdateErrorCodes.ReleaseExists);
        (await RefusalAsync(Build.Release(5, version: "2.0.0"))).Should().Be(DeviceUpdateErrorCodes.ReleaseExists);
        (await RefusalAsync(Build.Release(6, version: "1.5.0"))).Should().Be(DeviceUpdateErrorCodes.ReleaseExists);

        async Task<string> RefusalAsync(DeviceReleaseUpload upload) {
            return (await fleet.Releases.AddAsync(upload, Ct)).Error.Code;
        }
    }

    // FR-008, FR-014, FR-016, FR-017.
    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task TheFirstDevices_ReturnWithTheRelease_BeforeTheOthersAreOfferedIt(StoreHost kind) {
        await using var fleet = await FleetAsync(kind);
        var (a, b, c) = (await fleet.DeviceAsync(), await fleet.DeviceAsync(), await fleet.DeviceAsync());
        var rollout = await fleet.StartAsync(2, new DeviceRolloutOptions { First = 2, AtOnce = 1 });

        var offer = await fleet.NextAsync(a);
        offer!.Id.Should().Be(rollout.Release.Id);
        offer.Manifest.Should().Be(Build.Release(2).Manifest);
        (await fleet.NextAsync(a))!.Id.Should().Be(offer.Id, "it still runs the old version");
        (await fleet.NextAsync(b)).Should().BeNull("one at a time");
        (await fleet.ReturnsAsync(a, "1.2.0")).Should().BeNull();
        (await fleet.NextAsync(b)).Should().NotBeNull();
        (await fleet.NextAsync(c)).Should().BeNull("the first two are not both back");
        (await fleet.ProgressAsync(rollout)).Should().Be(new DeviceRolloutProgress { Updating = 1, Updated = 1, Failed = 0, Others = 2 });
        await fleet.ReturnsAsync(b, "1.2.0");
        (await fleet.NextAsync(c)).Should().NotBeNull();
        await fleet.ReturnsAsync(c, "1.2.0");

        (await fleet.ProgressAsync(rollout)).Should().Be(new DeviceRolloutProgress { Updating = 0, Updated = 3, Failed = 0, Others = 0 });
        (await fleet.HistoryAsync(a)).Should().Equal("update.offered 1.2.0", "update.succeeded 1.2.0");
    }

    [Fact]
    public async Task NamedFirstDevices_AreFirst_AndABlockedOneIsNotWaitedFor() {
        await using var fleet = await FleetAsync();
        var (a, b, c) = (await fleet.DeviceAsync(), await fleet.DeviceAsync(), await fleet.DeviceAsync());
        (await fleet.TryStartAsync(2, new DeviceRolloutOptions { FirstDevices = [a, "nobody"] })).Error.Code
            .Should().Be(DeviceUpdateErrorCodes.RolloutInvalid);
        var rollout = await fleet.StartAsync(2, new DeviceRolloutOptions { FirstDevices = [a, b, a] });
        rollout.Options.FirstDevices.Should().Equal(a, b);

        (await fleet.NextAsync(c)).Should().BeNull();
        (await fleet.NextAsync(a)).Should().NotBeNull();
        await fleet.ReturnsAsync(a, "1.2.0");
        (await fleet.NextAsync(c)).Should().BeNull("b is not back");
        await fleet.Caller.Devices.BlockAsync(b, Ct);
        (await fleet.NextAsync(c)).Should().NotBeNull();
    }

    // FR-012.
    [Fact]
    public async Task ADeviceThatWasOff_IsOfferedTheNewestAlone_AndNeverAnOlderOne() {
        await using var fleet = await FleetAsync();
        var (late, newer, other) = (await fleet.DeviceAsync(), await fleet.DeviceAsync(), await fleet.DeviceAsync(model: "valve-r2"));
        foreach (var number in (int[])[2, 3, 4]) await fleet.StartAsync(number, models: number == 4 ? ["valve-r3"] : null);
        await fleet.Releases.AddAsync(Build.Release(9), Ct);

        (await fleet.NextAsync(late))!.Manifest.Should().Contain("1.4.0");
        (await fleet.NextAsync(other))!.Manifest.Should().Contain("1.3.0", "the newest that fits its hardware");
        (await fleet.ReturnsAsync(newer, "1.9.0")).Should().BeNull("it runs a higher release already");
        (await fleet.ReturnsAsync(late, "0.0.1-dev")).Should().NotBeNull("a version nobody released is no higher one");
    }

    // FR-013, FR-015.
    [Fact]
    public async Task TheImage_IsForDevicesThatAreOfferedIt() {
        await using var fleet = await FleetAsync();
        var image = new byte[DeviceImageStream.PartBytes * 2 + 17];
        new Random(7).NextBytes(image);
        var (a, b) = (await fleet.DeviceAsync(), await fleet.DeviceAsync());
        var release = (await fleet.Releases.AddAsync(Build.Release(2, image: image), Ct)).Value;
        var rollout = (await fleet.Releases.StartAsync(release.Id, cancellationToken: Ct)).Value;

        (await fleet.Updates.OpenImageAsync(a, release.Id, Ct)).Should().BeNull("it was not offered yet");
        await fleet.NextAsync(a);
        using (var opened = await fleet.Updates.OpenImageAsync(a, release.Id, Ct)) {
            opened!.Sha256.Should().Be(release.Sha256);
            using var read = new MemoryStream();
            await opened.Content.CopyToAsync(read, Ct);
            read.ToArray().Should().Equal(image);
            opened.Content.Seek(-20, SeekOrigin.End);
            var end = new byte[20];
            await opened.Content.ReadExactlyAsync(end, Ct);
            end.Should().Equal(image[^20..]);
        }

        (await fleet.Updates.OpenImageAsync(b, release.Id, Ct)).Should().BeNull();
        await fleet.Caller.Devices.BlockAsync(a, Ct);
        (await fleet.NextAsync(a)).Should().BeNull();
        (await fleet.Updates.OpenImageAsync(a, release.Id, Ct)).Should().BeNull();
        await fleet.Caller.Devices.UnblockAsync(a, Ct);
        await fleet.Releases.StopAsync(rollout.Id, Ct);
        (await fleet.Updates.OpenImageAsync(a, release.Id, Ct)).Should().BeNull("a stopped rollout offers nothing");
    }

    // FR-011, FR-016, FR-020.
    [Fact]
    public async Task ARollout_StopsAtItsNumberOfFailures_AndResumesFromZero() {
        await using var fleet = await FleetAsync();
        var devices = new List<string>();
        for (var i = 0; i < 6; i++) devices.Add(await fleet.DeviceAsync());
        var rollout = await fleet.StartAsync(2, new DeviceRolloutOptions { StopAfter = 2 });
        await fleet.NextAsync(devices[0]);
        await fleet.ReturnsAsync(devices[0], "1.2.0");
        foreach (var device in devices[1..5]) (await fleet.NextAsync(device)).Should().NotBeNull();

        (await fleet.FailsAsync(devices[1], rollout, "flash is full")).Should().BeNull("a device that failed is not offered it again");
        (await fleet.StateAsync(rollout)).Should().Be(DeviceRolloutState.Running);
        (await fleet.FailsAsync(devices[1], rollout, "again")).Should().BeNull("a repeated report counts once");
        (await fleet.StateAsync(rollout)).Should().Be(DeviceRolloutState.Running);
        await fleet.FailsAsync(devices[2], rollout, new string('x', 900));

        (await fleet.StateAsync(rollout)).Should().Be(DeviceRolloutState.Failed);
        var failures = (await fleet.Releases.ListFailuresAsync(rollout.Id, Ct)).Value;
        failures.Should().HaveCount(2).And.Contain(failure => failure.DeviceId == devices[1] && failure.Error == "flash is full");
        failures.Should().Contain(failure => failure.DeviceId == devices[2] && failure.Error.Length == 500);
        failures[0].DeviceName.Should().Be((await fleet.Caller.Devices.FindAsync(failures[0].DeviceId, Ct))!.Name);
        (await fleet.HistoryAsync(devices[1])).Should().Equal("update.offered 1.2.0", "update.failed 1.2.0: flash is full");
        (await fleet.NextAsync(devices[3])).Should().BeNull("not even one that began");
        (await fleet.NextAsync(devices[5])).Should().BeNull();
        await fleet.ReturnsAsync(devices[4], "1.2.0");
        (await fleet.ProgressAsync(rollout)).Updated.Should().Be(2, "it had the image already");

        (await fleet.Releases.ResumeAsync(rollout.Id, Ct)).Value.Progress
            .Should().Be(new DeviceRolloutProgress { Updating = 1, Updated = 2, Failed = 0, Others = 4 }, "one was installing when it stopped");
        (await fleet.NextAsync(devices[1])).Should().NotBeNull();
        await fleet.FailsAsync(devices[1], rollout, "still full");
        (await fleet.StateAsync(rollout)).Should().Be(DeviceRolloutState.Running);
    }

    // FR-011: that is what the first are for.
    [Fact]
    public async Task AFailureAmongTheFirst_StopsAtOnce() {
        await using var fleet = await FleetAsync();
        var device = await fleet.DeviceAsync();
        var rollout = await fleet.StartAsync(2, new DeviceRolloutOptions { First = 2, StopAfter = 50 });
        await fleet.NextAsync(device);

        await fleet.FailsAsync(device, rollout, "no");

        (await fleet.StateAsync(rollout)).Should().Be(DeviceRolloutState.Failed);
    }

    // FR-016: new software that does not start brings the old one back.
    [Fact]
    public async Task ADeviceThatStartsThreeTimesWithTheOldVersion_HasFailed_AndOneThatOnlyReportsHasNot() {
        await using var fleet = await FleetAsync();
        var device = await fleet.DeviceAsync();
        var rollout = await fleet.StartAsync(2);
        for (var report = 0; report < 5; report++) {
            (await fleet.NextAsync(device)).Should().NotBeNull();
            fleet.Pass(TimeSpan.FromMinutes(1));
        }

        (await fleet.RestartsAsync(device)).Should().NotBeNull();
        (await fleet.RestartsAsync(device)).Should().NotBeNull();
        (await fleet.RestartsAsync(device)).Should().BeNull();

        (await fleet.StateAsync(rollout)).Should().Be(DeviceRolloutState.Failed);
        (await fleet.Releases.ListFailuresAsync(rollout.Id, Ct)).Value.Single().Error.Should().Contain("3 times").And.Contain("1.1.0");
    }

    // FR-011: a device in the middle of an update loses neither its place nor the download when somebody stops for a moment.
    [Fact]
    public async Task StoppedAndResumed_WhoWasInstallingGoesOn_AndHoldsItsPlace() {
        await using var fleet = await FleetAsync();
        var (a, b) = (await fleet.DeviceAsync(), await fleet.DeviceAsync());
        var rollout = await fleet.StartAsync(2, new DeviceRolloutOptions { First = 0, AtOnce = 1 });
        await fleet.NextAsync(a);

        await fleet.Releases.StopAsync(rollout.Id, Ct);
        (await fleet.NextAsync(a)).Should().BeNull();
        await fleet.Releases.ResumeAsync(rollout.Id, Ct);

        (await fleet.NextAsync(b)).Should().BeNull("one at a time, and the first is still at it");
        (await fleet.NextAsync(a)).Should().NotBeNull();
        (await fleet.HistoryAsync(a)).Should().Equal("update.offered 1.2.0");
    }

    // FR-016: software that starts, reports and then fails for good is caught as well.
    [Fact]
    public async Task ADeviceThatGoesBackAfterItReturned_HasFailed() {
        await using var fleet = await FleetAsync();
        var (a, b) = (await fleet.DeviceAsync(), await fleet.DeviceAsync());
        var rollout = await fleet.StartAsync(2);
        await fleet.NextAsync(a);
        await fleet.ReturnsAsync(a, "1.2.0");
        await fleet.NextAsync(b);

        (await fleet.ReturnsAsync(a, "1.1.0")).Should().BeNull();

        (await fleet.StateAsync(rollout)).Should().Be(DeviceRolloutState.Failed);
        (await fleet.Releases.ListFailuresAsync(rollout.Id, Ct)).Value.Single().Error.Should().Contain("went back").And.Contain("1.1.0");
        (await fleet.HistoryAsync(a)).Should().HaveCount(3).And.HaveElementAt(2, "update.failed 1.2.0: It went back to other software (1.1.0).");
    }

    // FR-012: a device that is offered or runs a higher release has not failed with the lower one, and takes no place there.
    [Fact]
    public async Task ANewerRollout_EndsWhatADeviceHadBegun_WithoutAFailure() {
        await using var fleet = await FleetAsync();
        var (a, b) = (await fleet.DeviceAsync(), await fleet.DeviceAsync());
        var older = await fleet.StartAsync(2, new DeviceRolloutOptions { First = 0, StopAfter = 1 });
        await fleet.NextAsync(a);
        await fleet.NextAsync(b);
        await fleet.StartAsync(3, new DeviceRolloutOptions { First = 0 });

        (await fleet.NextAsync(a))!.Manifest.Should().Contain("1.3.0");
        await fleet.ReturnsAsync(b, "1.3.0");
        fleet.Pass(TimeSpan.FromHours(2));

        (await fleet.ProgressAsync(older)).Should().Be(new DeviceRolloutProgress { Updating = 0, Updated = 0, Failed = 0, Others = 2 });
        (await fleet.StateAsync(older)).Should().Be(DeviceRolloutState.Running);
    }

    // FR-008: it would never return with this release, and everybody else would wait for it.
    [Fact]
    public async Task ADeviceWithAHigherRelease_CannotBeFirst_AndIsNotWaitedFor() {
        await using var fleet = await FleetAsync();
        var (a, b, c) = (await fleet.DeviceAsync(), await fleet.DeviceAsync(), await fleet.DeviceAsync());
        await fleet.Releases.AddAsync(Build.Release(9), Ct);
        await fleet.StartAsync(2, new DeviceRolloutOptions { FirstDevices = [a, b] });
        await fleet.NextAsync(a);
        await fleet.ReturnsAsync(a, "1.2.0");
        (await fleet.NextAsync(c)).Should().BeNull();

        await fleet.ReturnsAsync(b, "1.9.0");

        (await fleet.NextAsync(c)).Should().NotBeNull();
        (await fleet.TryStartAsync(3, new DeviceRolloutOptions { FirstDevices = [b] })).Error.Code.Should().Be(DeviceUpdateErrorCodes.RolloutInvalid);
    }

    // FR-011, FR-013: what is stopped ends for a device that reads the image at that moment, too.
    [Fact]
    public async Task ADownload_EndsWhenTheRolloutIsStopped() {
        await using var fleet = await FleetAsync();
        var device = await fleet.DeviceAsync();
        var release = (await fleet.Releases.AddAsync(Build.Release(2, image: new byte[DeviceImageStream.PartBytes * 2]), Ct)).Value;
        var rollout = (await fleet.Releases.StartAsync(release.Id, cancellationToken: Ct)).Value;
        await fleet.NextAsync(device);
        using var opened = await fleet.Updates.OpenImageAsync(device, release.Id, Ct);
        await opened!.Content.ReadExactlyAsync(new byte[DeviceImageStream.PartBytes], Ct);

        await fleet.Releases.StopAsync(rollout.Id, Ct);

        var read = async () => await opened.Content.ReadExactlyAsync(new byte[1], Ct);
        await read.Should().ThrowAsync<IOException>();
    }

    // FR-009: devices that wait look without the lock, so one that holds it does not hold them up.
    [Fact]
    public async Task ADeviceThatWaits_DoesNotWaitForTheLockOfTheRollout() {
        await using var fleet = await FleetAsync();
        var (a, b) = (await fleet.DeviceAsync(), await fleet.DeviceAsync());
        var rollout = await fleet.StartAsync(2, new DeviceRolloutOptions { First = 0, AtOnce = 1 });
        await fleet.NextAsync(a);
        await using var connection = new NpgsqlConnection(fleet.Host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await using (var hold = new NpgsqlCommand($"SELECT 1 FROM elarion_device_rollouts WHERE id = '{rollout.Id}' FOR UPDATE", connection, transaction))
            await hold.ExecuteNonQueryAsync(Ct);

        var asks = Task.Run(() => fleet.NextAsync(b), Ct);
        var ended = await Task.WhenAny(asks, Task.Delay(TimeSpan.FromSeconds(10), Ct));
        await transaction.RollbackAsync(Ct);

        ended.Should().BeSameAs(asks);
        (await asks).Should().BeNull();
    }

    // FR-016: whatever a device says is stored, and cut between two characters.
    [Fact]
    public async Task WhatADeviceSaysOfItsFailure_IsStoredAsPostgreSqlCanKeepIt() {
        await using var fleet = await FleetAsync();
        var device = await fleet.DeviceAsync();
        var rollout = await fleet.StartAsync(2);
        await fleet.NextAsync(device);

        await fleet.FailsAsync(device, rollout, "a\0" + new string('x', 498) + "\U0001F331");

        (await fleet.Releases.ListFailuresAsync(rollout.Id, Ct)).Value.Single().Error.Should().Be("a" + new string('x', 498));
    }

    // FR-006, FR-007: a release is not deleted under a rollout that begins at the same moment.
    [Fact]
    public async Task DeletingAndStartingAtOnce_AnswersOneOfThem() {
        await using var fleet = await FleetAsync();
        for (var number = 2; number < 12; number++) {
            var release = (await fleet.Releases.AddAsync(Build.Release(number), Ct)).Value;
            var start = On(releases => releases.StartAsync(release.Id, cancellationToken: Ct));
            var delete = On(releases => releases.DeleteAsync(release.Id, Ct));

            var (started, deleted) = (await start, await delete);

            started.IsSuccess.Should().NotBe(deleted.IsSuccess);
            (await fleet.Releases.ListRolloutsAsync(cancellationToken: Ct)).Value.Any(rollout => rollout.Release.Id == release.Id)
                .Should().Be(started.IsSuccess);
        }

        async Task<T> On<T>(Func<IDeviceReleases, ValueTask<T>> call) {
            await using var caller = new DeviceCaller(fleet.Services);
            return await call(caller.Services.GetRequiredService<IDeviceReleases>());
        }
    }

    // FR-009.
    [Fact]
    public async Task ADeviceThatIsNotBackInTime_HasFailed_AndCountsAsUpdatedWhenItComesLate() {
        await using var fleet = await FleetAsync();
        var (a, b, c) = (await fleet.DeviceAsync(), await fleet.DeviceAsync(), await fleet.DeviceAsync());
        var rollout = await fleet.StartAsync(2, new DeviceRolloutOptions { AtOnce = 1 });
        await fleet.NextAsync(a);
        await fleet.ReturnsAsync(a, "1.2.0");
        await fleet.NextAsync(b);
        fleet.Pass(TimeSpan.FromMinutes(59));
        (await fleet.NextAsync(c)).Should().BeNull();

        fleet.Pass(TimeSpan.FromMinutes(2));

        (await fleet.ProgressAsync(rollout)).Failed.Should().Be(1, "also before anybody asked");
        (await fleet.Releases.ListFailuresAsync(rollout.Id, Ct)).Value.Single().DeviceId.Should().Be(b);
        (await fleet.NextAsync(c)).Should().NotBeNull();
        (await fleet.HistoryAsync(b)).Should().HaveCount(2).And.HaveElementAt(1, "update.failed 1.2.0: It did not return with the release in time.");
        await fleet.ReturnsAsync(b, "1.2.0");
        (await fleet.ProgressAsync(rollout)).Should().Be(new DeviceRolloutProgress { Updating = 1, Updated = 2, Failed = 0, Others = 1 });
    }

    // FR-009.
    [Fact]
    public async Task HowLongADeviceMayTake_IsTheApplications() {
        await using var fleet = await FleetAsync();
        var options = fleet.Services.GetRequiredService<DeviceUpdateOptions>();
        options.ReturnsWithin = TimeSpan.FromMinutes(10);
        try {
            var device = await fleet.DeviceAsync();
            var rollout = await fleet.StartAsync(2);
            await fleet.NextAsync(device);
            fleet.Pass(TimeSpan.FromMinutes(9));
            (await fleet.NextAsync(device)).Should().NotBeNull();

            fleet.Pass(TimeSpan.FromMinutes(2));

            (await fleet.NextAsync(device)).Should().BeNull();
            (await fleet.StateAsync(rollout)).Should().Be(DeviceRolloutState.Failed);
        }
        finally {
            options.ReturnsWithin = new DeviceUpdateOptions().ReturnsWithin;
        }
    }

    // FR-010.
    [Fact]
    public async Task OutsideTheWindow_NobodyBegins_AndWhoBeganGoesOn() {
        await using var fleet = await FleetAsync();
        var (a, b) = (await fleet.DeviceAsync(), await fleet.DeviceAsync());
        var now = TimeOnly.FromDateTime(fleet.Now.UtcDateTime);
        await fleet.StartAsync(2, new DeviceRolloutOptions {
            First = 0, Window = new DeviceUpdateWindow { From = now.AddHours(1), To = now.AddHours(2), TimeZone = "UTC" }
        });

        (await fleet.NextAsync(a)).Should().BeNull();
        fleet.Pass(TimeSpan.FromMinutes(110));
        (await fleet.NextAsync(a)).Should().NotBeNull();
        fleet.Pass(TimeSpan.FromMinutes(20));
        (await fleet.NextAsync(a)).Should().NotBeNull();
        (await fleet.NextAsync(b)).Should().BeNull();
    }

    [Fact]
    public void AWindow_IsInItsTimeZone_AndMayPassMidnight() {
        var window = new DeviceUpdateWindow { From = new TimeOnly(23, 0), To = new TimeOnly(3, 0), TimeZone = "Europe/Vienna" };

        window.IsOpen(new DateTimeOffset(2026, 7, 1, 21, 0, 0, TimeSpan.Zero)).Should().BeTrue();
        window.IsOpen(new DateTimeOffset(2026, 7, 1, 0, 59, 0, TimeSpan.Zero)).Should().BeTrue();
        window.IsOpen(new DateTimeOffset(2026, 7, 1, 1, 0, 0, TimeSpan.Zero)).Should().BeFalse();
        window.IsOpen(new DateTimeOffset(2026, 1, 1, 21, 59, 0, TimeSpan.Zero)).Should().BeFalse("it is winter there");
    }

    // FR-006, FR-007.
    [Fact]
    public async Task OneRolloutOfARelease_RunsAtATime_AndHoldsItsRelease() {
        await using var fleet = await FleetAsync();
        var rollout = await fleet.StartAsync(2);

        (await fleet.Releases.StartAsync(rollout.Release.Id, cancellationToken: Ct)).Error.Code.Should().Be(DeviceUpdateErrorCodes.RolloutRunning);
        (await fleet.Releases.DeleteAsync(rollout.Release.Id, Ct)).Error.Code.Should().Be(DeviceUpdateErrorCodes.RolloutRunning);
        (await fleet.Releases.StopAsync(rollout.Id, Ct)).Value.State.Should().Be(DeviceRolloutState.Stopped);
        var second = (await fleet.Releases.StartAsync(rollout.Release.Id, cancellationToken: Ct)).Value;
        (await fleet.Releases.ResumeAsync(rollout.Id, Ct)).Error.Code.Should().Be(DeviceUpdateErrorCodes.RolloutRunning);
        (await fleet.Releases.ListRolloutsAsync(Kind, Ct)).Value.Select(static listed => listed.Id).Should().Equal(second.Id, rollout.Id);
        await fleet.Releases.StopAsync(second.Id, Ct);

        (await fleet.Releases.DeleteAsync(rollout.Release.Id, Ct)).IsSuccess.Should().BeTrue();
        (await fleet.Releases.DeleteAsync(rollout.Release.Id, Ct)).Error.Code.Should().Be(DeviceUpdateErrorCodes.ReleaseNotFound);
        (await fleet.Releases.ListRolloutsAsync(cancellationToken: Ct)).Value.Should().BeEmpty();
        (await fleet.Releases.StopAsync(rollout.Id, Ct)).Error.Code.Should().Be(DeviceUpdateErrorCodes.RolloutNotFound);
        (await fleet.Releases.ResumeAsync(rollout.Id, Ct)).Error.Code.Should().Be(DeviceUpdateErrorCodes.RolloutNotFound);
        (await fleet.Releases.ListFailuresAsync(rollout.Id, Ct)).Error.Code.Should().Be(DeviceUpdateErrorCodes.RolloutNotFound);
        (await fleet.Releases.StartAsync(rollout.Release.Id, cancellationToken: Ct)).Error.Code.Should().Be(DeviceUpdateErrorCodes.ReleaseNotFound);
    }

    public static TheoryData<DeviceRolloutOptions> UnusableOptions => [
        new DeviceRolloutOptions { First = -1 }, new DeviceRolloutOptions { AtOnce = 0 }, new DeviceRolloutOptions { StopAfter = 0 },
        new DeviceRolloutOptions { FirstDevices = [.. Enumerable.Range(0, 101).Select(static number => $"{number}")] },
        new DeviceRolloutOptions { Window = new DeviceUpdateWindow { From = new TimeOnly(2, 0), To = new TimeOnly(2, 0, 30), TimeZone = "UTC" } },
        new DeviceRolloutOptions { Window = new DeviceUpdateWindow { From = new TimeOnly(2, 0), To = new TimeOnly(5, 0), TimeZone = "Moon/Tycho" } }
    ];

    [Theory]
    [MemberData(nameof(UnusableOptions), DisableDiscoveryEnumeration = true)]
    public async Task OptionsThatCannotBeUsed_AreRefused(DeviceRolloutOptions options) {
        await using var fleet = await FleetAsync();

        (await fleet.TryStartAsync(2, options)).Error.Code.Should().Be(DeviceUpdateErrorCodes.RolloutInvalid);
    }

    // FR-009 with devices that ask at the same moment, as after a power cut.
    [Fact]
    public async Task ManyDevicesAtOnce_NeverUpdateMoreThanAllowed() {
        await using var fleet = await FleetAsync();
        var devices = new List<string>();
        for (var i = 0; i < 24; i++) devices.Add(await fleet.DeviceAsync());
        var rollout = await fleet.StartAsync(2, new DeviceRolloutOptions { First = 0, AtOnce = 5 });

        var offers = await Task.WhenAll(devices.Select(async device => {
            await using var caller = new DeviceCaller(fleet.Services);
            return await caller.Services.GetRequiredService<IDeviceUpdates>().NextAsync(device, cancellationToken: Ct);
        }));

        offers.Count(static offer => offer is not null).Should().Be(5);
        (await fleet.ProgressAsync(rollout)).Updating.Should().Be(5);
    }

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task ACallersUnitOfWork_CarriesReleasesAndRollouts(StoreHost kind) {
        await using var fleet = await FleetAsync(kind);
        await using (var scope = fleet.Host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            var releases = scope.Get<IDeviceReleases>();
            var release = (await releases.AddAsync(Build.Release(2), Ct)).Value;
            var rollout = (await releases.StartAsync(release.Id, cancellationToken: Ct)).Value;
            await releases.StopAsync(rollout.Id, Ct);
            (await releases.ResumeAsync(rollout.Id, Ct)).IsSuccess.Should().BeTrue();
            await unitOfWork.RollbackAsync(Ct);
        }

        (await fleet.Releases.ListAsync(cancellationToken: Ct)).Value.Should().BeEmpty();
        (await fleet.Releases.ListRolloutsAsync(cancellationToken: Ct)).Value.Should().BeEmpty();
    }

    // FR-021.
    [Fact]
    public async Task ACallerInATenant_IsRefused() {
        await using var fleet = await FleetAsync();
        await using var caller = new DeviceCaller(fleet.Services, "tenant-a");
        var releases = caller.Services.GetRequiredService<IDeviceReleases>();

        (await releases.ListAsync(cancellationToken: Ct)).Error.Code.Should().Be(DeviceUpdateErrorCodes.ApplicationWide);
        (await releases.AddAsync(Build.Release(2), Ct)).Error.Kind.Should().Be(ErrorKind.Forbidden);
        (await releases.DeleteAsync(Guid.Empty, Ct)).Error.Kind.Should().Be(ErrorKind.Forbidden);
        (await releases.StartAsync(Guid.Empty, cancellationToken: Ct)).Error.Kind.Should().Be(ErrorKind.Forbidden);
        (await releases.ListRolloutsAsync(cancellationToken: Ct)).Error.Kind.Should().Be(ErrorKind.Forbidden);
        (await releases.ListFailuresAsync(Guid.Empty, Ct)).Error.Kind.Should().Be(ErrorKind.Forbidden);
        (await releases.StopAsync(Guid.Empty, Ct)).Error.Kind.Should().Be(ErrorKind.Forbidden);
        (await releases.ResumeAsync(Guid.Empty, Ct)).Error.Kind.Should().Be(ErrorKind.Forbidden);
    }

    private async Task<Fleet> FleetAsync(StoreHost kind = StoreHost.Sql) {
        var host = await fixture.GetHostAsync(kind);
        // A rollout concerns every device of its kind, so each test begins with none.
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("DELETE FROM elarion_device_releases; UPDATE elarion_devices SET state = 3", connection);
        await command.ExecuteNonQueryAsync(Ct);
        return new Fleet(host, Build);
    }
}

/// <summary>Devices that report and ask for their update, and an operator, on one node.</summary>
internal sealed class Fleet(StoreTestHost host, DeviceBuild build) : IAsyncDisposable {
    private readonly Dictionary<string, (string Version, string Model, DateTimeOffset Started)> _running = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public StoreTestHost Host => host;

    public IServiceProvider Services => host.Services;

    public DeviceCaller Caller { get; } = new(host.Services);

    public IDeviceReleases Releases => Caller.Services.GetRequiredService<IDeviceReleases>();

    public IDeviceUpdates Updates => Caller.Services.GetRequiredService<IDeviceUpdates>();

    public DateTimeOffset Now => Caller.Time.GetUtcNow();

    public void Pass(TimeSpan time) {
        Caller.Time.Advance(time);
    }

    public async Task<string> DeviceAsync(string version = "1.1.0", string model = "valve-r3") {
        var device = (await Caller.PairAsync((await Caller.CreateAsync(DeviceKindsUnderTest.Configured)).Id)).Device.Id;
        _running[device] = (version, model, Now);
        await ReportAsync(device);
        return device;
    }

    /// <summary>What the device is offered when it reports.</summary>
    public async Task<DeviceUpdateOffer?> NextAsync(string device, DeviceUpdateFailure? failure = null) {
        await ReportAsync(device);
        return await Updates.NextAsync(device, failure, Ct);
    }

    public Task<DeviceUpdateOffer?> FailsAsync(string device, DeviceRollout rollout, string error) {
        return NextAsync(device, new DeviceUpdateFailure { Id = rollout.Release.Id, Error = error });
    }

    /// <summary>It restarts with another version.</summary>
    public Task<DeviceUpdateOffer?> ReturnsAsync(string device, string version) {
        Pass(TimeSpan.FromSeconds(30));
        _running[device] = (version, _running[device].Model, Now);
        return NextAsync(device);
    }

    /// <summary>It restarts with the version it had.</summary>
    public Task<DeviceUpdateOffer?> RestartsAsync(string device) {
        return ReturnsAsync(device, _running[device].Version);
    }

    public async Task<Result<DeviceRollout>> TryStartAsync(int number, DeviceRolloutOptions? options = null, string[]? models = null) {
        var release = (await Releases.AddAsync(build.Release(number, models: models), Ct)) is { IsSuccess: true } added
            ? added.Value
            : (await Releases.ListAsync(cancellationToken: Ct)).Value.Single(release => release.Number == number);
        return await Releases.StartAsync(release.Id, options, Ct);
    }

    public async Task<DeviceRollout> StartAsync(int number, DeviceRolloutOptions? options = null, string[]? models = null) {
        Pass(TimeSpan.FromSeconds(1));
        return (await TryStartAsync(number, options, models)).Value;
    }

    public async Task<DeviceRolloutProgress> ProgressAsync(DeviceRollout rollout) {
        return (await FindAsync(rollout)).Progress;
    }

    public async Task<DeviceRolloutState> StateAsync(DeviceRollout rollout) {
        return (await FindAsync(rollout)).State;
    }

    /// <summary>What its history says about updates, oldest first.</summary>
    public async Task<IReadOnlyList<string>> HistoryAsync(string device) {
        return [
            .. (await Caller.Devices.ListHistoryAsync(device, cancellationToken: Ct)).Items.Reverse()
                .Where(static entry => entry.Kind.StartsWith("update.", StringComparison.Ordinal))
                .Select(static entry => $"{entry.Kind} {entry.Message}")
        ];
    }

    public ValueTask DisposeAsync() {
        return Caller.DisposeAsync();
    }

    private async Task<DeviceRollout> FindAsync(DeviceRollout rollout) {
        return (await Releases.ListRolloutsAsync(cancellationToken: Ct)).Value.Single(listed => listed.Id == rollout.Id);
    }

    private async Task ReportAsync(string device) {
        var (version, model, started) = _running[device];
        await Caller.Devices.ReportAsync(device,
            new DeviceReport { SoftwareVersion = version, HardwareModel = model, Uptime = Now - started }, Ct);
    }
}

public sealed class DeviceUpdatesFixture : PostgreSqlStoreFixture {
    internal DeviceBuild Build { get; } = new();

    protected override void AddStore(IServiceCollection services) {
        services.AddSingleton<TimeProvider>(DeviceClock.Create());
        services.AddSingleton<Elarion.Abstractions.MultiTenancy.ITenantResolver, NoTenantResolver>();
        services.AddElarionTenantScoping();
        services.AddElarionPostgreSqlDevices();
        services.AddElarionDeviceUpdates(options => options.PublicKeys.Add(Build.PublicKey));
        DeviceKindsUnderTest.Add(services);
    }
}
