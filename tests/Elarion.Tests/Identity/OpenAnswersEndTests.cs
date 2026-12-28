using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Serialization;
using Elarion.AspNetCore;
using Elarion.AspNetCore.Identity;
using Elarion.Connections;
using Elarion.Connections.AspNetCore;
using Elarion.Connections.AspNetCore.Simulation;
using Elarion.Connections.Simulation;
using Elarion.Connections.Tcp;
using Elarion.Grpc;
using Elarion.Identity;
using Elarion.Streams;
using Elarion.Tests.Infrastructure;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Identity;

/// <summary>
/// Everything that stays open for a caller ends with the caller's sign-in, and does not open once it has ended (spec 0141,
/// FR-001, FR-002, FR-004 to FR-006 and FR-009), over the real wire of each.
/// </summary>
public sealed partial class OpenAnswersEndTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- Connections ----

    [Fact]
    public async Task Spec0141_FR001_AWebSocket_IsClosedAsRevoked_AndTheClientLearnsWhy() {
        var script = new SignInScript();
        await using var host = await WebSocketTestHost.StartAsync<SocketHandler>("/ws", Ct,
            services => services.AddScriptedSignInCheck(script));
        using var mine = await host.ConnectAsync(Ct, "?user=me");
        using var other = await host.ConnectAsync(Ct, "?user=other");
        var signIns = host.Services.GetRequiredService<OpenSignIns>();
        await SignInScript.Eventually(() => signIns.Count == 2);

        script.Close("me");
        signIns.AskAgain("me");

        (await WebSocketTestHost.ReceiveTextAsync(mine, Ct)).Should().BeNull();
        ((int)mine.CloseStatus!).Should().Be(1008);
        mine.CloseStatusDescription.Should().Be("revoked");
        await SignInScript.Eventually(() => host.Registry.Connections.Count == 1);
        host.Registry.GetForPrincipal("other").Should().ContainSingle();
        signIns.Count.Should().Be(1);

        // FR-009: and it is let in no more, although the host still authenticates it.
        using var again = await host.ConnectAsync(Ct, "?user=me");
        (await WebSocketTestHost.ReceiveTextAsync(again, Ct)).Should().BeNull();
        ((int)again.CloseStatus!).Should().Be(1008);
    }

    [Fact]
    public async Task Spec0141_FR001_FR006_ATcpConnection_EndsAsRevoked_AfterTheMessageItHandles() {
        await using var provider = Connections(out var script).BuildServiceProvider();
        var signIns = await provider.StartSignInsAsync();
        var handler = new TcpHandler();
        await using var link = InMemoryTcpLink.Start(handler, provider.GetRequiredService<IClientConnectionRegistry>(),
            static options => options.Framer = new DelimitedTcpFramer((byte)'\n'));
        await link.ServerConnection.WaitAsync(Ct);
        await SignInScript.Eventually(() => signIns.Count == 1);
        await link.Client.SendTextAsync("work", Ct);
        await handler.Entered.Task.WaitAsync(Ct);

        script.Close("me");
        signIns.AskAgain("me");
        await SignInScript.Eventually(() => signIns.Count == 0);
        link.ServerCompletion.IsCompleted.Should().BeFalse("the message being handled keeps its time");
        handler.Release.SetResult();

        await link.ServerCompletion.WaitAsync(Ct);
        handler.Ended.Should().Be(ClientConnectionEnd.ByServer(ClientConnectionCloseReason.Revoked));
        await signIns.StopAsync(Ct);
    }

    [Fact]
    public async Task Spec0141_FR005_AConnectionThatSignsInLater_IsCheckedFromThenOn() {
        await using var provider = Connections(out var script).BuildServiceProvider();
        var signIns = await provider.StartSignInsAsync();
        var registry = provider.GetRequiredService<IClientConnectionRegistry>();
        var connection = new SimulatedClientConnection(principal: new ClaimsPrincipal(new ClaimsIdentity()));
        await registry.RegisterAsync(connection, Ct);
        signIns.Count.Should().Be(0);

        await registry.PromoteAsync(connection.Connection.ConnectionId,
            new ClientConnectionIdentity { Principal = SignInScript.Person("me"), PrincipalId = "me" }, Ct);
        signIns.Count.Should().Be(1);
        connection.IsClosed.Should().BeFalse();
        script.Close("me");
        signIns.AskAgain("me");

        await SignInScript.Eventually(() => connection.IsClosed);
        connection.CloseReason.Should().Be(ClientConnectionCloseReason.Revoked);
        await signIns.StopAsync(Ct);
    }

    [Fact]
    public async Task Spec0141_FR005_APromotionThatIsCancelledWhileItIsChecked_IsStillInTheList() {
        await using var provider = Connections(out var script).BuildServiceProvider();
        var signIns = await provider.StartSignInsAsync();
        var registry = provider.GetRequiredService<IClientConnectionRegistry>();
        var connection = new SimulatedClientConnection(principal: new ClaimsPrincipal(new ClaimsIdentity()));
        await registry.RegisterAsync(connection, Ct);
        using var promoting = new CancellationTokenSource();
        script.BeforeAnswer = _ => promoting.CancelAsync();

        try {
            await registry.PromoteAsync(connection.Connection.ConnectionId,
                new ClientConnectionIdentity { Principal = SignInScript.Person("me"), PrincipalId = "me" }, promoting.Token);
        }
        catch (OperationCanceledException) {
            // What the caller of a promotion is told is the registry's to say. The connection stays, so it is watched.
        }

        registry.Connections.Should().ContainSingle();
        signIns.Count.Should().Be(1);
        await signIns.StopAsync(Ct);
    }

    [Fact]
    public async Task WhenAConnectionLeaves_NothingIsKept_AndWithoutAnyCheckItStays() {
        await using var provider = Connections(out _).BuildServiceProvider();
        var registry = provider.GetRequiredService<IClientConnectionRegistry>();
        var connection = new SimulatedClientConnection("me", principal: SignInScript.Person("me"));
        await registry.RegisterAsync(connection, Ct);
        provider.GetRequiredService<OpenSignIns>().Count.Should().Be(1);
        await registry.UnregisterAsync(connection.Connection.ConnectionId, ClientConnectionEnd.ByClient, Ct);
        provider.GetRequiredService<OpenSignIns>().Count.Should().Be(0);

        await using var plain = new ServiceCollection().AddElarionConnections().BuildServiceProvider();
        var other = new SimulatedClientConnection("me", principal: SignInScript.Person("me"));
        await plain.GetRequiredService<IClientConnectionRegistry>().RegisterAsync(other, Ct);
        other.IsClosed.Should().BeFalse();
    }

    // ---- Streams over HTTP ----

    [Theory]
    [InlineData("/events", true)]
    [InlineData("/handler", false)]
    [InlineData("/journal", false)]
    [InlineData("/ordered", false)]
    public async Task Spec0141_FR002_FR004_AStream_EndsWithTheSignIn_AndOnlyThatOfTheCaller(string path, bool complete) {
        await using var web = await Web.StartAsync();
        await using var mine = await web.OpenAsync(path, "me");
        await using var other = await web.OpenAsync(path, "other");
        await web.PublishAsync("one");
        await mine.UntilAsync("one");
        await other.UntilAsync("one");

        web.Script.Close("me");
        web.SignIns.AskAgain("me");

        // A client of the events endpoint connects again whatever the end; every other answer must not look complete.
        (await mine.EndsCompleteAsync()).Should().Be(complete);
        await SignInScript.Eventually(() => web.SignIns.Count == 1);
        await web.PublishAsync("two");
        await other.UntilAsync("two");
    }

    [Theory]
    [InlineData("/events")]
    [InlineData("/handler")]
    [InlineData("/journal")]
    [InlineData("/ordered")]
    public async Task Spec0141_FR009_AStreamWhoseSignInEnded_IsAnswered401_BeforeAnythingRuns(string path) {
        await using var web = await Web.StartAsync();
        web.Script.Close("me");

        using var response = await web.SendAsync(path, "me");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await response.Content.ReadAsStringAsync(Ct)).Should().NotContain("data:");
        web.Feed.Started.Should().Be(0);
        web.SignIns.Count.Should().Be(0);
    }

    [Theory]
    [InlineData("/events")]
    [InlineData("/handler")]
    [InlineData("/journal")]
    [InlineData("/ordered")]
    public async Task Spec0141_WhenTheClientLeaves_NothingIsKept_AndNobodyIsAskedAboutAnAnonymousOne(string path) {
        await using var web = await Web.StartAsync();
        await using (var mine = await web.OpenAsync(path, "me")) {
            await web.PublishAsync("one");
            await mine.UntilAsync("one");
            web.SignIns.Count.Should().Be(1);
        }

        await SignInScript.Eventually(() => web.SignIns.Count == 0);
        // The events endpoint is for signed-in callers only.
        if (path == "/events") return;

        web.Script.Questions.Clear();
        await using var nobody = await web.OpenAsync(path, null);
        await web.PublishAsync("two");
        await nobody.UntilAsync("two");
        web.Script.Questions.Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0141_FR002_EventsForAClientThatDoesNotRead_AreAbortedAsWell() {
        await using var web = await Web.StartAsync();
        await using var stalled = await web.OpenAsync("/events", "me");
        // More than the buffers between the two take, so that a write waits.
        for (var i = 0; i < 24; i++) await web.PublishAsync(new string('x', 1 << 20));
        await Task.Delay(300, Ct);

        web.Script.Close("me");
        web.SignIns.AskAgain("me");

        await SignInScript.Eventually(() => web.Finished == 1);
    }

    // ---- gRPC ----

    [Fact]
    public async Task Spec0141_FR002_AGrpcStream_EndsAlsoWhileItWaitsForASlowClient() {
        var script = new SignInScript();
        var feed = new Feed();
        await using var provider = GrpcServices(script, feed).BuildServiceProvider();
        var signIns = await provider.StartSignInsAsync();
        var writer = new StalledWriter();
        var call = provider.GetRequiredService<GrpcStreamOperationInvoker>().InvokeServerStreamingAsync(
            "wire", writer, new CallContext(Ct), static _ => new Watch(), static (Item item) => item.Text);
        await SignInScript.Eventually(() => feed.Started == 1);
        feed.Publish("one");
        await writer.Writing.Task.WaitAsync(Ct);

        script.Close("me");
        signIns.AskAgain("me");

        (await FluentActions.Awaiting(() => call.WaitAsync(TimeSpan.FromSeconds(15), Ct)).Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.Unauthenticated);
        await signIns.StopAsync(Ct);
    }

    [Fact]
    public async Task Spec0141_FR002_FR004_AGrpcStream_EndsAsUnauthenticated_AndIsRefusedTheSameWay() {
        var script = new SignInScript();
        var feed = new Feed();
        await using var provider = GrpcServices(script, feed).BuildServiceProvider();
        var signIns = await provider.StartSignInsAsync();
        var writer = new Writer();
        var call = InvokeAsync();
        await SignInScript.Eventually(() => feed.Started == 1);
        feed.Publish("one");
        await SignInScript.Eventually(() => writer.Items.Count == 1);

        script.Close("me");
        signIns.AskAgain("me");

        (await FluentActions.Awaiting(() => call).Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.Unauthenticated);
        (await FluentActions.Awaiting(InvokeAsync).Should().ThrowAsync<RpcException>())
            .Which.StatusCode.Should().Be(StatusCode.Unauthenticated);
        feed.Started.Should().Be(1);
        signIns.Count.Should().Be(0);
        await signIns.StopAsync(Ct);

        Task InvokeAsync() {
            return provider.GetRequiredService<GrpcStreamOperationInvoker>().InvokeServerStreamingAsync(
                "wire", writer, new CallContext(Ct), static _ => new Watch(), static (Item item) => item.Text);
        }
    }

    private static IServiceCollection GrpcServices(SignInScript script, Feed feed) {
        return new ServiceCollection()
            .AddSingleton(feed)
            .AddScoped<IStreamHandler<Watch, Item>, WatchHandler>()
            .AddStreamWayIn<Watch, Item>()
            .AddElarionGrpcTransport(static _ => SignInScript.Person("me"))
            .AddScriptedSignInCheck(script);
    }

    private static IServiceCollection Connections(out SignInScript script) {
        script = new SignInScript();
        return new ServiceCollection().AddElarionConnections().AddScriptedSignInCheck(script);
    }

    private sealed record Watch;

    private sealed record Item(string Text);

    private sealed record Changed : IClientEvent {
        public required string Text { get; init; }
    }

    [JsonSerializable(typeof(Item))]
    [JsonSerializable(typeof(Changed))]
    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
    private sealed partial class TestJson : JsonSerializerContext;

    /// <summary>What the stream handlers answer: everything that is published while they run.</summary>
    private sealed class Feed {
        private readonly ConcurrentDictionary<Channel<string>, bool> _readers = new();
        private int _started;

        public int Started => Volatile.Read(ref _started);

        public void Publish(string text) {
            foreach (var reader in _readers.Keys) reader.Writer.TryWrite(text);
        }

        public async IAsyncEnumerable<string> ReadAsync([EnumeratorCancellation] CancellationToken ct = default) {
            var channel = Channel.CreateUnbounded<string>();
            _readers[channel] = true;
            Interlocked.Increment(ref _started);
            try {
                await foreach (var text in channel.Reader.ReadAllAsync(ct)) yield return text;
            }
            finally {
                _readers.TryRemove(channel, out _);
            }
        }
    }

    private sealed class WatchHandler(Feed feed) : IStreamHandler<Watch, Item> {
        public ValueTask<Result<IAsyncEnumerable<Item>>> HandleAsync(Watch request, CancellationToken ct) {
            return ValueTask.FromResult(Result<IAsyncEnumerable<Item>>.Success(Read()));

            async IAsyncEnumerable<Item> Read([EnumeratorCancellation] CancellationToken stopping = default) {
                await foreach (var text in feed.ReadAsync(stopping)) yield return new Item(text);
            }
        }
    }

    private sealed class WatchJournalHandler(Feed feed) : IStreamHandler<Watch, JournalItem<Item>> {
        public ValueTask<Result<IAsyncEnumerable<JournalItem<Item>>>> HandleAsync(Watch request, CancellationToken ct) {
            return ValueTask.FromResult(Result<IAsyncEnumerable<JournalItem<Item>>>.Success(Read()));

            async IAsyncEnumerable<JournalItem<Item>> Read([EnumeratorCancellation] CancellationToken stopping = default) {
                var number = 0L;
                await foreach (var text in feed.ReadAsync(stopping)) yield return new JournalItem<Item>(++number, new Item(text));
            }
        }
    }

    /// <summary>A host with every stream, whose caller is the one a header names.</summary>
    private sealed class Web(WebApplication app, HttpClient client, StreamHub<Item> hub, SignInScript script,
        Finishes finished)
        : IAsyncDisposable {
        /// <summary>How many requests the server is done with.</summary>
        public int Finished => finished.Count;

        public SignInScript Script => script;

        public OpenSignIns SignIns => app.Services.GetRequiredService<OpenSignIns>();

        public Feed Feed => app.Services.GetRequiredService<Feed>();

        public static async Task<Web> StartAsync() {
            var script = new SignInScript();
            var hub = new StreamHub<Item>(new StreamHubOptions { ReplayCapacity = 4 });
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Services.ConfigureElarionJson(static options => options.TypeInfoResolvers.Add(TestJson.Default));
            builder.Services.AddElarionHttpJson();
            builder.Services.AddElarionClaimsCurrentUser();
            builder.Services.AddElarionClientEvents(static events => events.AddTopic<Changed>("test.changed"));
            builder.Services.AddSingleton<Feed>();
            builder.Services.AddScoped<IStreamHandler<Watch, Item>, WatchHandler>();
            builder.Services.AddStreamWayIn<Watch, Item>();
            builder.Services.AddScoped<IStreamHandler<Watch, JournalItem<Item>>, WatchJournalHandler>();
            builder.Services.AddStreamWayIn<Watch, JournalItem<Item>>();
            builder.Services.AddScriptedSignInCheck(script);
            var app = builder.Build();
            var finished = new Finishes();
            app.Use(async (context, next) => {
                try {
                    await next(context);
                }
                finally {
                    finished.Add();
                }
            });
            app.Use(static (context, next) => {
                context.User = context.Request.Headers["X-User"].ToString() is { Length: > 0 } user
                    ? SignInScript.Person(user)
                    : new ClaimsPrincipal(new ClaimsIdentity());
                context.SeedElarionCurrentUser();
                return next(context);
            });
            app.MapElarionClientEvents("/events");
            app.MapGet("/handler", static () => ElarionHttpResults.ToStreamResult<Watch, Item>(new Watch()));
            app.MapGet("/journal", static () => ElarionHttpResults.ToJournalStreamResult<Watch, Item>(static _ => new Watch()));
            app.MapElarionStream<Item>("/ordered", (_, after) => hub.SubscribeSequenced(new StreamSubscribeOptions { ResumeAfterSequence = after }));
            await app.StartAsync(Ct);
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            return new Web(app, new HttpClient { BaseAddress = new Uri(address) }, hub, script, finished);
        }

        public async Task PublishAsync(string text) {
            Feed.Publish(text);
            await hub.PublishAsync(new Item(text), Ct);
            await app.Services.GetRequiredService<IClientEventPublisher>()
                .PublishAsync(new Changed { Text = text }, ClientEventScope.Global, Ct);
        }

        public Task<HttpResponseMessage> SendAsync(string path, string? user) {
            if (path == "/events") path += "?subscriptions=" + Uri.EscapeDataString("""[{"topic":"test.changed"}]""");
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (user is not null) request.Headers.Add("X-User", user);
            return client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        }

        public async Task<Opened> OpenAsync(string path, string? user) {
            var sending = SendAsync(path, user);
            // An answer begins with its first element.
            while (!sending.IsCompleted) {
                await PublishAsync("opening");
                await Task.Delay(5, Ct);
            }

            var response = await sending;
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var opened = new Opened(response, new StreamReader(await response.Content.ReadAsStreamAsync(Ct)));
            if (path == "/events") await opened.UntilAsync("elarion.connected");
            return opened;
        }

        public async ValueTask DisposeAsync() {
            client.Dispose();
            hub.Complete();
            await app.DisposeAsync();
        }
    }

    private sealed class Finishes {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Add() {
            Interlocked.Increment(ref _count);
        }
    }

    private sealed class Opened(HttpResponseMessage response, StreamReader reader) : IAsyncDisposable {
        public async Task UntilAsync(string text) {
            while (await reader.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(15), Ct) is { } line)
                if (line.Contains(text)) return;
            Assert.Fail($"The stream ended before '{text}'.");
        }

        /// <summary>Reads to the end: whether the client takes it for a complete answer.</summary>
        public async Task<bool> EndsCompleteAsync() {
            try {
                await reader.ReadToEndAsync(Ct).WaitAsync(TimeSpan.FromSeconds(15), Ct);
                return true;
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException) {
                return false;
            }
        }

        public ValueTask DisposeAsync() {
            reader.Dispose();
            response.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SocketHandler : WebSocketConnectionHandler {
        public override ValueTask<WebSocketConnectionAdmission> CreateSessionAsync(HttpContext context, CancellationToken ct) {
            return ValueTask.FromResult<WebSocketConnectionAdmission>(new Session(context.Request.Query["user"].ToString()));
        }

        private sealed class Session(string user) : WebSocketConnectionSession {
            public override ValueTask<ClientConnectionTicket?> AuthenticateAsync(WebSocketHandshakeContext handshake,
                CancellationToken ct) {
                return ValueTask.FromResult<ClientConnectionTicket?>(new ClientConnectionTicket {
                    Principal = SignInScript.Person(user), PrincipalId = user
                });
            }

            public override IClientConnectionProtocol CreateProtocol(WebSocketClientConnection connection) {
                return new Silent();
            }
        }

        private sealed class Silent : IClientConnectionProtocol;
    }

    private sealed class TcpHandler : TcpConnectionHandler {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ClientConnectionEnd? Ended { get; private set; }

        public override ValueTask<TcpConnectionSession?> CreateSessionAsync(TcpConnectionPeer peer, CancellationToken ct) {
            return ValueTask.FromResult<TcpConnectionSession?>(new Session(this));
        }

        private sealed class Session(TcpHandler handler) : TcpConnectionSession {
            public override ValueTask<ClientConnectionTicket?> AuthenticateAsync(TcpHandshakeContext handshake,
                CancellationToken ct) {
                return ValueTask.FromResult<ClientConnectionTicket?>(new ClientConnectionTicket {
                    Principal = SignInScript.Person("me"), PrincipalId = "me"
                });
            }

            public override IClientConnectionProtocol CreateProtocol(TcpClientConnection connection) {
                return new Protocol(handler);
            }
        }

        private sealed class Protocol(TcpHandler handler) : IClientConnectionProtocol {
            public async ValueTask OnBinaryAsync(ReadOnlyMemory<byte> message, CancellationToken ct) {
                handler.Entered.TrySetResult();
                await handler.Release.Task.WaitAsync(ct);
            }

            public ValueTask OnClosedAsync(ClientConnection closed, ClientConnectionEnd end, CancellationToken ct) {
                handler.Ended = end;
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class Writer : IServerStreamWriter<string> {
        public ConcurrentQueue<string> Items { get; } = new();

        public WriteOptions? WriteOptions { get; set; }

        public Task WriteAsync(string message) {
            Items.Enqueue(message);
            return Task.CompletedTask;
        }
    }

    /// <summary>The writer of a client that does not read: a write ends only with its token, as grpc-dotnet's does.</summary>
    private sealed class StalledWriter : IServerStreamWriter<string> {
        public TaskCompletionSource Writing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public WriteOptions? WriteOptions { get; set; }

        public Task WriteAsync(string message) {
            return WriteAsync(message, CancellationToken.None);
        }

        public Task WriteAsync(string message, CancellationToken cancellationToken) {
            Writing.TrySetResult();
            return Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    private sealed class CallContext(CancellationToken cancellationToken) : ServerCallContext {
        protected override string MethodCore => "/test.Service/Watch";

        protected override string HostCore => "localhost";

        protected override string PeerCore => "ipv4:127.0.0.1:1";

        protected override DateTime DeadlineCore => DateTime.MaxValue;

        protected override Metadata RequestHeadersCore { get; } = [];

        protected override CancellationToken CancellationTokenCore => cancellationToken;

        protected override Metadata ResponseTrailersCore { get; } = [];

        protected override Status StatusCore { get; set; }

        protected override WriteOptions? WriteOptionsCore { get; set; }

        protected override AuthContext AuthContextCore { get; } = new("insecure", []);

        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) {
            throw new NotSupportedException();
        }

        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) {
            return Task.CompletedTask;
        }
    }
}
