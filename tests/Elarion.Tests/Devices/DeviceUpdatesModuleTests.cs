using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Identity;
using Elarion.Devices;
using Elarion.Devices.Updates;
using Elarion.Devices.Updates.Operations;
using Elarion.Hosting;
using Elarion.Tests.Authorization;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;
using UpdateSets = Elarion.Devices.Updates.ElarionPermissionSets.DeviceUpdates;

namespace Elarion.Tests.Devices;

/// <summary>The module DeviceUpdates (spec 0131, FR-019 to FR-021), without the module Devices beside it.</summary>
[Trait("Category", "Integration")]
public sealed class DeviceUpdatesModuleTests(DeviceUpdatesFixture fixture) : IClassFixture<DeviceUpdatesFixture> {
    private static readonly string[] Reads = [
        DeviceUpdatesModule.ListReleases, DeviceUpdatesModule.ListRollouts, DeviceUpdatesModule.ListFailures
    ];

    private static readonly string[] Changes = [
        DeviceUpdatesModule.AddRelease, DeviceUpdatesModule.DeleteRelease, DeviceUpdatesModule.StartRollout,
        DeviceUpdatesModule.StopRollout, DeviceUpdatesModule.ResumeRollout
    ];

    private readonly RecordingAuditTrail _trail = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void EveryOperation_IsForPeople_NeedsItsPermission_IsInItsSets_AndIsAuditedWhenItChangesSomething() {
        var services = new ServiceCollection();
        DeviceUpdatesModuleElarionModuleServices.ConfigureDefaultServices(services);
        services.AddElarionAuthorization();
        using var provider = services.BuildServiceProvider();
        var module = provider.GetRequiredService<IPermissionCatalog>().Modules.Single(static m => m.Module == "DeviceUpdates");
        var handlers = typeof(DeviceUpdatesModule).Assembly.GetTypes()
            .Where(static type => type.GetCustomAttribute<OperationAttribute>() is not null).ToArray();

        module.Permissions.Select(static entry => entry.Permission).Should().BeEquivalentTo(Reads.Concat(Changes));
        UpdateSets.Read.Should().Be("deviceUpdates:read");
        UpdateSets.Operate.Should().Be("deviceUpdates:operate");
        module.PermissionSets.Single(static set => set.Id == UpdateSets.Read).Permissions.Should().BeEquivalentTo(Reads);
        module.PermissionSets.Single(static set => set.Id == UpdateSets.Operate).Permissions.Should().BeEquivalentTo(Reads.Concat(Changes));
        handlers.Should().HaveCount(Reads.Length + Changes.Length);
        foreach (var handler in handlers) {
            var name = handler.GetCustomAttribute<OperationAttribute>()!.Name!;
            handler.GetCustomAttributes<RequirePolicyAttribute>().Select(static policy => policy.Policy)
                .Should().Equal([DeviceUpdatesModule.PeoplePolicy], name);
            var permission = handler.GetCustomAttributes<RequirePermissionAttribute>().Should().ContainSingle(name).Which;
            $"{permission.Resource}.{permission.Verb}".Should().Be(name);
            (handler.GetCustomAttribute<AuditableAttribute>() is not null).Should().Be(Changes.Contains(name), name);
        }
    }

    [Fact]
    public async Task ABuildAddsARelease_AndAnOperatorRollsItOut() {
        await using var host = await HostAsync();
        var files = fixture.Build.Release(2);

        var release = await OkAsync<AddDeviceRelease, DeviceRelease>(host, new AddDeviceRelease {
            Manifest = files.Manifest, Signature = files.Signature.ToArray(), Image = new ElarionFile(files.Image, "application/octet-stream")
        }, "build");
        (await OkAsync<ListDeviceReleases, DeviceReleaseList>(host, new ListDeviceReleases())).Items.Should().ContainSingle();
        var rollout = await OkAsync<StartDeviceRollout, DeviceRollout>(host, new StartDeviceRollout { ReleaseId = release.Id });
        rollout.Options.Should().BeEquivalentTo(new { First = 1, AtOnce = 10, StopAfter = 3 });
        (await OkAsync<ListDeviceRollouts, DeviceRolloutList>(host, new ListDeviceRollouts())).Items.Should().ContainSingle();
        (await OkAsync<ListDeviceUpdateFailures, DeviceUpdateFailureList>(host, new ListDeviceUpdateFailures { Id = rollout.Id })).Items.Should().BeEmpty();
        (await OkAsync<StopDeviceRollout, DeviceRollout>(host, new StopDeviceRollout { Id = rollout.Id })).State.Should().Be(DeviceRolloutState.Stopped);
        (await OkAsync<ResumeDeviceRollout, DeviceRollout>(host, new ResumeDeviceRollout { Id = rollout.Id })).State.Should().Be(DeviceRolloutState.Running);
        await OkAsync<StopDeviceRollout, DeviceRollout>(host, new StopDeviceRollout { Id = rollout.Id });
        await OkAsync<DeleteDeviceRelease, DeletedDeviceRelease>(host, new DeleteDeviceRelease { Id = release.Id });

        _trail.Records.Where(static record => record.Outcome == AuditOutcome.Succeeded).Select(static record => record.ResourceId)
            .Should().Equal(release.Id.ToString(), rollout.Id.ToString(), rollout.Id.ToString(), rollout.Id.ToString(), rollout.Id.ToString(), release.Id.ToString());
        (await CallAsync<StartDeviceRollout, DeviceRollout>(host, new StartDeviceRollout { ReleaseId = release.Id }, "build")).Error.Kind
            .Should().Be(ErrorKind.Forbidden, "a build adds and does not decide");
    }

