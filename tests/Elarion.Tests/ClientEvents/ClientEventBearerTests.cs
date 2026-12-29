using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Elarion.Tests.ClientEvents;

/// <summary>
/// The client-event stream behind JWT bearer authentication: the token travels in the <c>Authorization</c> header, as the
/// generated events client sends it (it reads the stream with <c>fetch</c>), never in the URL; and a stream lasts no
/// longer than the token that opened it, so the client connects again with the token it holds then.
/// </summary>
public sealed partial class ClientEventBearerTests {
    private static readonly SymmetricSecurityKey Key = new("elarion-client-events-bearer-test-key-0123456789"u8.ToArray());

    private static readonly string SubscriptionsUrl =
        "/events?subscriptions=" + Uri.EscapeDataString("""[{"topic":"test.invoiceChanged"}]""");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record InvoiceChanged : IClientEvent {
        public required Guid InvoiceId { get; init; }
    }

    [JsonSerializable(typeof(InvoiceChanged))]
    private sealed partial class BearerTestContext : JsonSerializerContext;

    [Fact]
    public async Task AStream_OpenedWithABearerTokenInTheAuthorizationHeader_DeliversTheCallersEvents() {
        var time = Clock();
        await using var host = await StartAsync(time);

        using var response = await host.OpenAsync(Token(time, TimeSpan.FromMinutes(10)));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(Ct));
        (await ReadUntilAsync(reader, "event: elarion.connected")).Should().BeTrue();
        var invoiceId = Guid.CreateVersion7();
        await host.Publisher.PublishAsync(new InvoiceChanged { InvoiceId = invoiceId }, ClientEventScope.User("user-1"), Ct);
        (await ReadUntilAsync(reader, "event: test.invoiceChanged")).Should().BeTrue();
        (await reader.ReadLineAsync(Ct)).Should().Contain(invoiceId.ToString());
    }

    [Fact]
    public async Task AStream_WithoutTheToken_OrWithAnExpiredOne_IsRefused() {
        var time = Clock();
        await using var host = await StartAsync(time);

        using var anonymous = await host.OpenAsync(null);
        using var expired = await host.OpenAsync(Token(time, TimeSpan.FromMinutes(-10)));

        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        expired.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AStream_EndsWhenTheTokenThatOpenedItExpires() {
        var time = Clock();
        await using var host = await StartAsync(time);
        using var response = await host.OpenAsync(Token(time, TimeSpan.FromMinutes(10)));
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(Ct));
        (await ReadUntilAsync(reader, "event: elarion.connected")).Should().BeTrue();

        time.Advance(TimeSpan.FromMinutes(9));
        await host.Publisher.PublishAsync(
            new InvoiceChanged { InvoiceId = Guid.CreateVersion7() }, ClientEventScope.User("user-1"), Ct);
        (await ReadUntilAsync(reader, "event: test.invoiceChanged")).Should().BeTrue("the token is still valid");

        time.Advance(TimeSpan.FromMinutes(1));
        (await ReadUntilAsync(reader, "event: never")).Should().BeFalse("the stream ended with the token");
    }

    [Fact]
    public async Task AStream_WhoseTokenIsPastItsExpiry_WithinTheClockSkew_LastsAMinute_NotAMoment() {
        // The handler still accepts a token within its clock skew; ending such a stream at once would make the client
        // connect again and again until it refreshed the token.
        var time = Clock();
        await using var host = await StartAsync(time);
        using var response = await host.OpenAsync(Token(time, TimeSpan.FromMinutes(-1)));
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(Ct));
        (await ReadUntilAsync(reader, "event: elarion.connected")).Should().BeTrue();

        time.Advance(TimeSpan.FromSeconds(59));
        await host.Publisher.PublishAsync(
            new InvoiceChanged { InvoiceId = Guid.CreateVersion7() }, ClientEventScope.User("user-1"), Ct);
        (await ReadUntilAsync(reader, "event: test.invoiceChanged")).Should().BeTrue();

        time.Advance(TimeSpan.FromSeconds(1));
        (await ReadUntilAsync(reader, "event: never")).Should().BeFalse();
    }

    // Reads until the line, or until the stream ends: whether the line came.
    private static async Task<bool> ReadUntilAsync(StreamReader reader, string line) {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (await reader.ReadLineAsync(timeout.Token) is { } read)
            if (read == line) return true;

        return false;
    }

    // A token's expiry is cut to whole seconds. The clock starts on one and the token counts from it, so the stream ends
    // when the test has moved the clock that far, whatever second it is when the token is made.
    private static FakeTimeProvider Clock() {
        return new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
    }

    private static string Token(TimeProvider time, TimeSpan expiresIn) {
        var now = time.GetUtcNow().UtcDateTime;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor {
            IssuedAt = now.AddMinutes(-30),
            NotBefore = now.AddMinutes(-30),
            Expires = now + expiresIn,
            Claims = new Dictionary<string, object> { ["sub"] = "user-1" },
            SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.HmacSha256)
        });
    }

    private static async Task<TestHost> StartAsync(TimeProvider time) {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(time);
        builder.Services.ConfigureElarionJson(o => o.TypeInfoResolvers.Add(BearerTestContext.Default));
        builder.Services.AddElarionClientEvents(events => events.AddTopic<InvoiceChanged>("test.invoiceChanged"));
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options => {
            options.MapInboundClaims = false;
            options.TokenValidationParameters = new TokenValidationParameters {
                ValidateIssuer = false,
                ValidateAudience = false,
                IssuerSigningKey = Key,
                // The default skew: a token up to five minutes past its expiry is still accepted.
                ClockSkew = TimeSpan.FromMinutes(5)
            };
        });
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ICurrentUser, PrincipalUser>();

        var app = builder.Build();
        app.UseAuthentication();
        app.MapElarionClientEvents();
        await app.StartAsync(Ct);

        var baseAddress = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new TestHost(app, new HttpClient { BaseAddress = new Uri(baseAddress) });
    }

    private sealed class TestHost(WebApplication app, HttpClient client) : IAsyncDisposable {
        public IClientEventPublisher Publisher => app.Services.GetRequiredService<IClientEventPublisher>();

        // Opens the stream as the generated events client does: a GET with the token in the Authorization header.
        public Task<HttpResponseMessage> OpenAsync(string? token) {
            var request = new HttpRequestMessage(HttpMethod.Get, SubscriptionsUrl);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        }

        public async ValueTask DisposeAsync() {
            client.Dispose();
            await app.DisposeAsync();
        }
    }

    // The caller of the request, as the token signed them in.
    private sealed class PrincipalUser(IHttpContextAccessor accessor) : ICurrentUser {
        private ClaimsPrincipal Principal => accessor.HttpContext?.User ?? new ClaimsPrincipal();

        public string UserId => Principal.FindFirst("sub")?.Value ?? throw new InvalidOperationException("No sub claim.");

        public string? Email => null;

        public IReadOnlyList<string> Roles => [];

        public bool IsAuthenticated => Principal.Identity?.IsAuthenticated == true;

        public bool IsInRole(string role) {
            return false;
        }
    }
}
