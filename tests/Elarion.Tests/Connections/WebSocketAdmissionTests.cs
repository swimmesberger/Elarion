using System.Net;
using System.Net.WebSockets;
using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions.Connections;
using Elarion.Connections;
using Elarion.Connections.AspNetCore;
using Elarion.Connections.AspNetCore.Simulation;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Connections;

/// <summary>What a client is told that is not let in, and the subprotocol both sides agree on (spec 0110, FR-017 to
/// FR-022).</summary>
public sealed class WebSocketAdmissionTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(401, null, null)]
    [InlineData(403, null, null)]
    [InlineData(429, 1500, "2")]
    [InlineData(503, 30_000, "30")]
    public async Task ARefusal_AnswersTheUpgradeRequest_AndRegistersNothing(
        int status, int? waitMilliseconds, string? retryAfter) {
        await using var host = await StartAsync();
        Handler(host).Admit = context => {
            if (status == 401) context.Response.Headers.WWWAuthenticate = "Bearer error=\"invalid_token\"";
            return WebSocketConnectionAdmission.Refuse(status,
                waitMilliseconds is { } wait ? TimeSpan.FromMilliseconds(wait) : null);
        };

        using var response = await UpgradeAsync(host);

        ((int)response.StatusCode).Should().Be(status);
        (response.Headers.TryGetValues("Retry-After", out var waits) ? waits.Single() : null).Should().Be(retryAfter);
        response.Headers.WwwAuthenticate.ToString()
            .Should().Be(status == 401 ? "Bearer error=\"invalid_token\"" : "");
        host.Registry.Connections.Should().BeEmpty();
        Handler(host).Handshakes.Should().Be(0);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(399)]
    [InlineData(600)]
    public void ARefusal_NeedsAnErrorStatus(int status) {
        var refuse = () => WebSocketConnectionAdmission.Refuse(status);

        refuse.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task AHandlerThatAnswersNothing_LetsNobodyIn() {
        await using var host = await StartAsync();
        Handler(host).Admit = _ => default;

        using var response = await UpgradeAsync(host);

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        host.Registry.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task ARefusalInsideTheSocket_EndsWithPolicyViolation() {
        await using var host = await StartAsync();
        Handler(host).Known = false;
        using var client = await host.ConnectAsync(Ct);

        (await WebSocketTestHost.ReceiveTextAsync(client, Ct)).Should().BeNull();

        client.CloseStatus.Should().Be(WebSocketCloseStatus.PolicyViolation);
        host.Registry.Connections.Should().BeEmpty();
    }

    [Theory]
    [InlineData("scale.v1", "scale.v1")]
    [InlineData("scale.v1,scale.v2", "scale.v2")]
    [InlineData("other,scale.v1", "scale.v1")]
    public async Task TheEndpointsOwnOrderDecidesTheSubprotocol(string offered, string selected) {
        await using var host = await StartAsync("scale.v2", "scale.v1");
        using var client = new ClientWebSocket();
        foreach (var protocol in offered.Split(',')) client.Options.AddSubProtocol(protocol);

        await client.ConnectAsync(new Uri(host.HttpBase.Replace("http://", "ws://") + host.Route), Ct);

        client.SubProtocol.Should().Be(selected);
        (await WebSocketTestHost.ReceiveTextAsync(client, Ct)).Should().Be($"{selected}/{selected}");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("other")]
    [InlineData("SCALE.V1")]
    public async Task AClientThatSpeaksNoneOfThem_IsRefusedBeforeTheHandlerRuns(string? offered) {
        await using var host = await StartAsync("scale.v2", "scale.v1");

        using var response = await UpgradeAsync(host, offered);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Handler(host).Requests.Should().Be(0);
    }

    [Fact]
    public async Task AnEndpointWithoutSubprotocols_SelectsNone() {
        await using var host = await StartAsync();

        using var response = await UpgradeAsync(host, "scale.v1");

        response.StatusCode.Should().Be(HttpStatusCode.SwitchingProtocols);
        response.Headers.Contains("Sec-WebSocket-Protocol").Should().BeFalse();
        using var client = await host.ConnectAsync(Ct);
        (await WebSocketTestHost.ReceiveTextAsync(client, Ct)).Should().Be("/");
    }

    [Theory]
    [InlineData("")]
    [InlineData("scale v1")]
    [InlineData("a,b")]
    public async Task ASubprotocolNoClientCouldOffer_FailsAtTheMapping(string protocol) {
        var start = async () => await StartAsync(protocol);

        await start.Should().ThrowAsync<ArgumentException>();
    }

    private static Task<WebSocketTestHost> StartAsync(params string[] subprotocols) {
        return WebSocketTestHost.StartAsync<AdmittingHandler>("/ws", Ct, configureEndpoint: options => {
            foreach (var protocol in subprotocols) options.Subprotocols.Add(protocol);
        });
    }

    private static AdmittingHandler Handler(WebSocketTestHost host) {
        return host.Services.GetRequiredService<AdmittingHandler>();
    }

    private static async Task<HttpResponseMessage> UpgradeAsync(WebSocketTestHost host, string? protocols = null) {
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, host.HttpBase + host.Route) {
            Headers = {
                { "Connection", "Upgrade" }, { "Upgrade", "websocket" }, { "Sec-WebSocket-Version", "13" },
                { "Sec-WebSocket-Key", "dGhlIHNhbXBsZSBub25jZQ==" }
            }
        };
        if (protocols is not null) request.Headers.Add("Sec-WebSocket-Protocol", protocols);
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
    }

    private sealed class AdmittingHandler : WebSocketConnectionHandler {
        public Func<HttpContext, WebSocketConnectionAdmission>? Admit { get; set; }
        public bool Known { get; set; } = true;
        public int Requests { get; private set; }
        public int Handshakes { get; set; }

        public override async ValueTask<WebSocketConnectionAdmission> CreateSessionAsync(
            HttpContext context, CancellationToken ct) {
            Requests++;
            await Task.Yield();
            return Admit?.Invoke(context) ?? new Session(this);
        }
    }

    private sealed class Session(AdmittingHandler handler) : WebSocketConnectionSession {
        private string? _agreed;

        public override ValueTask<ClientConnectionTicket?> AuthenticateAsync(
            WebSocketHandshakeContext handshake, CancellationToken ct) {
            handler.Handshakes++;
            _agreed = handshake.Subprotocol;
            return ValueTask.FromResult(handler.Known
                ? new ClientConnectionTicket { Principal = new ClaimsPrincipal(new ClaimsIdentity()) }
                : null);
        }

        public override IClientConnectionProtocol CreateProtocol(WebSocketClientConnection connection) {
            return new Protocol(connection, _agreed);
        }
    }

    private sealed class Protocol(WebSocketClientConnection connection, string? agreed) : IClientConnectionProtocol {
        public ValueTask OnOpenedAsync(ClientConnection opened, CancellationToken ct) {
            return connection.SendTextAsync($"{agreed}/{connection.Subprotocol}", ct);
        }
    }
}
