using Elarion.Sql.Tenancy;
using System.Collections.Concurrent;
using System.Diagnostics;
using AwesomeAssertions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Results;
using Elarion.Connections;
using Elarion.Connections.PostgreSql;
using Elarion.Connections.Simulation;
using Elarion.Hosting;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Connections.Calls;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.Migrations;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Connections;

/// <summary>Client calls between nodes that share a PostgreSQL database (spec 0133, FR-008 to FR-010, FR-013, FR-014, FR-017).</summary>
[Trait("Category", "Integration")]
public sealed class ClientCallNodesTests(ClientCallsFixture fixture) : IClassFixture<ClientCallsFixture> {
    private static readonly ClientCallTarget Gateway = ClientCallTarget.Principal("gateway-1");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task ACall_ReachesTheConnectionOfAnotherNode_AndLeavesNothing(StoreHost kind) {
        await using var nodes = await Nodes.StartAsync(fixture, kind);
        var connection = await nodes.B.ConnectAsync("gateway-1", static (name, request) => name switch {
            "mower.scan" => new FoundMowers([$"after {((ScanForMowers)request).Seconds} s"]),
            "battery.level" => 87,
            _ => Unit.Value
        });

        (await nodes.A.CallAsync(Gateway, new ScanForMowers(3))).Value.Names.Should().Equal("after 3 s");
        (await nodes.A.CallAsync(ClientCallTarget.Connection(connection.Connection.ConnectionId), new ReadBattery()))
            .Value.Should().Be(87);
        (await nodes.A.CallAsync(Gateway, new BlinkLamp())).IsSuccess.Should().BeTrue();

        (await nodes.RowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task AClientOfNoNode_IsNotConnected_WithinTwoSeconds() {
        await using var nodes = await Nodes.StartAsync(fixture);
        var started = Stopwatch.GetTimestamp();

        (await nodes.A.CodeAsync(Gateway)).Should().Be(ClientCallErrorCodes.NotConnected);

        // The limit is two seconds; the rest is for a busy machine.
        Stopwatch.GetElapsedTime(started).Should().BeGreaterThan(TimeSpan.FromSeconds(1)).And.BeLessThan(TimeSpan.FromSeconds(4));
        (await nodes.RowsAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData("a\0b")]
    [InlineData(null)]
    public async Task AnIdNoConnectionCanHave_IsNotConnected(string? id) {
        await using var nodes = await Nodes.StartAsync(fixture);

        (await nodes.A.CodeAsync(ClientCallTarget.Principal(id ?? new string('x', 9000)))).Should().Be(ClientCallErrorCodes.NotConnected);
    }

    [Theory]
    [InlineData(ClientCallFailureReason.NotReady, ClientCallErrorCodes.NotConnected)]
    [InlineData(ClientCallFailureReason.Busy, ClientCallErrorCodes.Busy)]
    [InlineData(ClientCallFailureReason.Unknown, ClientCallErrorCodes.CallUnsupported)]
    [InlineData(ClientCallFailureReason.Failed, ClientCallErrorCodes.CallFailed)]
    public async Task WhatTheClientSays_IsHeardOnTheOtherNode(ClientCallFailureReason reason, string code) {
        await using var nodes = await Nodes.StartAsync(fixture);
        await nodes.B.ConnectAsync("gateway-1", (_, _) => throw new ClientCallException(reason, "The blade\0 is stuck."));

        var result = await nodes.A.CallAsync(Gateway, new BlinkLamp());

        ClientCallTests.Code(result).Should().Be(code);
        if (reason == ClientCallFailureReason.Failed) result.Error.Message.Should().Be("The blade is stuck.");
    }

    [Fact]
    public async Task ACallTheOtherNodeDoesNotDeclare_IsUnsupported() {
        await using var nodes = await Nodes.StartAsync(fixture,
            configureB: static services => services.RemoveAll<ClientCallDescriptor>());
        await nodes.B.ConnectAsync("gateway-1", static (_, _) => Unit.Value);

        (await nodes.A.CodeAsync(Gateway)).Should().Be(ClientCallErrorCodes.CallUnsupported);
    }

    [Fact]
    public async Task OfTwoNodesWithThePrincipal_OneIsAsked() {
        await using var nodes = await Nodes.StartAsync(fixture);
        await using var c = await nodes.AddAsync();
        var asked = 0;
        foreach (var node in new[] { nodes.B, c })
            await node.ConnectAsync("gateway-1", (_, _) => Interlocked.Increment(ref asked));

        for (var i = 0; i < 20; i++) (await nodes.A.CallAsync(Gateway, new ReadBattery())).IsSuccess.Should().BeTrue();

        asked.Should().Be(20);
    }

    [Fact]
    public async Task AConnectionHereThatIsNotReady_GivesWayToTheOneOfAnotherNode() {
        await using var nodes = await Nodes.StartAsync(fixture);
        await nodes.A.ConnectAsync("gateway-1", static (_, _) => throw new ClientCallException(ClientCallFailureReason.NotReady));
        await nodes.B.ConnectAsync("gateway-1", static (_, _) => 5);

        (await nodes.A.CallAsync(Gateway, new ReadBattery())).Value.Should().Be(5);
    }

    [Fact]
    public async Task AConnectionThatIsReadyInAMoment_IsAskedThen() {
        await using var nodes = await Nodes.StartAsync(fixture);
        var tries = 0;
        await nodes.B.ConnectAsync("gateway-1", (_, _) => Interlocked.Increment(ref tries) < 3
            ? throw new ClientCallException(ClientCallFailureReason.NotReady)
            : Unit.Value);

        (await nodes.A.CallAsync(Gateway, new BlinkLamp())).IsSuccess.Should().BeTrue();

        tries.Should().Be(3);
    }

    [Fact]
    public async Task AClientThatReturnsWhileTheCallIsOut_IsAsked() {
        await using var nodes = await Nodes.StartAsync(fixture);
        var call = nodes.A.CallAsync(Gateway, new BlinkLamp());
        // The first hint found nobody.
        await Wait.UntilAsync(async () => await nodes.RowsAsync() == 1);
        await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);

        await nodes.B.ConnectAsync("gateway-1", static (_, _) => Unit.Value);

        (await call).IsSuccess.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALostHint_CostsTimeAndNotTheCall(bool ofTheCall) {
        var lossy = new LossyHints { Losing = 1 };
        await using var nodes = await Nodes.StartAsync(fixture,
            configureA: ofTheCall ? lossy.Add : null, configureB: ofTheCall ? null : lossy.Add);
        await nodes.B.ConnectAsync("gateway-1", static (_, _) => Unit.Value);

        (await nodes.A.CallAsync(Gateway, new BlinkLamp())).IsSuccess.Should().BeTrue();

        lossy.Losing.Should().Be(0);
    }

    [Fact]
    public async Task ANodeThatListensAgain_FindsTheCallItMissed() {
        var lossy = new LossyHints { Losing = int.MaxValue };
        await using var nodes = await Nodes.StartAsync(fixture, configureA: lossy.Add);
        await nodes.B.ConnectAsync("gateway-1", static (_, _) => Unit.Value);
        var call = nodes.A.CallAsync(Gateway, new BlinkLamp());
        await Wait.UntilAsync(async () => await nodes.RowsAsync() == 1);

        nodes.B.Relay.Listening();

        (await call).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task ACallTakenByANodeThatWasKilled_HasNoAnswer_WhenItsTimeIsOver() {
        await using var nodes = await Nodes.StartAsync(fixture);
        var call = nodes.A.CodeAsync(Gateway);
        await Wait.UntilAsync(async () => await nodes.RowsAsync() == 1);

        await nodes.ExecuteAsync("UPDATE elarion_client_calls SET taken_at = now()");

        (await call).Should().Be(ClientCallErrorCodes.NoAnswer);
        (await nodes.RowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task AClientThatIsSilent_HasNoAnswer() {
        await using var nodes = await Nodes.StartAsync(fixture);
        await nodes.B.ConnectAsync("gateway-1", static async (_, _) => {
            await Task.Delay(Timeout.InfiniteTimeSpan, Ct);
            return 1;
        });

        ClientCallTests.Code(await nodes.A.CallAsync(Gateway, new ReadBattery())).Should().Be(ClientCallErrorCodes.NoAnswer);
    }

    [Fact]
    public async Task WhenTheConnectionOrItsNodeEnds_TheCallEndsAtOnce() {
        await using var nodes = await Nodes.StartAsync(fixture);
        foreach (var nodeStops in new[] { false, true }) {
            var asked = new TaskCompletionSource();
            var connection = await nodes.B.ConnectAsync("gateway-1", async (_, _) => {
                asked.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, Ct);
                return Unit.Value;
            });
            var started = Stopwatch.GetTimestamp();
            var call = nodes.A.CallAsync(Gateway, new BlinkLamp(), TimeSpan.FromSeconds(60));
            await asked.Task.WaitAsync(Wait.Default, Ct);

            if (nodeStops) await nodes.B.Relay.StopAsync(Ct);
            else await nodes.B.Registry.UnregisterAsync(connection.Connection.ConnectionId, ClientConnectionEnd.ByClient, Ct);

            ClientCallTests.Code(await call).Should().Be(ClientCallErrorCodes.NoAnswer);
            Stopwatch.GetElapsedTime(started).Should().BeLessThan(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task ACallWhoseCallerHasGone_IsNotSentAnyMore() {
        await using var nodes = await Nodes.StartAsync(fixture);
        var connection = new QueueingConnection("gateway-1");
        await nodes.B.Registry.RegisterAsync(connection, Ct);
        using var leaves = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var call = nodes.A.CallAsync(Gateway, new BlinkLamp(), cancellationToken: leaves.Token);
        await connection.Waiting.Task.WaitAsync(Wait.Default, Ct);

        await leaves.CancelAsync();
        await FluentActions.Awaiting(() => call).Should().ThrowAsync<OperationCanceledException>();
        (await nodes.RowsAsync()).Should().Be(0);
        connection.Turn.SetResult();

        (await connection.Sent.Task.WaitAsync(Wait.Default, Ct)).Should().BeFalse();
    }

    [Fact]
    public async Task WhatAKilledNodeLeft_IsDeleted() {
        await using var nodes = await Nodes.StartAsync(fixture);
        foreach (var (name, over) in new[] { ("old", "2 minutes"), ("young", "10 seconds") })
            await nodes.ExecuteAsync($"""
                INSERT INTO elarion_client_calls (id, principal_id, name, arguments, created_at, expires_at)
                VALUES (gen_random_uuid(), 'x', '{name}', '{"{}"}', now(), now() - interval '{over}')
                """);

        await nodes.A.Relay.CleanUpAsync(Ct);

        (await nodes.Host.ScalarAsync<string>("SELECT string_agg(name, ',') FROM elarion_client_calls")).Should().Be("young");
        PostgreSqlClientCallRelay.CleanUpInterval.Should().BeLessThan(TimeSpan.FromMinutes(9));
    }

    [Fact]
    public async Task TheTable_IsUnlogged() {
        await using var nodes = await Nodes.StartAsync(fixture);

        (await nodes.Host.ScalarAsync<char>("SELECT relpersistence FROM pg_class WHERE relname = 'elarion_client_calls'"))
            .Should().Be('u');
    }

    /// <summary>Two nodes on one database, listening for each other.</summary>
    private sealed class Nodes(ClientCallsFixture fixture, StoreTestHost host, Node a, Node b) : IAsyncDisposable {
        public StoreTestHost Host => host;

        public Node A => a;

        public Node B => b;

        public static async Task<Nodes> StartAsync(ClientCallsFixture fixture, StoreHost kind = StoreHost.Sql,
            Action<IServiceCollection>? configureA = null, Action<IServiceCollection>? configureB = null) {
            var host = await fixture.CreateHostAsync(kind, configureA);
            return new Nodes(fixture, host, await Node.StartAsync(host),
                await Node.StartAsync(fixture.CreatePeer(host, configureB)));
        }

        public Task<Node> AddAsync() {
            return Node.StartAsync(fixture.CreatePeer(host));
        }

        public Task<long> RowsAsync() {
            return host.ScalarAsync<long>("SELECT count(*) FROM elarion_client_calls");
        }

        public async Task ExecuteAsync(string sql) {
            await using var connection = new NpgsqlConnection(host.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync(Ct);
        }

        public async ValueTask DisposeAsync() {
            await b.DisposeAsync();
            await a.DisposeAsync();
        }
    }

    private sealed class Node(StoreTestHost host) : IAsyncDisposable {
        public PostgreSqlClientCallRelay Relay => host.Services.GetRequiredService<PostgreSqlClientCallRelay>();

        public IClientConnectionRegistry Registry => host.Services.GetRequiredService<IClientConnectionRegistry>();

        public static async Task<Node> StartAsync(StoreTestHost host) {
            var node = new Node(host);
            await node.Relay.StartAsync(Ct);
            await Wait.UntilAsync(() => node.Relay.Listens > 0);
            return node;
        }

        public Task<SimulatedClientConnection> ConnectAsync(string principalId, Func<string, object, object> answer) {
            return ConnectAsync(principalId, (name, request) => Task.FromResult(answer(name, request)));
        }

        public async Task<SimulatedClientConnection> ConnectAsync(string principalId, Func<string, object, Task<object>> answer) {
            var connection = new SimulatedClientConnection(principalId) {
                InvokeResponder = (name, request) => new ValueTask<object>(answer(name, request))
            };
            await Registry.RegisterAsync(connection, Ct);
            return connection;
        }

        public async Task<Result<TResult>> CallAsync<TResult>(ClientCallTarget target, IClientCall<TResult> call,
            TimeSpan? timeout = null, CancellationToken? cancellationToken = null) {
            await using var scope = host.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IClientCalls>()
                .CallAsync(target, call, new ClientCallOptions { Timeout = timeout }, cancellationToken ?? Ct);
        }

        public async Task<string?> CodeAsync(ClientCallTarget target) {
            return ClientCallTests.Code(await CallAsync(target, new BlinkLamp(), TimeSpan.FromSeconds(3)));
        }

        public async ValueTask DisposeAsync() {
            await Relay.StopAsync(CancellationToken.None);
            await host.DisposeAsync();
        }
    }

    /// <summary>The hints of a node that loses the first ones it sends.</summary>
    private sealed class LossyHints : INodeHints {
        private INodeHints? _inner;
        private int _losing;

        public int Losing {
            get => _losing;
            init => _losing = value;
        }

        public void Add(IServiceCollection services) {
            var registered = services.Last(static service => service.ServiceType == typeof(INodeHints));
            services.AddSingleton<INodeHints>(provider => {
                _inner = (INodeHints)registered.ImplementationFactory!(provider);
                return this;
            });
        }

        public bool ReachesOtherNodes => true;

        public void Send(string channel, string text) {
            if (Interlocked.Decrement(ref _losing) >= 0) return;

            Interlocked.Increment(ref _losing);
            _inner!.Send(channel, text);
        }

        public Task SendAsync(string channel, string text, Task<bool>? commit = null) {
            return _inner!.SendAsync(channel, text, commit);
        }

        public IAsyncDisposable Listen(string channel, INodeHintListener listener) {
            return _inner!.Listen(channel, listener);
        }

        public ValueTask<bool> CatchUpAsync(CancellationToken cancellationToken = default) {
            return _inner!.CatchUpAsync(cancellationToken);
        }
    }

    /// <summary>A connection whose codec lets a call wait for its turn, and forgets the caller's token.</summary>
    private sealed class QueueingConnection(string principalId) : IClientConnectionSink {
        private readonly SimulatedClientConnection _inner = new(principalId);

        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Turn { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ClientConnectionState ConnectionState => _inner.ConnectionState;

        public DateTimeOffset LastHeardAt => _inner.LastHeardAt;

        public ValueTask SendAsync<TPayload>(string name, TPayload payload, CancellationToken ct = default) where TPayload : class {
            return _inner.SendAsync(name, payload, ct);
        }

        public ValueTask CloseAsync(ClientConnectionCloseReason reason = ClientConnectionCloseReason.Requested,
            CancellationToken ct = default) {
            return _inner.CloseAsync(reason, ct);
        }

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(string name, TRequest request,
            ClientInvokeOptions? options = null, CancellationToken ct = default) where TRequest : class {
            Waiting.SetResult();
            await Turn.Task;
            try {
                await options!.BeforeSend!(CancellationToken.None);
            }
            catch (OperationCanceledException) {
                Sent.SetResult(false);
                throw;
            }

            Sent.SetResult(true);
            return (TResponse)(object)Unit.Value;
        }
    }
}

/// <summary>Under a store per tenant the calls go through the catalog (spec 0133, FR-014).</summary>
[Trait("Category", "Integration")]
public sealed class TenantStoreClientCallTests(PostgreSqlMigrationsFixture fixture) : IClassFixture<PostgreSqlMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ACallOfATenant_ReachesTheConnectionOfAnotherNode() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var catalog = await fixture.CreateDatabaseAsync(Ct);
        await using var a = Create();
        await using var b = Create();
        await a.MigrateAsync(Ct);
        await a.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        var relays = new[] { a, b }.Select(static host => host.Services.GetRequiredService<PostgreSqlClientCallRelay>()).ToArray();
        foreach (var relay in relays) await relay.StartAsync(Ct);
        await Wait.UntilAsync(() => relays.All(static relay => relay.Listens > 0));
        await b.Services.GetRequiredService<IClientConnectionRegistry>().RegisterAsync(
            new SimulatedClientConnection("gateway-1") { InvokeResponder = static (_, _) => ValueTask.FromResult<object>(9) }, Ct);

        await using (var scope = a.Enter("acme"))
            (await scope.ServiceProvider.GetRequiredService<IClientCalls>()
                .CallAsync(ClientCallTarget.Principal("gateway-1"), new ReadBattery(), cancellationToken: Ct)).Value.Should().Be(9);

        foreach (var relay in relays) await relay.StopAsync(Ct);
        return;

        TenantHost Create() {
            return TenantHost.Create(services => {
                services.AddLogging();
                services.AddElarionTenantStores(PostgreSqlTenantStores.On(catalog));
                services.AddSeveralNodes();
                services.AddElarionPostgreSqlClientCalls();
                ClientCallTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
            });
        }
    }
}

/// <summary>What a host has of the relay (spec 0133, FR-014).</summary>
public sealed class ClientCallRelayRegistrationTests {
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheRelay_ComesWithThePackage_OnPostgreSql(bool postgreSql) {
        using var host = Compose(elarion => {
            if (postgreSql) elarion.UsePostgreSql("Host=nowhere");
            else elarion.UseInMemory();
        });

        (host.Services.GetService<IClientCallRelay>() is not null).Should().Be(postgreSql);
        host.Services.GetServices<IHostedService>().OfType<PostgreSqlClientCallRelay>().Should().HaveCount(postgreSql ? 1 : 0);
    }

    [Fact]
    public void ARelayOfTheHost_Stays() {
        using var host = Compose(static elarion => elarion.UsePostgreSql("Host=nowhere"),
            static services => services.AddSingleton<IClientCallRelay, NoRelay>());

        host.Services.GetRequiredService<IClientCallRelay>().Should().BeOfType<NoRelay>();
        host.Services.GetServices<IHostedService>().OfType<PostgreSqlClientCallRelay>().Should().BeEmpty();
    }

    private static IHost Compose(Action<IElarionBuilder> database, Action<IServiceCollection>? configure = null) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings {
            EnvironmentName = Environments.Production
        });
        builder.Services.AddLogging();
        configure?.Invoke(builder.Services);
        ElarionComposition.Compose(builder, database, static elarion => {
                elarion.DeclareUse(ElarionCapability.ClientCalls);
                PostgreSqlConnectionsPackageDefaults.Register(elarion);
            },
            static (services, validate) => services.BuildServiceProvider(
                new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
        return builder.Build();
    }

    private sealed class NoRelay : IClientCallRelay {
        public ValueTask<ClientCallAnswer> RelayAsync(ClientCallRequest request, CancellationToken cancellationToken) {
            return ValueTask.FromResult(new ClientCallAnswer { Outcome = ClientCallOutcome.NotConnected });
        }
    }
}
