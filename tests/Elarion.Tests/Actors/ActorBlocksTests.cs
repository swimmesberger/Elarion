using AwesomeAssertions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.DurableObjects;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Actors;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Tenancy;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Elarion.Tests.Actors.Blocks;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Actors;

/// <summary>PostgreSQL with the actor of <c>ActorTestsModule</c>, its queue, its durable object and a role lease.</summary>
public sealed class ActorBlocksFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        services.AddElarionQueues(configure: static options => options.RunWorker = false);
        services.AddElarionDurableObjects();
        services.AddKeyedSingleton<IRoleLease>("line", new MutableRoleLease { Role = "line", IsHeld = true });
        ActorTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
    }
}

/// <summary>Spec 0157, FR-009, and ADR-0323: an actor works with the durable blocks through a scope of each method.</summary>
[Trait("Category", "Integration")]
public sealed class ActorBlocksTests(ActorBlocksFixture fixture) : IClassFixture<ActorBlocksFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0157_FR009_AnActor_SendsMessages_AndCallsADurableObject() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        var press = Machine(host, "press");

        await press.Take(5, null, Ct);
        await press.Take(7, null, Ct);
        await press.AddToTotal(5, Ct);
        (await press.AddToTotal(7, Ct)).Value.Should().Be(12);

        (await press.Last(Ct)).Should().Be(7);
        (await WaitingAsync(host)).Should().Be(2);
        await using var scope = host.CreateScope();
        (await scope.Get<IDurableObjects>().Get<IMachineTotal>("press").AddAsync(1, Ct)).Value
            .Should().Be(13, "the total is in the database and not in the actor");
    }

    [Fact]
    public async Task Spec0157_FR009_MoreActorsThanConnections_WorkSideBySide_BecauseNoneKeepsOne() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using var node = fixture.CreatePeer(host, poolSize: 2);
        var machines = Enumerable.Range(0, 12).Select(number => Machine(node, $"machine-{number}")).ToList();

        foreach (var machine in machines) {
            await machine.Take(1, null, Ct);
            await machine.AddToTotal(1, Ct);
        }

        foreach (var machine in machines) (await machine.Last(Ct)).Should().Be(1, "every actor is still active");
        (await WaitingAsync(host)).Should().Be(12);
    }

    [Fact]
    public async Task Spec0157_FR009_WhatAnActorSends_DoesNotRollBackWithItsCaller() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        var press = Machine(host, "press");

        await using (var scope = host.CreateScope()) {
            await using var work = await scope.Get<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct);
            await press.Take(5, null, Ct);
            await work.RollbackAsync(Ct);
        }

        (await WaitingAsync(host)).Should().Be(1, "the message has the transaction of the actor's own scope");
        (await press.Last(Ct)).Should().Be(5);
    }

    [Fact]
    public async Task Spec0157_FR009_TheTenantOfTheCaller_ReachesTheActorAsAnArgumentOnly() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql, static services => {
            services.AddSingleton<ITenantResolver, NoTenantResolver>();
            services.AddElarionTenantScoping();
        });
        var press = Machine(host, "press");

        await using (var scope = host.CreateScope()) {
            using var entered = scope.Get<ITenantContext>().Scope("acme");
            await press.Take(1, null, Ct);
            await press.Take(2, "acme", Ct);
        }

        (await host.ScalarAsync<long>("SELECT count(*) FROM elarion_queue_messages WHERE tenant_id = 'acme'")).Should().Be(1);
        (await WaitingAsync(host)).Should().Be(2);
    }

    [Fact]
    public async Task Spec0157_FR015_WithAStorePerTenant_AMethodEntersTheTenant_AfterItGotItsServices() {
        await using var host = new TenantMachinesHost();
        await host.InitializeAsync();
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
        var press = host.Services.GetRequiredService<IActorSystem>().Get<IMachine>("press");

        await press.Take(1, "acme", Ct);
        await press.Take(2, "acme", Ct);
        await press.Take(3, "globex", Ct);
        (await press.AddToTotalOf("acme", 5, Ct)).Value.Should().Be(5);
        (await press.AddToTotalOf("globex", 1, Ct)).Value.Should().Be(1);
        (await press.AddToTotalOf("acme", 2, Ct)).Value.Should().Be(7, "each tenant has a total of its own");

        (await host.QueuesIn("acme").MessagesAsync<ReadingTaken>(Ct)).Should().HaveCount(2);
        (await host.QueuesIn("globex").MessagesAsync<ReadingTaken>(Ct)).Should().ContainSingle();
    }

    [Fact]
    public async Task Spec0157_FR009_AnActor_GetsTheServicesOfTheKeysItNames() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        (await Machine(host, "press").Roles(Ct)).Should().Equal("line", "none");

        await using var night = fixture.CreatePeer(host,
            static services => services.AddKeyedSingleton<IRoleLease>("night-shift", new MutableRoleLease { Role = "night-shift" }));
        (await Machine(night, "press").Roles(Ct)).Should().Equal("line", "night-shift");
    }

    private static IMachine Machine(StoreTestHost host, string key) {
        return host.Services.GetRequiredService<IActorSystem>().Get<IMachine>(key);
    }

    private static Task<long> WaitingAsync(StoreTestHost host) {
        return host.ScalarAsync<long>("SELECT count(*) FROM elarion_queue_messages WHERE queue = 'tests.actor-readings'");
    }

    private sealed class TenantMachinesHost() : TenantStoreTestFixture(PostgreSqlTestServer.Default, "acme", "globex") {
        private ServiceProvider? _provider;

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
            _provider = TenantHost.Register(services => {
                services.AddLogging();
                services.AddElarionTenantStores(PostgreSqlTenantStores.On(database.ConnectionString));
                services.AddElarionQueues(configure: static options => options.RunWorker = false);
                services.AddElarionDurableObjects();
                services.AddKeyedSingleton<IRoleLease>("line", new MutableRoleLease { Role = "line", IsHeld = true });
                ActorTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
            }).BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            return ValueTask.FromResult<IServiceProvider>(_provider);
        }

        protected override async ValueTask StopHostAsync() {
            if (_provider is not null) await _provider.DisposeAsync();
        }
    }
}
