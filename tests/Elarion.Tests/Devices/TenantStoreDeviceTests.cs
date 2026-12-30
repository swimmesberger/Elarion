using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Stores;
using Elarion.Devices;
using Elarion.Devices.PostgreSql;
using Elarion.Devices.Updates;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Tenancy;
using Elarion.Tests.Connections.Calls;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.Migrations;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Devices;

/// <summary>ADR-0327: the devices of a host with several stores are each in one, and no row says which.</summary>
[Trait("Category", "Integration")]
public sealed class TenantStoreDeviceTests(PostgreSqlMigrationsFixture fixture)
    : IClassFixture<PostgreSqlMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task APairingWhoseHandlerFails_IsUndoneWithIt_AndRepeatedByTheDevice() {
        await using var host = await StartAsync("acme");
        await using var acme = new DeviceCaller(host.Services, "acme");
        var device = await acme.CreateAsync();
        var code = await acme.IssueAsync(device.Id);
        var request = new DevicePairingRequest { Code = code.Code, Token = DeviceToken.Create() };

        await using (var handler = new DeviceCaller(host.Services, "acme")) {
            await using var unitOfWork = await handler.Services.GetRequiredService<IUnitOfWork>()
                .BeginAsync(UnitOfWorkOptions.Default, Ct);
            (await handler.Devices.PairAsync(request, Ct)).IsSuccess.Should().BeTrue();
            await unitOfWork.RollbackAsync(Ct);
        }

        // The device is in the store of the handler's data, so the rollback takes both.
        (await acme.Devices.FindAsync(device.Id, Ct))!.State.Should().Be(DeviceState.Pending);
        await using var nobody = new DeviceCaller(host.Services);
        (await nobody.Devices.PairAsync(request, Ct)).IsSuccess.Should().BeTrue();
        (await acme.SignsInAsync(device.Id, request.Token)).Should().BeTrue();
        await using var session = await host.Services.GetRequiredService<ISqlOwnStoreDatabase>().OpenSessionAsync(Ct);
        (await session.QueryValueAsync<bool>($"SELECT to_regclass('elarion_devices') IS NULL", Ct)).Should().BeTrue();
    }

    [Fact]
    public async Task ADeviceNamesNoTenant_AndIsFoundInItsStore() {
        await using var host = await StartAsync("acme", "beta");
        await using var acme = new DeviceCaller(host.Services, "acme");
        await using var beta = new DeviceCaller(host.Services, "beta");
        await using var nobody = new DeviceCaller(host.Services);

        // One chip, known to both.
        var ofAcme = await acme.PairAsync((await acme.CreateAsync()).Id, sendToken: false, hardwareId: "chip-1");
        var ofBeta = await beta.PairAsync((await beta.CreateAsync()).Id, sendToken: false, hardwareId: "chip-1");
        (await acme.Devices.FindAsync(ofBeta.Device.Id, Ct)).Should().BeNull();
        (await acme.Devices.ListAsync(cancellationToken: Ct)).Items.Should().ContainSingle().Which.Id.Should().Be(ofAcme.Device.Id);

        // An id is one device's in the whole application, because it is all that a sign-in names.
        (await beta.Devices.CreateAsync(new DeviceCreateOptions { Id = ofAcme.Device.Id, Kind = "greenhouse.valve", Name = "Same" }, Ct))
            .Error.Code.Should().Be(DeviceErrorCodes.IdTaken);

        // Nobody has said a tenant: the id and the code say which store.
        (await nobody.Credentials.VerifyTokenAsync(ofAcme.Device.Id, ofAcme.Token!, Ct))!.Device.Store.Should().Be("acme");
        (await nobody.Credentials.VerifyTokenAsync(ofBeta.Device.Id, ofBeta.Token!, Ct))!.Device.Store.Should().Be("beta");
        (await nobody.SignsInAsync(ofBeta.Device.Id, ofAcme.Token!)).Should().BeFalse();
        var code = await beta.IssueAsync((await beta.CreateAsync()).Id);
        (await acme.Devices.PairAsync(new DevicePairingRequest { Code = code.Code }, Ct)).Error.Code.Should().Be(DeviceErrorCodes.CodeInvalid);
        (await nobody.Devices.PairAsync(new DevicePairingRequest { Code = "NOSUCHCODE" }, Ct)).Error.Code
            .Should().Be(DeviceErrorCodes.CodeInvalid);
        (await nobody.Devices.PairAsync(new DevicePairingRequest { Code = code.Code }, Ct)).IsSuccess.Should().BeTrue();

        // The check of open connections reads every store that has one of them.
        var check = ActivatorUtilities.CreateInstance<DeviceSignInCheck>(host.Services);
        var principals = new List<System.Security.Claims.ClaimsPrincipal>();
        foreach (var paired in new[] { ofAcme, ofBeta })
            principals.Add(DevicePrincipal.Create((await nobody.Credentials.VerifyTokenAsync(paired.Device.Id, paired.Token!, Ct))!.Device));
        (await check.FindEndedAsync(principals, Ct)).Should().BeEmpty();
        (await beta.Devices.BlockAsync(ofBeta.Device.Id, Ct)).IsSuccess.Should().BeTrue();
        (await check.FindEndedAsync(principals, Ct)).Should().ContainSingle().Which.Should().BeSameAs(principals[1]);
    }

    [Fact]
    public async Task WhatACallerDoes_ReachesTheDevicesOfItsStoreOnly() {
        await using var host = await StartAsync("acme", "beta");
        await using var acme = new DeviceCaller(host.Services, "acme");
        await using var beta = new DeviceCaller(host.Services, "beta");
        var device = await acme.ConfiguredAsync();
        await acme.ReportAsync(device.Id, new DeviceReport { Status = JsonElement.Parse("{}"), SoftwareVersion = "1.0" });
        var command = await acme.SendAsync(device.Id, new OpenValve());

        (await beta.Devices.FindAsync(device.Id, Ct)).Should().BeNull();
        (await beta.Devices.RenameAsync(device.Id, "x", Ct)).Error.Code.Should().Be(DeviceErrorCodes.NotFound);
        (await beta.Devices.IssueCodeAsync(device.Id, cancellationToken: Ct)).Error.Code.Should().Be(DeviceErrorCodes.NotFound);
        (await beta.Devices.ReportAsync(device.Id, new DeviceReport(), Ct)).Error.Code.Should().Be(DeviceErrorCodes.NotFound);
        (await beta.Devices.GetStatusAsync<JsonElement>(device.Id, Ct)).Should().BeNull();
        (await beta.Devices.ListHistoryAsync(device.Id, cancellationToken: Ct)).Items.Should().BeEmpty();
        (await beta.Commands.CancelAsync(command, Ct)).Error.Code.Should().Be(DeviceErrorCodes.CommandNotFound);
        (await beta.Commands.SendAsync(device.Id, new OpenValve(), cancellationToken: Ct)).Error.Code.Should().Be(DeviceErrorCodes.NotFound);
        (await beta.Configurations.ChangedAsync(device.Id, Ct)).Error.Code.Should().Be(DeviceErrorCodes.NotFound);
        (await beta.Services.GetRequiredService<IDeviceCalls>().CallAsync(device.Id, new ReadValve(1), cancellationToken: Ct)).Error.Code
            .Should().Be(DeviceErrorCodes.NotFound);
        (await acme.StateAsync(command)).Should().Be(ClientCommandState.Waiting);
    }

    // The device did nothing wrong, so it is told to come back; a connection that is open ends.
    [Fact]
    public async Task ADeviceOfATenantThatIsSuspended_IsNotRefused_AndOneThatIsErasedIsUnknown() {
        await using var host = await StartAsync("acme", "beta");
        await using var acme = new DeviceCaller(host.Services, "acme");
        await using var beta = new DeviceCaller(host.Services, "beta");
        await using var nobody = new DeviceCaller(host.Services);
        var paired = await acme.PairAsync((await acme.CreateAsync()).Id, sendToken: false);
        var other = await beta.PairAsync((await beta.CreateAsync()).Id, sendToken: false);
        var device = (await nobody.Credentials.VerifyTokenAsync(paired.Device.Id, paired.Token!, Ct))!.Device;
        var principal = DevicePrincipal.Create(device, storeClaim: host.Services.GetRequiredService<StoreClaim>());
        principal.HasClaim("tenant", "acme").Should().BeTrue();
        var check = ActivatorUtilities.CreateInstance<DeviceSignInCheck>(host.Services);
        (await check.FindEndedAsync([principal], Ct)).Should().BeEmpty();

        await host.Stores.SuspendAsync("acme", Ct);

        var signIn = async () => await nobody.Credentials.VerifyTokenAsync(paired.Device.Id, paired.Token!, Ct);
        await signIn.Should().ThrowAsync<StoreClosedException>();
        (await check.FindEndedAsync([principal], Ct)).Should().ContainSingle();
        (await nobody.SignsInAsync(other.Device.Id, other.Token!)).Should().BeTrue();

        await host.Stores.EraseAsync("acme", Ct);

        (await nobody.SignsInAsync(paired.Device.Id, paired.Token!)).Should().BeFalse();
        (await beta.Devices.CreateAsync(new DeviceCreateOptions { Id = paired.Device.Id, Kind = "greenhouse.valve", Name = "Again" }, Ct))
            .IsSuccess.Should().BeTrue("nobody has the id any more");
    }

    [Fact]
    public async Task ThePagesOfTheDevicesStore_AreTold() {
        await using var host = await StartAsync("acme", "beta");
        await using var beta = new DeviceCaller(host.Services, "beta");

        var id = (await beta.CreateAsync()).Id;
        beta.Time.Advance(DeviceChangeFeed.Window);
        await host.Services.GetRequiredService<DeviceChangeFeed>().Sending;

        var (told, scope) = ((RecordedDeviceEvents)host.Services.GetRequiredService<IClientEventPublisher>()).Published.Should()
            .ContainSingle().Which;
        (told.Id, scope).Should().Be((id, ClientEventScope.Store("beta")));
    }

    // The releases and the rollout are the application's, and the devices they reach are in two stores.
    [Fact]
    public async Task ARollout_ReachesTheDevicesOfEveryStore_AndIsCountedOverAllOfThem() {
        await using var host = await StartAsync("acme", "beta");
        await using var operators = new DeviceCaller(host.Services);
        var releases = operators.Services.GetRequiredService<IDeviceReleases>();
        await using var acme = new DeviceCaller(host.Services, "acme");
        await using var beta = new DeviceCaller(host.Services, "beta");
        var (first, second) = (await RunningAsync(acme, "1.1.0"), await RunningAsync(beta, "1.1.0"));
        (await acme.Services.GetRequiredService<IDeviceReleases>().ListAsync(cancellationToken: Ct)).Error.Code
            .Should().Be(DeviceUpdateErrorCodes.ApplicationWide);
        var release = (await releases.AddAsync(_build.Release(2), Ct)).Value;
        (await releases.StartAsync(release.Id, new DeviceRolloutOptions { FirstDevices = ["nobody"] }, Ct)).IsSuccess.Should().BeFalse();
        var rollout = (await releases.StartAsync(release.Id, new DeviceRolloutOptions { FirstDevices = [first], AtOnce = 5 }, Ct)).Value;
        rollout.Progress.Others.Should().Be(2);

        (await OfferedAsync(beta, second)).Should().BeNull("the first device is not back");
        (await OfferedAsync(acme, first))!.Id.Should().Be(release.Id);
        await using (var image = (await acme.Services.GetRequiredService<IDeviceUpdates>().OpenImageAsync(first, release.Id, Ct))!.Content)
            (await image.ReadAsync(new byte[16], Ct)).Should().BePositive();
        (await beta.Services.GetRequiredService<IDeviceUpdates>().OpenImageAsync(first, release.Id, Ct)).Should().BeNull();
        await ReportAsync(acme, first, release.Version);
        (await OfferedAsync(acme, first)).Should().BeNull();
        (await OfferedAsync(beta, second, new DeviceUpdateFailure { Id = release.Id, Error = "none" }))!.Id.Should().Be(release.Id);
        await OfferedAsync(beta, second, new DeviceUpdateFailure { Id = release.Id, Error = "The image is damaged." });

        var progress = (await releases.ListRolloutsAsync(cancellationToken: Ct)).Value.Should().ContainSingle().Which.Progress;
        (progress.Updated, progress.Failed, progress.Others).Should().Be((1, 1, 1));
        (await releases.ListFailuresAsync(rollout.Id, Ct)).Value.Should().ContainSingle().Which.DeviceName
            .Should().Be((await beta.Devices.FindAsync(second, Ct))!.Name);
        (await UpdatesAsync(acme, first)).Should().Equal(DeviceHistoryKinds.UpdateSucceeded, DeviceHistoryKinds.UpdateOffered);
        (await UpdatesAsync(beta, second)).Should().Equal(DeviceHistoryKinds.UpdateFailed, DeviceHistoryKinds.UpdateOffered);
    }

    private readonly DeviceBuild _build = new();

    private static async Task<string> RunningAsync(DeviceCaller caller, string version) {
        var device = (await caller.PairAsync((await caller.CreateAsync(DeviceKindsUnderTest.Configured)).Id)).Device.Id;
        await ReportAsync(caller, device, version);
        return device;
    }

    private static Task ReportAsync(DeviceCaller caller, string device, string version) {
        return caller.Devices.ReportAsync(device, new DeviceReport { SoftwareVersion = version, HardwareModel = "valve-r3" }, Ct).AsTask();
    }

    private static ValueTask<DeviceUpdateOffer?> OfferedAsync(DeviceCaller caller, string device, DeviceUpdateFailure? failure = null) {
        return caller.Services.GetRequiredService<IDeviceUpdates>().NextAsync(device, failure, Ct);
    }

    private static async Task<string[]> UpdatesAsync(DeviceCaller caller, string device) {
        return [
            .. (await caller.Devices.ListHistoryAsync(device, cancellationToken: Ct)).Items.Select(static entry => entry.Kind)
            .Where(static kind => kind.StartsWith("update.", StringComparison.Ordinal))
        ];
    }

    private async Task<TenantHost> StartAsync(params string[] tenants) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var catalog = await fixture.CreateDatabaseAsync(Ct);
        var host = TenantHost.Create(services => {
            services.AddLogging();
            services.AddElarionTenantStores(PostgreSqlTenantStores.On(catalog));
            services.AddSeveralNodes();
            services.AddSingleton<TimeProvider>(DeviceClock.Create());
            services.AddElarionPostgreSqlDevices();
            services.AddElarionDeviceUpdates(options => options.PublicKeys.Add(_build.PublicKey));
            DeviceKindsUnderTest.Add(services);
            RecordedDeviceEvents.Add(services);
        });
        await host.MigrateAsync(Ct);
        foreach (var tenant in tenants) await host.Stores.ProvisionAsync(tenant, cancellationToken: Ct);
        return host;
    }
}