    // The defaults are those of the C# type, and the window is times of a day.
    [Fact]
    public async Task ARequest_IsReadAsThePageSendsIt() {
        await using var host = await HostAsync();
        var json = host.Services.GetRequiredService<Elarion.Abstractions.Serialization.IElarionJsonSerialization>();

        var read = JsonSerializer.Deserialize(
            """{"releaseId":"0198c7e3-0a4b-7d0e-8a51-6f0c2b9d1e44","options":{"atOnce":4,"window":{"from":"02:00","to":"05:00","timeZone":"Europe/Vienna"}}}""",
            json.GetTypeInfo<StartDeviceRollout>())!;

        read.Options!.First.Should().Be(1);
        read.Options.AtOnce.Should().Be(4);
        read.Options.StopAfter.Should().Be(3);
        read.Options.FirstDevices.Should().BeEmpty();
        read.Options.Window!.To.Should().Be(new TimeOnly(5, 0));
        JsonSerializer.Serialize(new DeviceUpdateFailureList { Items = [] }, json.GetTypeInfo<DeviceUpdateFailureList>())
            .Should().Contain("items");
    }

    [Fact]
    public async Task ADevice_IsRefused_WhateverItIsGranted() {
        await using var host = await HostAsync(static grants => grants.GrantAllToAuthenticated());
        var id = Guid.CreateVersion7();

        ErrorKind[] kinds = [
            await KindAsync<ListDeviceReleases, DeviceReleaseList>(new ListDeviceReleases()),
            await KindAsync<AddDeviceRelease, DeviceRelease>(new AddDeviceRelease { Manifest = "{}", Signature = [1], Image = new ElarionFile(new byte[1], "a/b") }),
            await KindAsync<DeleteDeviceRelease, DeletedDeviceRelease>(new DeleteDeviceRelease { Id = id }),
            await KindAsync<ListDeviceRollouts, DeviceRolloutList>(new ListDeviceRollouts()),
            await KindAsync<ListDeviceUpdateFailures, DeviceUpdateFailureList>(new ListDeviceUpdateFailures { Id = id }),
            await KindAsync<StartDeviceRollout, DeviceRollout>(new StartDeviceRollout { ReleaseId = id }),
            await KindAsync<StopDeviceRollout, DeviceRollout>(new StopDeviceRollout { Id = id }),
            await KindAsync<ResumeDeviceRollout, DeviceRollout>(new ResumeDeviceRollout { Id = id })
        ];

        kinds.Should().HaveCount(Reads.Length + Changes.Length).And.OnlyContain(static kind => kind == ErrorKind.Forbidden);
        (await CallAsync<ListDeviceReleases, DeviceReleaseList>(host, new ListDeviceReleases(), "operator")).IsSuccess.Should().BeTrue();

        async Task<ErrorKind> KindAsync<TRequest, TResponse>(TRequest request) {
            return (await CallAsync<TRequest, TResponse>(host, request, "device")).Error.Kind;
        }
    }

