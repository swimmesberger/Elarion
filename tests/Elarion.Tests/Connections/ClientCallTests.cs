using System.Diagnostics;
using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Results;
using Elarion.Connections;
using Elarion.Connections.Diagnostics;
using Elarion.Connections.Simulation;
using Elarion.Tests.Connections.Calls;
using Elarion.Tests.Devices;
using Elarion.Tests.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Connections;

/// <summary>Client calls to the connections of the own node (spec 0133, FR-003 to FR-013, FR-016 and FR-018).</summary>
public sealed class ClientCallTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ACall_IsAnsweredInItsDeclaredType() {
        await using var host = new CallHost();
        var gateway = await host.ConnectAsync("gateway-1", (name, request) => {
            name.Should().Be("mower.scan");
            return new FoundMowers([$"after {((ScanForMowers)request).Seconds} s"]);
        });

        var byPrincipal = await host.CallAsync(ClientCallTarget.Principal("gateway-1"), new ScanForMowers(3));
        var byConnection = await host.CallAsync(ClientCallTarget.Connection(gateway.Connection.ConnectionId), new ScanForMowers(4));

        byPrincipal.Value.Names.Should().Equal("after 3 s");
        byConnection.Value.Names.Should().Equal("after 4 s");
    }

    [Fact]
    public async Task ACall_CanAnswerNothingOrAValue() {
        await using var host = new CallHost();
        await host.ConnectAsync("lamp", static (name, _) => name == "lamp.blink" ? Unit.Value : 87);

        (await host.CallAsync(ClientCallTarget.Principal("lamp"), new BlinkLamp())).IsSuccess.Should().BeTrue();
        (await host.CallAsync(ClientCallTarget.Principal("lamp"), new ReadBattery())).Value.Should().Be(87);
    }

    [Fact]
    public async Task ATargetWithoutAConnection_IsNotConnected() {
        await using var host = new CallHost();
        var gone = await host.ConnectAsync("gateway-1", static (_, _) => 1);
        await host.EndAsync(gone);

        Code(await host.CallAsync(ClientCallTarget.Principal("gateway-1"), new ReadBattery()))
            .Should().Be(ClientCallErrorCodes.NotConnected);
        Code(await host.CallAsync(ClientCallTarget.Connection(gone.Connection.ConnectionId), new ReadBattery()))
            .Should().Be(ClientCallErrorCodes.NotConnected);
    }

    [Fact]
    public async Task OfSeveralConnections_OneIsAsked() {
        await using var host = new CallHost();
        var asked = 0;
        for (var i = 0; i < 3; i++)
            await host.ConnectAsync("person", (_, _) => Interlocked.Increment(ref asked));

        (await host.CallAsync(ClientCallTarget.Principal("person"), new ReadBattery())).IsSuccess.Should().BeTrue();

        asked.Should().Be(1);
    }

    [Fact]
    public async Task AConnectionThatIsNotReadyOrHasNoCalls_IsPassedOver() {
        await using var host = new CallHost();
        await host.ConnectAsync("person", static (_, _) => 42);
        await host.ConnectAsync("person", static (_, _) => throw new ClientCallException(ClientCallFailureReason.NotReady));
        await host.ConnectAsync("person", null);

        (await host.CallAsync(ClientCallTarget.Principal("person"), new ReadBattery())).Value.Should().Be(42);
    }

    [Fact]
    public async Task TheRelay_IsAskedOnlyForWhatIsNotHere() {
        var relay = new RecordingRelay();
        await using var host = new CallHost(relay);
        var here = await host.ConnectAsync("here", static (_, _) => 42);
        var noCalls = await host.ConnectAsync("no-calls", null);

        (await host.CallAsync(ClientCallTarget.Principal("here"), new ReadBattery())).Value.Should().Be(42);
        (await host.CallAsync(ClientCallTarget.Connection(here.Connection.ConnectionId), new ReadBattery())).Value.Should().Be(42);
        Code(await host.CallAsync(ClientCallTarget.Connection(noCalls.Connection.ConnectionId), new ReadBattery()))
            .Should().Be(ClientCallErrorCodes.CallUnsupported);
        relay.Asked.Should().BeEmpty("a connection of this node needs no other");

        // Another node may have a connection of the principal that has calls; when none has, this one's answer stands.
        Code(await host.CallAsync(ClientCallTarget.Principal("no-calls"), new ReadBattery()))
            .Should().Be(ClientCallErrorCodes.CallUnsupported);
        Code(await host.CallAsync(ClientCallTarget.Connection("elsewhere"), new ScanForMowers(3)))
            .Should().Be(ClientCallErrorCodes.NotConnected);
        relay.Asked.Select(static request => request.Target.PrincipalId ?? request.Target.ConnectionId)
            .Should().Equal("no-calls", "elsewhere");
        relay.Asked[1].Should().BeEquivalentTo(new { Name = "mower.scan", Arguments = """{"seconds":3}""" });
    }

    [Theory]
    [InlineData("\"secret\"")]
    [InlineData(null)]
    public async Task ARelayedAnswerOfAnotherShape_IsNoAnswer_AndIsNotLogged(string? answer) {
        await using var host = new CallHost(new RecordingRelay {
            Answer = new ClientCallAnswer { Outcome = ClientCallOutcome.Answered, Result = answer }
        });

        Code(await host.CallAsync(ClientCallTarget.Principal("elsewhere"), new ReadBattery())).Should().Be(ClientCallErrorCodes.NoAnswer);

        host.Logs.All.Should().ContainSingle().Which.Should().Contain("battery.level").And.NotContain("secret");
    }

    private sealed class RecordingRelay : IClientCallRelay {
        public List<ClientCallRequest> Asked { get; } = [];

        public ClientCallAnswer Answer { get; init; } = new() { Outcome = ClientCallOutcome.NotConnected };

        public ValueTask<ClientCallAnswer> RelayAsync(ClientCallRequest request, CancellationToken cancellationToken) {
            Asked.Add(request);
            return ValueTask.FromResult(Answer);
        }
    }

    [Theory]
    [InlineData(ClientCallFailureReason.NotReady, ClientCallErrorCodes.NotConnected)]
    [InlineData(ClientCallFailureReason.Busy, ClientCallErrorCodes.Busy)]
    [InlineData(ClientCallFailureReason.Unknown, ClientCallErrorCodes.CallUnsupported)]
    [InlineData(ClientCallFailureReason.Failed, ClientCallErrorCodes.CallFailed)]
    public async Task WhatACodecSays_IsWhatTheCallerHears(ClientCallFailureReason reason, string code) {
        await using var host = new CallHost();
        await host.ConnectAsync("gateway-1", (_, _) => throw new ClientCallException(reason, "The blade is stuck."));

        var result = await host.CallAsync(ClientCallTarget.Principal("gateway-1"), new ReadBattery());

        Code(result).Should().Be(code);
        result.Error.Kind.Should().Be(ErrorKind.Conflict);
        if (reason == ClientCallFailureReason.Failed) result.Error.Message.Should().Be("The blade is stuck.");
        else result.Error.Message.Should().NotContain("blade");
    }

    [Fact]
    public async Task TheClientsError_IsCutAt500Characters() {
        await using var host = new CallHost();
        await host.ConnectAsync("gateway-1", static (_, _) =>
            throw new ClientCallException(ClientCallFailureReason.Failed, new string('x', 499) + "😀" + new string('y', 100)));

        var result = await host.CallAsync(ClientCallTarget.Principal("gateway-1"), new ReadBattery());

        // The 500th character is half of the emoji, which is left out whole.
        result.Error.Message.Should().Be(new string('x', 499));
    }

    [Fact]
    public async Task AProtocolWithoutCalls_IsUnsupported() {
        await using var host = new CallHost();
        await host.ConnectAsync("gateway-1", null);

        Code(await host.CallAsync(ClientCallTarget.Principal("gateway-1"), new ReadBattery()))
            .Should().Be(ClientCallErrorCodes.CallUnsupported);
    }

    [Fact]
    public async Task AClientThatDoesNotAnswer_EndsTheCallWithinItsTime() {
        await using var host = new CallHost();
        var never = new TaskCompletionSource<object>();
        await host.ConnectAsync("gateway-1", (_, _) => never.Task);
        var started = Stopwatch.GetTimestamp();

        var result = await host.CallAsync(ClientCallTarget.Principal("gateway-1"), new ScanForMowers(1),
            new ClientCallOptions { Timeout = TimeSpan.FromSeconds(1) });

        Code(result).Should().Be(ClientCallErrorCodes.NoAnswer);
        Stopwatch.GetElapsedTime(started).Should().BeGreaterThan(TimeSpan.FromMilliseconds(900))
            .And.BeLessThan(TimeSpan.FromSeconds(2), "the declared time is two seconds, and the caller said one");
        // Too late: nobody waits for it.
        never.SetResult(new FoundMowers(["late"]));
    }

    [Fact]
    public async Task ACodecThatForgetsTheTime_DoesNotHoldTheCaller() {
        await using var host = new CallHost();
        var sink = new ForgetfulSink("gateway-1");
        await host.Registry.RegisterAsync(sink, Ct);

        Code(await host.CallAsync(ClientCallTarget.Principal("gateway-1"), new ReadBattery()))
            .Should().Be(ClientCallErrorCodes.NoAnswer);

        sink.Token.IsCancellationRequested.Should().BeTrue("a call it still holds back is not to be sent any more");
    }

    [Fact]
    public async Task AConnectionThatEnds_EndsItsCallAtOnce() {
        await using var host = new CallHost();
        var asked = new TaskCompletionSource();
        var gateway = await host.ConnectAsync("gateway-1", (_, _) => {
            asked.TrySetResult();
            return new TaskCompletionSource<object>().Task;
        });
        var other = await host.ConnectAsync("gateway-2", static (_, _) => 1);
        var call = host.CallAsync(ClientCallTarget.Principal("gateway-1"), new BlinkLamp(),
            new ClientCallOptions { Timeout = TimeSpan.FromSeconds(60) });
        await asked.Task.WaitAsync(Ct);

        await host.EndAsync(other);
        call.IsCompleted.Should().BeFalse("another connection ended");
        await host.EndAsync(gateway);

        Code(await call.WaitAsync(TimeSpan.FromSeconds(20), Ct)).Should().Be(ClientCallErrorCodes.NoAnswer);
    }

    [Fact]
    public async Task ACallerThatGoesAway_StopsWaiting() {
        await using var host = new CallHost();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await host.ConnectAsync("gateway-1", (_, _) => {
            caller.Cancel();
            return new TaskCompletionSource<object>().Task;
        });

        var call = () => host.CallAsync(ClientCallTarget.Principal("gateway-1"), new BlinkLamp(), null, caller.Token);

        await call.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task ACallerThatHasGone_AsksNobody() {
        await using var host = new CallHost();
        var asked = false;
        await host.ConnectAsync("gateway-1", (_, _) => asked = true);

        var call = () => host.CallAsync(ClientCallTarget.Principal("gateway-1"), new BlinkLamp(), null, new CancellationToken(true));

        await call.Should().ThrowAsync<OperationCanceledException>();
        asked.Should().BeFalse();
    }

    [Fact]
    public async Task AnAnswerThatCannotBeUsed_IsNoAnswer_AndIsLoggedWithoutItsContent() {
        await using var host = new CallHost();
        const string marker = "SECRET-MARKER";
        var answers = new Queue<Func<object?>>([
            static () => new FoundMowers([marker + new string('x', 17_000)]),
            static () => null,
            static () => throw new FormatException(marker),
            static () => marker
        ]);
        await host.ConnectAsync("gateway-1", (_, _) => answers.Dequeue()()!);

        while (answers.Count > 0)
            Code(await host.CallAsync(ClientCallTarget.Principal("gateway-1"), new ScanForMowers(1)))
                .Should().Be(ClientCallErrorCodes.NoAnswer);

        host.Logs.Of(LogLevel.Warning).Should().HaveCount(4).And.OnlyContain(static line => line.Contains("mower.scan"))
            .And.NotContain(static line => line.Contains(marker));
    }

    [Fact]
    public async Task Arguments_AreAtMost16KB() {
        await using var host = new CallHost();
        var asked = 0;
        await host.ConnectAsync("gateway-1", (_, _) => {
            asked++;
            return new FoundMowers([]);
        });
        // {"seconds":1,"note":"…"} is 23 bytes around the note.
        var most = await host.CallAsync(ClientCallTarget.Principal("gateway-1"), new ScanForMowers(1, new string('x', 16_361)));
        var more = () => host.CallAsync(ClientCallTarget.Principal("gateway-1"), new ScanForMowers(1, new string('x', 16_362)));

        most.IsSuccess.Should().BeTrue();
        await more.Should().ThrowAsync<ArgumentException>().WithMessage("*mower.scan*");
        asked.Should().Be(1);
    }

    [Theory]
    [InlineData(0.9)]
    [InlineData(60.1)]
    public async Task ATimeOutsideTheBounds_Throws(double seconds) {
        await using var host = new CallHost();

        var call = () => host.CallAsync(ClientCallTarget.Principal("gateway-1"), new BlinkLamp(),
            new ClientCallOptions { Timeout = TimeSpan.FromSeconds(seconds) });

        await call.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task InsideAnOpenTransaction_ItThrows() {
        await using var host = new CallHost();
        var asked = 0;
        await host.ConnectAsync("lamp", (_, _) => {
            asked++;
            return Unit.Value;
        });
        await using var scope = host.Services.CreateAsyncScope();
        var calls = scope.ServiceProvider.GetRequiredService<IClientCalls>();
        var unitOfWork = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct);

        var inside = async () => await calls.CallAsync(ClientCallTarget.Principal("lamp"), new BlinkLamp(), cancellationToken: Ct);
        await inside.Should().ThrowAsync<InvalidOperationException>().WithMessage("*NoTransaction*");
        asked.Should().Be(0);

        await unitOfWork.CommitAsync(Ct);
        (await calls.CallAsync(ClientCallTarget.Principal("lamp"), new BlinkLamp(), cancellationToken: Ct)).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task OneNameInTwoAssemblies_StopsTheHostAtItsStart() {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddElarionConnections();
        ClientCallTestsModuleElarionModuleServices.ConfigureDefaultServices(builder.Services);
        builder.Services.AddSingleton<ClientCallDescriptor>(new ClientCallDescriptor<OtherScan, FoundMowers> {
            Name = "mower.scan", Timeout = TimeSpan.FromSeconds(10)
        });
        using var host = builder.Build();

        var start = () => host.StartAsync(Ct);

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*mower.scan*declared twice*");
    }

    [Fact]
    public async Task ACallNoModuleDeclares_Throws() {
        await using var host = new CallHost();

        var call = () => host.CallAsync(ClientCallTarget.Principal("x"), new OtherScan());

        await call.Should().ThrowAsync<InvalidOperationException>().WithMessage("*OtherScan*ClientCall*");
    }

    [Fact]
    public async Task ATraceAndAMetric_SayHowItEnded_AndNothingOfItsContent() {
        using var traces = new ActivityCollector(ConnectionTelemetry.ActivitySourceName);
        using var meters = new MeterCollector(ConnectionTelemetry.MeterName);
        await using var host = new CallHost();
        const string marker = "SECRET-MARKER";
        await host.ConnectAsync("gateway-1", static (_, request) => ((ScanForMowers)request).Seconds switch {
            1 => new FoundMowers([marker]),
            _ => throw new ClientCallException(ClientCallFailureReason.Failed, marker)
        });

        using var root = new Activity("test").Start();
        await host.CallAsync(ClientCallTarget.Principal("gateway-1"), new ScanForMowers(1, marker));
        await host.CallAsync(ClientCallTarget.Principal("gateway-1"), new ScanForMowers(2, marker));

        var spans = traces.Activities.Where(span => span.TraceId == root.TraceId).ToList();
        spans.Select(static span => span.DisplayName).Should().Equal("client_call mower.scan", "client_call mower.scan");
        spans.Select(static span => span.GetTag("elarion.client_call.outcome")).Should().Equal("answered", ClientCallErrorCodes.CallFailed);
        spans.SelectMany(static span => span.TagObjects).Should().NotContain(static tag => $"{tag.Value}".Contains(marker));
        spans.Should().NotContain(static span => span.StatusDescription != null && span.StatusDescription.Contains(marker));
        meters.Measurements.Should().Contain(static measured => measured.InstrumentName == "client_call.duration"
            && measured.HasTag("elarion.client_call.name", "mower.scan") && measured.HasTag("elarion.client_call.outcome", "answered"));
        host.Logs.All.Should().NotContain(static line => line.Contains(marker));
    }

    internal static string? Code<T>(Result<T> result) {
        return result.IsSuccess ? null : result.Error.Code;
    }

    /// <summary>A call the fixtures' module does not declare.</summary>
    private sealed record OtherScan : IClientCall<FoundMowers>;

    /// <summary>A connection whose codec looks neither at the time nor at the cancellation.</summary>
    private sealed class ForgetfulSink(string principalId) : IClientConnectionSink {
        public CancellationToken Token { get; private set; }

        public ClientConnectionState ConnectionState { get; } = new(new ClientConnection {
            ConnectionId = Guid.CreateVersion7().ToString("N"), Transport = "test", PrincipalId = principalId,
            Principal = new ClaimsPrincipal(new ClaimsIdentity("test")), ConnectedAt = DateTimeOffset.UtcNow
        });

        public DateTimeOffset LastHeardAt => DateTimeOffset.UtcNow;

        public ValueTask SendAsync<TPayload>(string name, TPayload payload, CancellationToken ct = default) where TPayload : class {
            return ValueTask.CompletedTask;
        }

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(string name, TRequest request,
            ClientInvokeOptions? options = null, CancellationToken ct = default) where TRequest : class {
            Token = ct;
            return await new TaskCompletionSource<TResponse>().Task;
        }

        public ValueTask CloseAsync(ClientConnectionCloseReason reason = ClientConnectionCloseReason.Requested,
            CancellationToken ct = default) {
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A node with connections, and the calls of the fixtures' module.</summary>
    private sealed class CallHost : IAsyncDisposable {
        private readonly ServiceProvider _provider;

        public CallHost(IClientCallRelay? relay = null) {
            var services = new ServiceCollection();
            services.AddLogging(logging => logging.AddProvider(Logs));
            services.AddElarionConnections();
            if (relay is not null) services.AddSingleton(relay);
            services.AddElarionInMemoryStores();
            ClientCallTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
            _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        }

        public CollectedLogs Logs { get; } = new("Elarion.Connections");

        public IServiceProvider Services => _provider;

        public IClientConnectionRegistry Registry => _provider.GetRequiredService<IClientConnectionRegistry>();

        /// <summary>A connection that answers as given; without an answer its protocol has no calls.</summary>
        public Task<SimulatedClientConnection> ConnectAsync(string principalId, Func<string, object, object>? answer) {
            return ConnectAsync(principalId, answer is null ? null : (name, request) => Task.FromResult(answer(name, request)));
        }

        public async Task<SimulatedClientConnection> ConnectAsync(string principalId, Func<string, object, Task<object>>? answer) {
            var connection = new SimulatedClientConnection(principalId) {
                InvokeResponder = answer is null ? null : (name, request) => new ValueTask<object>(answer(name, request))
            };
            await Registry.RegisterAsync(connection, Ct);
            return connection;
        }

        public ValueTask EndAsync(SimulatedClientConnection connection) {
            return Registry.UnregisterAsync(connection.Connection.ConnectionId, ClientConnectionEnd.ByClient, Ct);
        }

        public async Task<Result<TResult>> CallAsync<TResult>(ClientCallTarget target, IClientCall<TResult> call,
            ClientCallOptions? options = null, CancellationToken? cancellationToken = null) {
            await using var scope = _provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IClientCalls>()
                .CallAsync(target, call, options, cancellationToken ?? Ct);
        }

        public ValueTask DisposeAsync() {
            return _provider.DisposeAsync();
        }
    }
}
