using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Elarion.Benchmarks.WebApp;
using Microsoft.AspNetCore.Builder;

namespace Elarion.Benchmarks.Web;

/// <summary>A caller's own product, so concurrent updates do not conflict on one row's version.</summary>
public sealed class WebCaller {
    public required long ProductId { get; init; }

    public required int Version { get; set; }

    public required byte[] IdBody { get; init; }

    public int Updates { get; set; }
}

/// <summary>
/// One arm's host on Kestrel (loopback, a free port) and the client that calls it. The client is the same for every
/// arm: HTTP/1.1 with keep-alive, request bodies serialized once where they do not change, responses read to the end and
/// parsed only where the next call needs a value from them.
/// </summary>
public sealed class WebHarness : IAsyncDisposable {
    private static readonly MediaTypeHeaderValue Json = new("application/json");
    private static readonly byte[] CreateBody = Serialize(new CreateRequest("Desk lamp", 19.90m, 5),
        WebBenchJsonContext.Default.CreateRequest);
    private static readonly byte[] ListBody = Serialize(new ListRequest(), WebBenchJsonContext.Default.ListRequest);

    private readonly WebApplication _app;
    private readonly HttpClient _http;

    private WebHarness(WebApplication app, HttpClient http) {
        _app = app;
        _http = http;
    }

    public WebArm Arm { get; private init; }

    /// <summary>Starts <paramref name="arm"/>'s host, seeds <paramref name="seedRows"/> products and checks every operation.</summary>
    public static async Task<WebHarness> StartAsync(WebArm arm, bool telemetry, int connections = 64, int seedRows = 1000) {
        var app = BaselineHosts.Build(arm, new BenchmarkHostOptions { Telemetry = telemetry });
        await app.StartAsync();
        var http = new HttpClient(new SocketsHttpHandler {
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = connections,
            PooledConnectionLifetime = Timeout.InfiniteTimeSpan,
        }) {
            BaseAddress = new Uri(app.Urls.First().TrimEnd('/') + "/rpc/"),
            DefaultRequestVersion = HttpVersion.Version11,
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", BenchmarkInfrastructure.CreateToken());
        http.DefaultRequestHeaders.ExpectContinue = false;

        var harness = new WebHarness(app, http) { Arm = arm };
        for (var i = 0; i < seedRows; i++) await harness.CreateAsync();
        await harness.CheckAsync();
        return harness;
    }

    public async Task<WebCaller> NewCallerAsync() {
        var product = await CreateAndReadAsync();
        return new WebCaller {
            ProductId = product.Id,
            Version = product.Version,
            IdBody = Serialize(new IdRequest(product.Id), WebBenchJsonContext.Default.IdRequest),
        };
    }

    public Task RunAsync(WebOperation operation, WebCaller caller) => operation switch {
        WebOperation.Create => CreateAsync(),
        WebOperation.Get => GetAsync(caller),
        WebOperation.Update => UpdateAsync(caller),
        WebOperation.List => ListAsync(),
        WebOperation.CreateDelete => CreateDeleteAsync(),
        _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
    };

    public async Task CreateAsync() {
        using var response = await PostAsync("products.create", CreateBody);
        await DrainAsync(response);
    }

    public async Task GetAsync(WebCaller caller) {
        using var response = await PostAsync("products.get", caller.IdBody);
        await DrainAsync(response);
    }

    public async Task UpdateAsync(WebCaller caller) {
        var body = Serialize(
            new UpdateRequest(caller.ProductId, caller.Version, (caller.Updates++ & 1) == 0 ? "Desk lamp" : "Floor lamp",
                24.50m, 7),
            WebBenchJsonContext.Default.UpdateRequest);
        using var response = await PostAsync("products.update", body);
        var saved = await ReadAsync(response, WebBenchJsonContext.Default.ProductDto);
        caller.Version = saved.Version;
    }

    public async Task ListAsync() {
        using var response = await PostAsync("products.list", ListBody);
        await DrainAsync(response);
    }

    public async Task CreateDeleteAsync() {
        var created = await CreateAndReadAsync();
        using var response = await PostAsync("products.delete",
            Serialize(new IdRequest(created.Id), WebBenchJsonContext.Default.IdRequest));
        await DrainAsync(response);
    }

    public async ValueTask DisposeAsync() {
        _http.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private async Task<ProductDto> CreateAndReadAsync() {
        using var response = await PostAsync("products.create", CreateBody);
        return await ReadAsync(response, WebBenchJsonContext.Default.ProductDto);
    }

    // Honesty guard: every operation must answer its happy path on every arm, or an arm that fails fast would win.
    private async Task CheckAsync() {
        var caller = await NewCallerAsync();
        await GetAsync(caller);
        var before = caller.Version;
        await UpdateAsync(caller);
        if (caller.Version != before + 1)
            throw new InvalidOperationException($"{Arm}: the update answered version {caller.Version}, expected {before + 1}.");

        using (var response = await PostAsync("products.list", ListBody)) {
            var page = await ReadAsync(response, WebBenchJsonContext.Default.ProductPageDto);
            if (page.Items.Count != 20 || page.Total < 1000)
                throw new InvalidOperationException($"{Arm}: the list answered {page.Items.Count} of {page.Total}.");
        }

        await CreateDeleteAsync();
    }

    private async Task<HttpResponseMessage> PostAsync(string operation, byte[] body) {
        using var request = new HttpRequestMessage(HttpMethod.Post, operation) {
            Content = new ByteArrayContent(body) { Headers = { ContentType = Json } },
        };
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        if (!response.IsSuccessStatusCode) {
            var text = await response.Content.ReadAsStringAsync();
            response.Dispose();
            throw new InvalidOperationException($"{Arm}: {operation} answered {(int)response.StatusCode}: {text}");
        }

        return response;
    }

    private static async Task DrainAsync(HttpResponseMessage response) {
        await using var stream = await response.Content.ReadAsStreamAsync();
        await stream.CopyToAsync(Stream.Null);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> type) {
        await using var stream = await response.Content.ReadAsStreamAsync();
        return await JsonSerializer.DeserializeAsync(stream, type)
               ?? throw new InvalidOperationException("The response was empty.");
    }

    private static byte[] Serialize<T>(T value, JsonTypeInfo<T> type) => JsonSerializer.SerializeToUtf8Bytes(value, type);
}
