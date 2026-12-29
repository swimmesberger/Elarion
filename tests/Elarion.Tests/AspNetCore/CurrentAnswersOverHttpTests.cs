using System.Text;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Serialization;
using Elarion.AspNetCore;
using Elarion.Idempotency;
using Elarion.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.AspNetCore;

/// <summary>Spec 0150, FR-009: which request asks for an answer that contains every change so far.</summary>
public sealed class CurrentAnswersOverHttpTests : IAsyncLifetime {
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.ConfigureElarionJson(static json => json.EnableReflectionFallback = true);
        builder.Services.AddElarionHandlerCaching();
        builder.Services.AddElarionIdempotency();
        builder.Services.AddSingleton(new OperationDispatcher()
            .MapDelegate<Ask, Asked>("answers.current", static (_, services, _) => ValueTask.FromResult(Result<Asked>.Success(Of(services))),
                OperationTransports.Rpc, idempotent: true)
            .Freeze());
        builder.Services.AddElarionOperations();
        builder.Services.AddScoped<IStreamHandler<Ask, Asked>, AskStream>();
        builder.Services.AddStreamWayIn<Ask, Asked>();
        _app = builder.Build();
        _app.UseElarion();
        _app.MapElarionOperations("/rpc");
        _app.MapGet("/endpoint", static (HttpContext context) => Of(context.RequestServices));
        _app.MapGet("/stream", static () => ElarionHttpResults.ToStreamResult<Ask, Asked>(new Ask()));
        await _app.StartAsync(Ct);
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
    }

    public async ValueTask DisposeAsync() {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("no-cache", true)]
    [InlineData("max-age=0", true)]
    [InlineData("No-Cache, no-store", true)]
    [InlineData("max-age=60", false)]
    [InlineData("no-store", false)]
    [InlineData("=,;", false)]
    public async Task Spec0150_FR009_ARequest_AsksWithCacheControl(string? cacheControl, bool isCurrent) {
        (await AskAsync(HttpMethod.Post, "/rpc/answers.current", cacheControl)).Should().Be(isCurrent);
        (await AskAsync(HttpMethod.Get, "/endpoint", cacheControl)).Should().Be(isCurrent);
        (await AskAsync(HttpMethod.Get, "/stream", cacheControl)).Should().Be(isCurrent);
    }

    // The endpoint of an idempotent operation seeds the scope of the request a second time, for the key.
    [Theory]
    [InlineData(null, false)]
    [InlineData("no-cache", true)]
    public async Task ARequestWithAnIdempotencyKey_KeepsWhatItAskedFor(string? cacheControl, bool isCurrent) {
        (await AskAsync(HttpMethod.Post, "/rpc/answers.current", cacheControl, "key-1")).Should().Be(isCurrent);
    }

    [Fact]
    public async Task Spec0150_FR032_AScopeThatNoTransportOpened_NeedsACurrentAnswer_AndADispatchedCallDoesNot() {
        await using var work = _app.Services.CreateAsyncScope();
        Of(work.ServiceProvider).MustBeCurrent.Should().BeTrue();

        await using var call = _app.Services.CreateDispatchScope();
        Of(call.ServiceProvider).MustBeCurrent.Should().BeFalse();
    }

    private async Task<bool> AskAsync(HttpMethod method, string path, string? cacheControl, string? key = null) {
        using var request = new HttpRequestMessage(method, path);
        if (method == HttpMethod.Post) request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        if (cacheControl is not null) request.Headers.TryAddWithoutValidation("Cache-Control", cacheControl).Should().BeTrue();
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        using var response = await _client.SendAsync(request, Ct);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(Ct);
        body.Should().ContainAny("true", "false");
        return body.Contains("true", StringComparison.Ordinal);
    }

    private static Asked Of(IServiceProvider services) {
        return new Asked(services.GetRequiredService<ICacheFreshness>().MustBeCurrent);
    }

    private sealed record Ask;

    private sealed record Asked(bool MustBeCurrent);

    private sealed class AskStream(ICacheFreshness freshness) : IStreamHandler<Ask, Asked> {
        public ValueTask<Result<IAsyncEnumerable<Asked>>> HandleAsync(Ask request, CancellationToken ct) {
            return ValueTask.FromResult(Result<IAsyncEnumerable<Asked>>.Success(AnswerAsync()));
        }

        private async IAsyncEnumerable<Asked> AnswerAsync() {
            await Task.Yield();
            yield return new Asked(freshness.MustBeCurrent);
        }
    }
}