    // Spec 0131, FR-003 and FR-024; spec 0155, FR-005: only the host knows the key of its build.
    [Theory]
    [InlineData("complete", null)]
    [InlineData("no key", "AddElarionDeviceUpdates(options => options.PublicKeys.Add(pem))")]
    [InlineData("devices in memory", "another store of devices")]
    [InlineData("switched off", null)]
    public async Task AHost_NeedsTheKeyOfItsBuild_AndDevicesOnPostgreSql(string host, string? refusal) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        if (host == "devices in memory") builder.Services.AddElarionInMemoryDevices();
        Compose(builder, static elarion => elarion.UsePostgreSql("Host=unused"), host == "switched off");
        if (host != "no key") builder.Services.AddElarionDeviceUpdates(options => options.PublicKeys.Add(fixture.Build.PublicKey));

        // The start check alone, which is the first: this host has no database, so nothing of the devices runs.
        foreach (var service in builder.Services.Where(static service => service.ServiceType == typeof(IHostedService)).Skip(1).ToArray())
            builder.Services.Remove(service);
        using var app = builder.Build();
        var start = async () => {
            await app.StartAsync(Ct);
            await app.StopAsync(Ct);
        };

        if (refusal is null) await start.Should().NotThrowAsync();
        else (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(refusal);
    }

    [Fact]
    public void Spec0155_FR005_AHostWithoutPostgreSql_IsRefused() {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        Compose(builder, static elarion => elarion.UseInMemory(), false);

        var build = () => builder.Build();

        build.Should().Throw<InvalidOperationException>().WithMessage("*no IDeviceReleases is registered*Elarion.Devices.Updates*UsePostgreSql*");
    }

    // FR-003.
    [Fact]
    public void APrivateKey_AndAnotherCurve_AreRefusedAtOnce() {
        Add(fixture.Build.PrivateKey).Should().Throw<InvalidOperationException>().WithMessage("*private key*");
        Add("no pem").Should().Throw<InvalidOperationException>();
        using var other = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP384);
        Add(other.ExportSubjectPublicKeyInfoPem()).Should().Throw<InvalidOperationException>().WithMessage("*P-256*");
        Add(fixture.Build.PublicKey).Should().NotThrow();

        static Action Add(string key) {
            return () => new ServiceCollection().AddElarionDeviceUpdates(options => options.PublicKeys.Add(key));
        }
    }

    private static void Compose(HostApplicationBuilder builder, Action<IElarionBuilder> database, bool isSwitchedOff) {
        builder.Services.AddLogging();
        ElarionComposition.Compose(builder, database, elarion => {
            DeviceUpdatesModuleElarionModuleServices.RecordUses(elarion.Services, isSwitchedOff);
            if (!isSwitchedOff) DeviceUpdatesModuleElarionModuleServices.ConfigureDefaultServices(elarion.Services);
            DeviceUpdatesPackageDefaults.Register(elarion);
        }, static (services, validate) => services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate }));
    }

    private Task<StoreTestHost> HostAsync(Action<AuthorizationOptions>? grants = null) {
        return fixture.CreateHostAsync(StoreHost.Sql, services => {
            DeviceUpdatesModuleElarionModuleServices.ConfigureDefaultServices(services);
            services.AddElarionAuthorization(grants ?? (static options => options
                .Grant("operator", UpdateSets.Operate)
                .Grant("build", DeviceUpdatesModule.AddRelease)));
            services.AddScoped<TestCaller>();
            services.AddScoped<ICurrentUser>(static provider => provider.GetRequiredService<TestCaller>().User);
            services.AddSingleton<IAuditTrail>(_trail);
        });
    }

    private static async Task<Result<TResponse>> CallAsync<TRequest, TResponse>(StoreTestHost host, TRequest request, string role) {
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TestCaller>().Role = role;
        return await scope.ServiceProvider.GetRequiredService<IOperation<TRequest, Result<TResponse>>>().HandleAsync(request, Ct);
    }

    private static async Task<TResponse> OkAsync<TRequest, TResponse>(StoreTestHost host, TRequest request, string role = "operator") {
        var result = await CallAsync<TRequest, TResponse>(host, request, role);
        result.IsSuccess.Should().BeTrue(result.IsSuccess ? null : $"{result.Error.Code}: {result.Error.Message}");
        return result.Value;
    }

    private sealed class TestCaller(IPermissionGrants grants) {
        public string Role { get; set; } = "operator";

        public ICurrentUser User => new FakeCurrentUser {
            UserId = "caller", IsAuthenticated = true, Grants = grants, Roles = [Role],
            Claims = Role == "device" ? [(DevicePrincipal.DeviceIdClaimType, "device-1")] : []
        };
    }
}
