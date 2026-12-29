using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Serialization;
using Elarion.ClientEvents;
using Elarion.Devices;
using Elarion.Devices.Operations;
using Elarion.Devices.PostgreSql;
using Elarion.Hosting;
using Elarion.Modules;
using Elarion.Tests.Authorization;
using Elarion.Tests.Hosting;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;
using DeviceSets = Elarion.Devices.ElarionPermissionSets.Devices;

namespace Elarion.Tests.Devices;

/// <summary>
/// The module Devices (spec 0120, FR-033 to FR-038): its operations through their pipelines, so that the permission, the
/// policy and the audit record are those of a host.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DevicesModuleTests(PostgreSqlDevicesFixture fixture) : IClassFixture<PostgreSqlDevicesFixture> {
    private const string Operator = "operator";
    private const string Viewer = "viewer";

    private static readonly string[] Reads = [
        DevicesModule.List, DevicesModule.Get, DevicesModule.History, DevicesModule.Kinds, DevicesModule.ListCommands
    ];

    private static readonly string[] Changes = [
        DevicesModule.Create, DevicesModule.Rename, DevicesModule.AssignKind, DevicesModule.IssueCode,
        DevicesModule.RevokeCodes, DevicesModule.Block, DevicesModule.Unblock, DevicesModule.Retire,
        DevicesModule.CancelCommand
    ];

    private readonly RecordingAuditTrail _trail = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // FR-033, FR-034.
    [Fact]
    public void TheModule_HasAPermissionPerOperation_AndTheSetsReadAndOperate() {
        var services = new ServiceCollection();
        DevicesModuleElarionModuleServices.ConfigureDefaultServices(services);
        services.AddElarionAuthorization();
        using var provider = services.BuildServiceProvider();

        var module = provider.GetRequiredService<IPermissionCatalog>().Modules.Single(static m => m.Module == "Devices");

        module.Permissions.Select(static entry => entry.Permission).Should().BeEquivalentTo(Reads.Concat(Changes));
        DeviceSets.Read.Should().Be("devices:read");
        DeviceSets.Operate.Should().Be("devices:operate");
        module.PermissionSets.Single(static set => set.Id == DeviceSets.Read).Permissions.Should().BeEquivalentTo(Reads);
        module.PermissionSets.Single(static set => set.Id == DeviceSets.Operate).Permissions
            .Should().BeEquivalentTo(Reads.Concat(Changes));
    }

    // FR-035, FR-036, FR-037: what every operation declares, so that a new one cannot forget it.
    [Fact]
    public void EveryOperation_IsForPeople_NeedsItsPermission_AndIsAuditedWhenItChangesSomething() {
        var handlers = typeof(DevicesModule).Assembly.GetTypes()
            .Where(static type => type.GetCustomAttribute<OperationAttribute>() is not null).ToArray();

        handlers.Select(static type => type.GetCustomAttribute<OperationAttribute>()!.Name)
            .Should().BeEquivalentTo(Reads.Concat(Changes));
        foreach (var handler in handlers) {
            var operation = handler.GetCustomAttribute<OperationAttribute>()!;
            handler.GetCustomAttributes<RequirePolicyAttribute>().Select(static policy => policy.Policy)
                .Should().Equal([DevicesModule.PeoplePolicy], operation.Name);
            var permission = handler.GetCustomAttributes<RequirePermissionAttribute>().Should().ContainSingle(operation.Name).Which;
            $"{permission.Resource}.{permission.Verb}".Should().Be(operation.Name);
            operation.Transports.Should().Be(operation.Name == DevicesModule.IssueCode
                ? OperationTransports.Rpc | OperationTransports.Connection
                : OperationTransports.Rpc | OperationTransports.Connection | OperationTransports.Mcp);
            (handler.GetCustomAttribute<AuditableAttribute>() is not null).Should()
                .Be(Changes.Contains(operation.Name), operation.Name);
        }
    }

    [Fact]
    public async Task AnOperator_TakesADeviceThroughItsLife() {
        await using var host = await HostAsync();
        var kind = "module-" + Guid.CreateVersion7().ToString("N");

        var created = await OkAsync<CreateDevice, Device>(host, new CreateDevice { Kind = kind, Name = "North 3" });
        (await OkAsync<ListDevices, DevicePage>(host, new ListDevices { Kind = kind, Search = " north " })).Items
            .Should().ContainSingle().Which.Should().Be(created);
        var code = await OkAsync<IssueDeviceCode, DevicePairingCode>(host, new IssueDeviceCode { Id = created.Id });
        (await OkAsync<RevokeDeviceCodes, RevokedDeviceCodes>(host, new RevokeDeviceCodes { Id = created.Id }))
            .Revoked.Should().BeTrue();
        (await OkAsync<RevokeDeviceCodes, RevokedDeviceCodes>(host, new RevokeDeviceCodes { Id = created.Id }))
            .Revoked.Should().BeFalse();
        await using var caller = new DeviceCaller(host.Services);
        (await caller.Devices.PairAsync(new DevicePairingRequest { Code = code.Code }, Ct)).IsSuccess.Should().BeFalse();
        await caller.PairAsync(created.Id);
        (await OkAsync<RenameDevice, Device>(host, new RenameDevice { Id = created.Id, Name = "South" })).Name.Should().Be("South");
        (await ErrorAsync<AssignDeviceKind, Device>(host, new AssignDeviceKind { Id = created.Id, Kind = "a.b" }))
            .Should().Be(DeviceErrorCodes.KindAssigned);
        (await OkAsync<BlockDevice, Device>(host, new BlockDevice { Id = created.Id })).State.Should().Be(DeviceState.Blocked);
        (await OkAsync<UnblockDevice, Device>(host, new UnblockDevice { Id = created.Id })).State.Should().Be(DeviceState.Active);
        (await OkAsync<RetireDevice, Device>(host, new RetireDevice { Id = created.Id })).State.Should().Be(DeviceState.Retired);

        var history = await OkAsync<GetDeviceHistory, DeviceHistoryPage>(host, new GetDeviceHistory { Id = created.Id });
        history.Items.Select(static entry => entry.Kind).Should().StartWith(DeviceHistoryKinds.Retired)
            .And.EndWith(DeviceHistoryKinds.Created);

        // FR-037: every change is there with its device, and no record knows the code.
        var records = _trail.Records;
        records.Where(static record => record.Outcome == AuditOutcome.Succeeded).Should()
            .HaveCount(8).And.OnlyContain(record => record.ResourceId == created.Id && record.Module == "Devices");
        records.SelectMany(static record => record.Details.Values.Concat(record.Changes.Select(static change => change.ToString())))
            .Should().NotContain(text => text.Contains(code.Code));
    }

    // Spec 0130, FR-001.
    [Fact]
    public async Task TheKinds_AreThoseTheApplicationDeclares_WithTheirLimitAndTheirCommands() {
        await using var host = await HostAsync();

        var kinds = (await OkAsync<ListDeviceKinds, DeviceKindList>(host, new ListDeviceKinds())).Kinds;

        kinds.Select(static kind => kind.Name).Should().BeInAscendingOrder(StringComparer.Ordinal);
        var configured = kinds.Single(static kind => kind.Name == DeviceKindsUnderTest.Configured);
        configured.IsConfigured.Should().BeTrue();
        configured.Commands.Should().Contain(["blink", "open"]).And.BeInAscendingOrder(StringComparer.Ordinal);
        var limited = kinds.Single(static kind => kind.Name == DeviceKindsUnderTest.Limited);
        limited.OfflineAfter.Should().NotBeNull();
        limited.IsConfigured.Should().BeFalse();
        limited.Commands.Should().BeEmpty();
    }

    [Fact]
    public async Task ADevicesStatus_IsReadAsTheJsonItReported() {
        await using var host = await HostAsync();
        await using var caller = new DeviceCaller(host.Services);
        var device = (await caller.PairAsync((await caller.CreateAsync(DeviceKindsUnderTest.Limited)).Id)).Device;

        (await OkAsync<GetDevice, DeviceDetails>(host, new GetDevice { Id = device.Id })).Status.Should().BeNull();
        (await caller.Devices.ReportAsync(device.Id, new DeviceReport {
            Status = new ValveState { Open = true, Pressure = 2.5 }
        }, Ct)).IsSuccess.Should().BeTrue();
        var details = await OkAsync<GetDevice, DeviceDetails>(host, new GetDevice { Id = device.Id });

        details.Status!.Value.GetProperty("open").GetBoolean().Should().BeTrue();
        details.Status!.Value.GetProperty("pressure").GetDouble().Should().Be(2.5);
        details.StatusReportedAt.Should().Be(caller.Now);
        details.Device.Id.Should().Be(device.Id);
        var json = host.Services.GetRequiredService<IElarionJsonSerialization>();
        JsonSerializer.Serialize(details, json.GetTypeInfo<DeviceDetails>()).Should().Contain("\"state\":\"Active\"");
    }

    // Spec 0121, FR-040.
    [Fact]
    public async Task AnOperator_SeesTheConfigurationAndTheCommands_AndCancelsOneThatWaits() {
        await using var host = await HostAsync();
        await using var caller = new DeviceCaller(host.Services);
        var device = await caller.ConfiguredAsync();
        var command = await caller.SendAsync(device.Id, new OpenValve { Percent = 7 });

        (await OkAsync<GetDevice, DeviceDetails>(host, new GetDevice { Id = device.Id })).Configuration!.Wanted.Should().Be(1);
        var page = await OkAsync<ListDeviceCommands, DeviceCommandPage>(host, new ListDeviceCommands { Id = device.Id, Limit = 0 });
        page.Items.Should().ContainSingle().Which.Arguments.GetProperty("percent").GetInt32().Should().Be(7);
        (await OkAsync<CancelDeviceCommand, SentDeviceCommand>(host, new CancelDeviceCommand { CommandId = command })).State
            .Should().Be(ClientCommandState.Cancelled);
        // The command is what was changed, and its device the parent: a device's entries hold what was done to its commands.
        var entry = _trail.Records.Should().ContainSingle(static record => record.Outcome == AuditOutcome.Succeeded).Subject;
        (entry.ResourceType, entry.ResourceId).Should().Be(("devices.commands", command.ToString()));
        (entry.ParentResourceType, entry.ParentResourceId).Should().Be(("devices", device.Id));

        var sent = await caller.SendAsync(device.Id, new OpenValve());
        await caller.TakeAsync(device.Id);
        (await ErrorAsync<CancelDeviceCommand, SentDeviceCommand>(host, new CancelDeviceCommand { CommandId = sent }))
            .Should().Be(DeviceErrorCodes.CommandSent);
        _trail.Records.Should().Contain(record => record.Outcome != AuditOutcome.Succeeded && record.ResourceId == sent.ToString());
        (await CallAsync<CancelDeviceCommand, SentDeviceCommand>(host, new CancelDeviceCommand { CommandId = sent }, Viewer))
            .Error.Kind.Should().Be(ErrorKind.Forbidden);
    }

    [Fact]
    public async Task ADeviceThatIsNotThere_IsNotFound_WhateverTheRequestNames() {
        await using var host = await HostAsync();

        foreach (var id in new[] { "nobody", "", "a\0b" }) {
            (await ErrorAsync<GetDevice, DeviceDetails>(host, new GetDevice { Id = id })).Should().Be(DeviceErrorCodes.NotFound);
            (await ErrorAsync<GetDeviceHistory, DeviceHistoryPage>(host, new GetDeviceHistory { Id = id })).Should().Be(DeviceErrorCodes.NotFound);
            (await ErrorAsync<ListDeviceCommands, DeviceCommandPage>(host, new ListDeviceCommands { Id = id })).Should().Be(DeviceErrorCodes.NotFound);
            (await ErrorAsync<RenameDevice, Device>(host, new RenameDevice { Id = id, Name = "x" })).Should().Be(DeviceErrorCodes.NotFound);
            (await ErrorAsync<IssueDeviceCode, DevicePairingCode>(host, new IssueDeviceCode { Id = id })).Should().Be(DeviceErrorCodes.NotFound);
            (await ErrorAsync<RevokeDeviceCodes, RevokedDeviceCodes>(host, new RevokeDeviceCodes { Id = id })).Should().Be(DeviceErrorCodes.NotFound);
            (await ErrorAsync<BlockDevice, Device>(host, new BlockDevice { Id = id })).Should().Be(DeviceErrorCodes.NotFound);
            (await ErrorAsync<RetireDevice, Device>(host, new RetireDevice { Id = id })).Should().Be(DeviceErrorCodes.NotFound);
        }
    }

    [Fact]
    public async Task ACallerInATenant_ReachesItsDevicesOnly() {
        await using var host = await HostAsync();
        await using var other = new DeviceCaller(host.Services, "other");
        var device = await other.CreateAsync();

        (await CallAsync<GetDevice, DeviceDetails>(host, new GetDevice { Id = device.Id }, tenant: "acme")).IsSuccess.Should().BeFalse();
        (await CallAsync<BlockDevice, Device>(host, new BlockDevice { Id = device.Id }, tenant: "acme")).Error.Code
            .Should().Be(DeviceErrorCodes.NotFound);
        (await CallAsync<GetDevice, DeviceDetails>(host, new GetDevice { Id = device.Id }, tenant: "other")).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task AViewer_Reads_AndChangesNothing() {
        await using var host = await HostAsync();

        (await CallAsync<ListDevices, DevicePage>(host, new ListDevices { Limit = 100_000 }, Viewer)).IsSuccess.Should().BeTrue();
        (await CallAsync<CreateDevice, Device>(host, new CreateDevice { Kind = "k", Name = "n" }, Viewer)).Error.Kind
            .Should().Be(ErrorKind.Forbidden);
    }

    // FR-035: under GrantAllToAuthenticated a device holds every permission.
    [Fact]
    public async Task ADevice_IsRefused_WhateverItIsGranted() {
        await using var host = await HostAsync(static grants => grants.GrantAllToAuthenticated());
        const string id = "device-1";

        ErrorKind?[] kinds = [
            await KindAsync<ListDevices, DevicePage>(new ListDevices()),
            await KindAsync<GetDevice, DeviceDetails>(new GetDevice { Id = id }),
            await KindAsync<GetDeviceHistory, DeviceHistoryPage>(new GetDeviceHistory { Id = id }),
            await KindAsync<ListDeviceKinds, DeviceKindList>(new ListDeviceKinds()),
            await KindAsync<CreateDevice, Device>(new CreateDevice { Kind = "k", Name = "n" }),
            await KindAsync<RenameDevice, Device>(new RenameDevice { Id = id, Name = "n" }),
            await KindAsync<AssignDeviceKind, Device>(new AssignDeviceKind { Id = id, Kind = "k" }),
            await KindAsync<IssueDeviceCode, DevicePairingCode>(new IssueDeviceCode { Id = id }),
            await KindAsync<RevokeDeviceCodes, RevokedDeviceCodes>(new RevokeDeviceCodes { Id = id }),
            await KindAsync<BlockDevice, Device>(new BlockDevice { Id = id }),
            await KindAsync<UnblockDevice, Device>(new UnblockDevice { Id = id }),
            await KindAsync<RetireDevice, Device>(new RetireDevice { Id = id }),
            await KindAsync<ListDeviceCommands, DeviceCommandPage>(new ListDeviceCommands { Id = id }),
            await KindAsync<CancelDeviceCommand, SentDeviceCommand>(new CancelDeviceCommand { CommandId = Guid.CreateVersion7() })
        ];

        kinds.Should().HaveCount(Reads.Length + Changes.Length).And.OnlyContain(static kind => kind == ErrorKind.Forbidden);
        (await CallAsync<ListDevices, DevicePage>(host, new ListDevices())).IsSuccess.Should().BeTrue("a person may");
        (await SubscribeAsync(device: true)).Should().NotBe(ClientEventSubscriptionStatus.Resolved);
        (await SubscribeAsync(device: false)).Should().Be(ClientEventSubscriptionStatus.Resolved);

        async Task<ErrorKind?> KindAsync<TRequest, TResponse>(TRequest request) {
            var result = await CallAsync<TRequest, TResponse>(host, request, device: true);
            return result.IsSuccess ? null : result.Error.Kind;
        }

        async Task<ClientEventSubscriptionStatus> SubscribeAsync(bool device) {
            await using var scope = host.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<TestCaller>().IsDevice = device;
            return (await scope.ServiceProvider.GetRequiredService<ClientEventSubscriptionResolver>().ResolveAsync(
                [new ClientEventSubscriptionRequest { Topic = "devices.changed" }], Ct)).Status;
        }
    }

    // FR-038.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHostWithoutADeviceStore_DoesNotStart_UntilItHasOne(bool withStore) {
        var builder = Builder();
        // In Development the container validates every registration: its own complaint must not come first.
        Compose(builder);
        if (withStore) builder.Services.AddElarionInMemoryDevices();

        var start = async () => {
            using var host = builder.Build();
            await host.StartAsync(Ct);
            await host.StopAsync(Ct);
        };

        if (withStore) await start.Should().NotThrowAsync();
        else
            (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
                .Contain("Module Devices needs IDevices, and none is registered: reference Elarion.Devices, and run the host on PostgreSQL")
                .And.Contain("or take \"Devices\" out of [assembly: OptInModules]");
    }

    // Spec 0155, FR-001, FR-005: PostgreSQL is all the module needs, switched off or not.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Spec0155_FR004_AHostOnPostgreSql_RegistersTheStoreByItself_AlsoWhileTheModuleIsOff(bool isEnabled) {
        var builder = Builder();
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Modules:Devices:Enabled"] = isEnabled ? "true" : "false" });
        Compose(builder, static elarion => elarion.UsePostgreSql("Host=unused"));

        builder.Services.Should().ContainSingle(static d => d.ServiceType == typeof(IDeviceStore))
            .Which.ImplementationType.Should().Be(typeof(PostgreSqlDeviceStore));
        builder.Services.Any(static d => d.ServiceType == typeof(ListDevicesHandler)).Should().Be(isEnabled);
        builder.Build().Dispose();
    }

    // The operations need the configurations and commands as well.
    [Fact]
    public async Task AHostWithOnlyItsOwnDevices_DoesNotStart() {
        // In Development the container names the first operation it cannot build.
        var builder = Builder("Production");
        Compose(builder);
        builder.Services.AddScoped<IDevices>(static _ => throw new NotSupportedException());
        using var host = builder.Build();

        var start = async () => await host.StartAsync(Ct);

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain("own IDevices, which came without IDeviceConfigurations, IDeviceCommands, IDeviceCalls: register them too");
    }

    [Fact]
    public async Task SwitchedOff_TheOperationsAreGone_AndDevicesWork() {
        var builder = Builder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Modules:Devices:Enabled"] = "false" });
        Compose(builder);
        builder.Services.AddElarionInMemoryDevices();
        using var host = builder.Build();
        await using var scope = host.Services.CreateAsyncScope();

        scope.ServiceProvider.GetService<IOperation<ListDevices, Result<DevicePage>>>().Should().BeNull();
        (await scope.ServiceProvider.GetRequiredService<IDevices>()
            .CreateAsync(new DeviceCreateOptions { Kind = "k", Name = "n" }, Ct)).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task SwitchedOff_AHostStartsWithoutADeviceStore() {
        var builder = Builder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Modules:Devices:Enabled"] = "false" });
        Compose(builder);
        using var host = builder.Build();

        await host.StartAsync(Ct);
        await host.StopAsync(Ct);
    }

    private static HostApplicationBuilder Builder(string environment = "Development") {
        return Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = environment });
    }

    // The module as a host's generated composition composes it: gated by its switch, which the host names.
    private static void Compose(HostApplicationBuilder builder, Action<IElarionBuilder>? use = null) {
        ElarionComposition.Compose(builder, use ?? (static elarion => elarion.UseInMemory()), static elarion => {
            ModuleSwitches.EnsureStartable(elarion.Configuration, [new ModuleSwitch { Name = "Devices", IsSwitchable = true }]);
            elarion.NameModules("Devices");
            var isEnabled = ModuleSwitches.IsEnabled(elarion.Configuration, "Devices");
            DevicesModuleElarionModuleServices.RecordUses(elarion.Services, !isEnabled);
            if (isEnabled) DevicesModuleElarionModuleServices.ConfigureDefaultServices(elarion.Services);
            DevicesPackageDefaults.Register(elarion);
        }, static (services, validate) => services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
    }

    private Task<StoreTestHost> HostAsync(Action<AuthorizationOptions>? grants = null) {
        return fixture.CreateHostAsync(StoreHost.Sql, services => {
            DevicesModuleElarionModuleServices.ConfigureDefaultServices(services);
            services.AddElarionAuthorization(grants ?? (static options => options
                .Grant(Operator, DeviceSets.Operate)
                .Grant(Viewer, DeviceSets.Read)));
            services.AddScoped<TestCaller>();
            services.AddScoped<ICurrentUser>(static provider => provider.GetRequiredService<TestCaller>().User);
            services.AddSingleton<IAuditTrail>(_trail);
        });
    }

    // A caller's call: the way in, which asks who may call.
    private static async Task<Result<TResponse>> CallAsync<TRequest, TResponse>(StoreTestHost host, TRequest request,
        string role = Operator, string? tenant = null, bool device = false) {
        await using var scope = host.Services.CreateAsyncScope();
        var caller = scope.ServiceProvider.GetRequiredService<TestCaller>();
        caller.Role = role;
        caller.IsDevice = device;
        using var entered = tenant is null ? null : scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(tenant);
        return await scope.ServiceProvider.GetRequiredService<IOperation<TRequest, Result<TResponse>>>().HandleAsync(request, Ct);
    }

    private static async Task<TResponse> OkAsync<TRequest, TResponse>(StoreTestHost host, TRequest request) {
        var result = await CallAsync<TRequest, TResponse>(host, request);
        result.IsSuccess.Should().BeTrue(result.IsSuccess ? null : $"{result.Error.Code}: {result.Error.Message}");
        return result.Value;
    }

    private static async Task<string?> ErrorAsync<TRequest, TResponse>(StoreTestHost host, TRequest request) {
        var result = await CallAsync<TRequest, TResponse>(host, request);
        result.IsSuccess.Should().BeFalse();
        return result.Error.Code;
    }

    private sealed class TestCaller(IPermissionGrants grants) {
        public string Role { get; set; } = Operator;

        public bool IsDevice { get; set; }

        public ICurrentUser User => new FakeCurrentUser {
            UserId = IsDevice ? "device-1" : "op-1", IsAuthenticated = true, Grants = grants,
            Roles = IsDevice ? [DevicePrincipal.Role, Operator] : [Role],
            Claims = IsDevice ? [(DevicePrincipal.DeviceIdClaimType, "device-1")] : []
        };
    }
}
