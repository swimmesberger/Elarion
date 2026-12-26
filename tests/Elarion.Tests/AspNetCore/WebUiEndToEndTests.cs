using System.IO.Compression;
using System.Net;
using System.Text;
using AwesomeAssertions;
using Elarion.AspNetCore.WebUi;
using Elarion.AspNetCore.WebUi.Tool;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.AspNetCore;

/// <summary>
/// The web UI over a real Kestrel host (spec 0098): the files of <see cref="Files"/>, packed by the build's tool and read
/// from the pack as from an application's assembly.
/// </summary>
public sealed class WebUiEndToEndTests {
    private const string Navigation = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";
    private const string Immutable = "public, max-age=31536000, immutable";

    private const string DefaultPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; "
        + "font-src 'self' data:; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'self'";

    private static readonly string Script = string.Concat(Enumerable.Repeat("export const answer = 42;\n", 8000));

    private static readonly Dictionary<string, byte[]> Files = new() {
        ["index.html"] = Encoding.UTF8.GetBytes("<!doctype html><title>Start</title>" + new string(' ', 400)),
        ["assets/app-1a2b3c.js"] = Encoding.UTF8.GetBytes(Script),
        ["assets/logo-9z.png"] = [.. Enumerable.Range(0, 1000).Select(static i => (byte)(i * 7))],
        ["sw.js"] = "self.skipWaiting()"u8.ToArray(),
        ["manifest.webmanifest"] = "{}"u8.ToArray(),
        ["empty.txt"] = [],
        ["docs/index.html"] = "<title>Docs</title>"u8.ToArray(),
        [".well-known/security.txt"] = "Contact: x"u8.ToArray(),
        [".vite/manifest.json"] = "{}"u8.ToArray(),
        [".DS_Store"] = [1]
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("gzip, deflate, br, zstd", "br")]
    [InlineData("gzip", "gzip")]
    [InlineData("gzip, br;q=0.5", "gzip")]
    [InlineData("br;q=0, gzip;q=0.1", "gzip")]
    [InlineData("*", "br")]
    [InlineData("*, br;q=0", "gzip")]
    [InlineData("gzip;q=0.5, identity", null)]
    [InlineData("identity", null)]
    [InlineData("*;q=0", null)]
    [InlineData("zstd", null)]
    [InlineData("", null)]
    [InlineData("nonsense;;q", null)]
    public async Task ACompressedScript_IsSentInTheFormTheClientPrefers(string acceptEncoding, string? expected) {
        await using var host = await Host.StartAsync();

        var response = await host.SendAsync("GET", "/assets/app-1a2b3c.js", ("Accept-Encoding", acceptEncoding));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentEncoding.Should().Equal(expected is null ? [] : [expected]);
        response.Headers.Vary.Should().Equal("Accept-Encoding");
        response.Content.Headers.ContentType!.ToString().Should().Be("text/javascript; charset=utf-8");
        response.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        var body = await response.Content.ReadAsByteArrayAsync(Ct);
        body.LongLength.Should().Be(response.Content.Headers.ContentLength);
        Encoding.UTF8.GetString(Decode(body, expected)).Should().Be(Script);
        if (expected is not null) body.Length.Should().BeLessThan(Script.Length / 10);
    }

    [Fact]
    public async Task AnImage_IsSentAsItIs_AndDependsOnNoHeader() {
        await using var host = await Host.StartAsync();

        var response = await host.SendAsync("GET", "/assets/logo-9z.png", ("Accept-Encoding", "br, gzip"));

        response.Content.Headers.ContentEncoding.Should().BeEmpty();
        response.Headers.Vary.Should().BeEmpty();
        response.Content.Headers.ContentType!.ToString().Should().Be("image/png");
        (await response.Content.ReadAsByteArrayAsync(Ct)).Should().Equal(Files["assets/logo-9z.png"]);
    }

    [Fact]
    public async Task EveryForm_HasAStrongTagOfItsOwn_AndOnlyItsOwnAnswers304() {
        await using var host = await Host.StartAsync();
        var tags = new List<string>();
        foreach (var encoding in new[] { "br", "gzip", "identity" })
            tags.Add((await host.SendAsync("GET", "/assets/app-1a2b3c.js", ("Accept-Encoding", encoding))).Headers.ETag!.ToString());

        tags.Should().OnlyHaveUniqueItems().And.NotContain(tag => tag.StartsWith("W/"));

        var unchanged = await host.SendAsync("GET", "/assets/app-1a2b3c.js", ("Accept-Encoding", "br"), ("If-None-Match", tags[0]));
        unchanged.StatusCode.Should().Be(HttpStatusCode.NotModified);
        unchanged.Headers.ETag!.ToString().Should().Be(tags[0]);
        unchanged.Headers.Vary.Should().Equal("Accept-Encoding");
        unchanged.Headers.GetValues("Cache-Control").Should().Equal(Immutable);
        (await unchanged.Content.ReadAsByteArrayAsync(Ct)).Should().BeEmpty();

        var otherForm = await host.SendAsync("GET", "/assets/app-1a2b3c.js", ("Accept-Encoding", "gzip"), ("If-None-Match", tags[0]));
        otherForm.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("/assets/app-1a2b3c.js", Immutable)]
    [InlineData("/assets/logo-9z.png", Immutable)]
    [InlineData("/", "no-cache")]
    [InlineData("/index.html", "no-cache")]
    [InlineData("/sw.js", "no-cache")]
    [InlineData("/manifest.webmanifest", "no-cache")]
    [InlineData("/read/welcome", "no-cache")]
    public async Task ContentHashedFiles_AreKept_AndTheOthersAreAskedForAgain(string path, string expected) {
        await using var host = await Host.StartAsync();

        var response = await host.SendAsync("GET", path, ("Accept", Navigation));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.GetValues("Cache-Control").Should().Equal(expected);
    }

    [Fact]
    public async Task TheApplication_ReplacesTheCachingOfAPath_AndNamesItsAssetFolder() {
        await using var host = await Host.StartAsync(options: options => {
            options.CacheControl = path => path == "/sw.js" ? "no-store" : null;
            options.AssetPaths.Clear();
            options.AssetPaths.Add("/docs/");
        });

        (await host.SendAsync("GET", "/sw.js")).Headers.GetValues("Cache-Control").Should().Equal("no-store");
        (await host.SendAsync("GET", "/docs/index.html")).Headers.GetValues("Cache-Control").Should().Equal(Immutable);
        (await host.SendAsync("GET", "/assets/logo-9z.png")).Headers.GetValues("Cache-Control").Should().Equal("no-cache");
    }

    [Theory]
    [InlineData("/assets/app-1a2b3c.js")]
    [InlineData("/")]
    [InlineData("/read/welcome")]
    public async Task AHead_AnswersTheHeadersOfTheGet_WithoutContent(string path) {
        await using var host = await Host.StartAsync();

        var get = await host.SendAsync("GET", path, ("Accept", Navigation), ("Accept-Encoding", "br"));
        var head = await host.SendAsync("HEAD", path, ("Accept", Navigation), ("Accept-Encoding", "br"));

        head.StatusCode.Should().Be(HttpStatusCode.OK);
        head.Content.Headers.ContentLength.Should().Be(get.Content.Headers.ContentLength).And.BePositive();
        head.Content.Headers.ContentEncoding.Should().Equal(get.Content.Headers.ContentEncoding);
        head.Headers.ETag.Should().Be(get.Headers.ETag);
        (await head.Content.ReadAsByteArrayAsync(Ct)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("bytes=100-199", 100, 100)]
    [InlineData("bytes=-10", 990, 10)]
    public async Task ARange_IsAnsweredWithThatPart(string range, int offset, int length) {
        await using var host = await Host.StartAsync();

        var response = await host.SendAsync("GET", "/assets/logo-9z.png", ("Range", range));

        response.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        response.Content.Headers.GetValues("Content-Range").Should().Equal($"bytes {offset}-{offset + length - 1}/1000");
        (await response.Content.ReadAsByteArrayAsync(Ct)).Should().Equal(Files["assets/logo-9z.png"].Skip(offset).Take(length));
    }

    [Fact]
    public async Task ARangePastTheEnd_AndAFailedPrecondition_SendNoFile() {
        await using var host = await Host.StartAsync();

        var past = await host.SendAsync("GET", "/assets/logo-9z.png", ("Range", "bytes=1000-"));
        past.StatusCode.Should().Be(HttpStatusCode.RequestedRangeNotSatisfiable);
        past.Content.Headers.GetValues("Content-Range").Should().Equal("bytes */1000");
        past.Headers.CacheControl.Should().BeNull();

        var failed = await host.SendAsync("GET", "/assets/logo-9z.png", ("If-Match", "\"other\""));
        failed.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        (await failed.Content.ReadAsByteArrayAsync(Ct)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("/read/welcome")]
    [InlineData("/read/welcome/")]
    [InlineData("/packages/chart.js")]
    [InlineData("/packages/%40scope%2Fname/1.0.0")]
    [InlineData("/assets")]
    [InlineData("/apis")]
    public async Task ARouteAPersonOpens_GetsTheStartPage(string path) {
        await using var host = await Host.StartAsync();

        var response = await host.SendAsync("GET", path, ("Accept", Navigation), ("Accept-Encoding", "br"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        response.Headers.Vary.Should().BeEquivalentTo("Accept", "Accept-Encoding");
        Encoding.UTF8.GetString(Decode(await response.Content.ReadAsByteArrayAsync(Ct), "br")).Should().Contain("<title>Start</title>");
    }

    [Theory]
    // What a page loads never names text/html.
    [InlineData("GET", "/assets/app-old.js", "*/*")]
    [InlineData("GET", "/app-old.js", "*/*")]
    [InlineData("GET", "/logo.png", "image/avif,image/webp,*/*;q=0.8")]
    [InlineData("GET", "/read/welcome", "application/json")]
    [InlineData("GET", "/read/welcome", null)]
    [InlineData("GET", "/read/welcome", "application/json, text/html;q=0")]
    // Opened in the browser: a missing content-hashed file, and what belongs to the endpoints.
    [InlineData("GET", "/assets/app-old.js", Navigation)]
    [InlineData("GET", "/api", Navigation)]
    [InlineData("GET", "/api/unknown", Navigation)]
    [InlineData("GET", "/API/unknown", Navigation)]
    [InlineData("GET", "/rpc/unknown", Navigation)]
    [InlineData("GET", "/mcp/unknown", Navigation)]
    [InlineData("HEAD", "/api/unknown", Navigation)]
    [InlineData("GET", "/.well-known/unknown", Navigation)]
    [InlineData("POST", "/read/welcome", Navigation)]
    [InlineData("POST", "/api/unknown", "*/*")]
    // Left out of the pack.
    [InlineData("GET", "/.vite/manifest.json", "*/*")]
    [InlineData("GET", "/.DS_Store", "*/*")]
    public async Task WhatIsNotThere_Is404(string method, string path, string? accept) {
        await using var host = await Host.StartAsync();

        var response = await host.SendAsync(method, path, accept is null ? [] : [("Accept", accept)]);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsByteArrayAsync(Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task OtherFiles_AreServedWhereTheyLie() {
        await using var host = await Host.StartAsync();

        (await host.TextAsync("/docs/")).Should().Be("<title>Docs</title>");
        (await host.TextAsync("/.well-known/security.txt")).Should().Be("Contact: x");
        var empty = await host.SendAsync("GET", "/empty.txt");
        empty.StatusCode.Should().Be(HttpStatusCode.OK);
        empty.Content.Headers.ContentLength.Should().Be(0);
        var posted = await host.SendAsync("POST", "/sw.js");
        posted.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        posted.Content.Headers.Allow.Should().Equal("GET", "HEAD");
    }

    [Fact]
    public async Task AnEndpointOfTheApplication_WinsOverTheWebUi_WhereverItIsMapped() {
        await using var host = await Host.StartAsync(
            before: app => app.MapGet("/read/{slug}", (string slug) => "first " + slug),
            after: app => app.MapGet("/api/items", () => "items"));

        (await host.TextAsync("/read/x", ("Accept", Navigation))).Should().Be("first x");
        (await host.TextAsync("/api/items", ("Accept", Navigation))).Should().Be("items");
    }

    [Fact]
    public async Task BelowThePrefixOfAGroup_OnlyThatPrefixIsTheWebUis() {
        await using var host = await Host.StartAsync(prefix: "/admin");

        foreach (var path in new[] { "/admin", "/admin/", "/admin/users/1" })
            (await host.TextAsync(path, ("Accept", Navigation))).Should().Contain("<title>Start</title>", path);
        (await host.SendAsync("GET", "/admin/assets/app-1a2b3c.js")).Headers.GetValues("Cache-Control").Should().Equal(Immutable);
        (await host.SendAsync("GET", "/admin/api/unknown", ("Accept", Navigation))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await host.SendAsync("GET", "/other", ("Accept", Navigation))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await host.SendAsync("GET", "/", ("Accept", Navigation))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task BelowAPathBase_EveryPathWorks() {
        await using var host = await Host.StartAsync(before: app => {
            app.UsePathBase("/tool");
            app.UseRouting();
        });

        (await host.TextAsync("/tool/", ("Accept", Navigation))).Should().Contain("<title>Start</title>");
        (await host.TextAsync("/tool/read/x", ("Accept", Navigation))).Should().Contain("<title>Start</title>");
        (await host.TextAsync("/tool/sw.js")).Should().Be("self.skipWaiting()");
        (await host.SendAsync("GET", "/tool/api/x", ("Accept", Navigation))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task TheConventions_SayWhoMayLoadTheWebUi() {
        await using var closed = await Host.StartAsync(signIn: true);
        (await closed.SendAsync("GET", "/", ("Accept", Navigation))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        await using var open = await Host.StartAsync(signIn: true, conventions: builder => builder.AllowAnonymous());
        (await open.SendAsync("GET", "/", ("Accept", Navigation))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("/", null)]
    [InlineData("/read/welcome", Navigation)]
    public async Task WithoutAWebUi_TheBrowserSaysWhatToDo_AndTheLogWarns(string path, string? accept) {
        await using var host = await Host.StartAsync(files: new Dictionary<string, byte[]>());

        var response = await host.SendAsync("GET", path, accept is null ? [] : [("Accept", accept)]);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("ElarionWebUiDirectory").And.Contain("dev server");
        host.Warnings.Should().ContainSingle(message => message.Contains("without its web UI"));
        (await host.SendAsync("GET", "/app.js")).Content.Headers.ContentLength.Should().Be(0);
    }

    [Fact]
    public async Task EveryPage_CarriesTheContentSecurityPolicy_AndNoOtherAnswerDoes() {
        await using var host = await Host.StartAsync(before: static app => app.MapGet("/api/x", static () => "x"));

        var page = await host.SendAsync("GET", "/");
        Policy(page).Should().Be(DefaultPolicy);
        page.Headers.Contains("X-Frame-Options").Should().BeFalse("frame-ancestors says it");
        page.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        Policy(await host.SendAsync("GET", "/read/x", ("Accept", Navigation))).Should().Be(DefaultPolicy);
        Policy(await host.SendAsync("HEAD", "/docs/")).Should().Be(DefaultPolicy);

        var part = await host.SendAsync("GET", "/", ("Range", "bytes=0-3"));
        part.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        Policy(part).Should().Be(DefaultPolicy);
        var unchanged = await host.SendAsync("GET", "/", ("If-None-Match", page.Headers.ETag!.ToString()));
        unchanged.StatusCode.Should().Be(HttpStatusCode.NotModified);
        Policy(unchanged).Should().Be(DefaultPolicy);

        Policy(await host.SendAsync("GET", "/assets/app-1a2b3c.js")).Should().BeNull();
        Policy(await host.SendAsync("GET", "/manifest.webmanifest")).Should().BeNull();
        Policy(await host.SendAsync("GET", "/api/x")).Should().BeNull();
    }

    [Fact]
    public async Task TheApplication_ChangesSingleDirectives() {
        await using var host = await Host.StartAsync(options: static options => {
            options.ContentSecurityPolicy["connect-src"] = "'self' https://storage.example.com";
            options.ContentSecurityPolicy["Style-Src"] = "'self'";
            options.ContentSecurityPolicy["upgrade-insecure-requests"] = "";
            options.ContentSecurityPolicy.Remove("base-uri");
        });

        Policy(await host.SendAsync("GET", "/")).Should().Be(
            "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data: blob:; font-src 'self' data:; "
            + "object-src 'none'; form-action 'self'; frame-ancestors 'self'; "
            + "connect-src 'self' https://storage.example.com; upgrade-insecure-requests");
    }

    [Fact]
    public async Task TheApplication_SendsNoPolicy_OrOneOfItsOwn() {
        await using var none = await Host.StartAsync(options: static options => options.ContentSecurityPolicy.Clear());
        Policy(await none.SendAsync("GET", "/")).Should().BeNull();

        await using var own = await Host.StartAsync(before: static app => app.Use(static (context, next) => {
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'";
            return next(context);
        }));
        Policy(await own.SendAsync("GET", "/")).Should().Be("default-src 'none'");
    }

    [Theory]
    [InlineData("connect-src", "https://a.example; script-src *")]
    [InlineData("connect-src", "https://a.example, default-src *")]
    [InlineData("connect-src", "https://a.example\r\nX-Other: 1")]
    [InlineData("connect-src", "https://ä.example")]
    [InlineData("script src", "'self'")]
    [InlineData("script-src;", "'self'")]
    [InlineData("", "'self'")]
    public async Task ADirectiveThatWouldBreakThePolicy_IsRefusedWhenTheWebUiIsMapped(string name, string value) {
        var act = () => Host.StartAsync(options: options => options.ContentSecurityPolicy[name] = value);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*content security policy*");
    }

    [Fact]
    public async Task AFolder_IsReadAnewForEachRequest_WithTheSameRules() {
        var folder = Directory.CreateTempSubdirectory("elarion-web-ui-").FullName;
        try {
            await using var host = await Host.StartAsync(open: rule => new FolderWebUiFiles(folder, rule));
            (await host.SendAsync("GET", "/")).StatusCode.Should().Be(HttpStatusCode.NotFound);

            Write(folder, Files);
            var first = await host.SendAsync("GET", "/assets/app-1a2b3c.js", ("Accept-Encoding", "br"));
            first.Content.Headers.ContentEncoding.Should().BeEmpty();
            first.Headers.GetValues("Cache-Control").Should().Equal(Immutable);
            (await first.Content.ReadAsStringAsync(Ct)).Should().Be(Script);
            (await host.TextAsync("/read/x", ("Accept", Navigation))).Should().Contain("<title>Start</title>");

            await File.WriteAllTextAsync(Path.Combine(folder, "sw.js"), "changed", Ct);
            (await host.TextAsync("/sw.js")).Should().Be("changed");

            foreach (var left in new[] { "/.vite/manifest.json", "/..%2f..%2fetc%2fpasswd", "/%5c..%5cx", "/assets" })
                (await host.SendAsync("GET", left)).StatusCode.Should().Be(HttpStatusCode.NotFound, left);
        }
        finally {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void TheSameFiles_GiveTheSamePack() {
        PackFiles(Files).Should().Equal(PackFiles(Files.Reverse()));
    }

    // SC-003: the forms are read through the stream into the response's buffers.
    [Fact]
    public async Task ServingALargeFile_AllocatesNoCopyOfIt() {
        var content = new byte[16 * 1024 * 1024];
        new Random(1).NextBytes(content);
        await using var host = await Host.StartAsync(files: new Dictionary<string, byte[]> { ["index.html"] = [1], ["film.mp4"] = content });
        await host.DrainAsync("/film.mp4");

        var before = GC.GetTotalAllocatedBytes(true);
        for (var i = 0; i < 4; i++) (await host.DrainAsync("/film.mp4")).Should().Be(content.Length);

        // Other tests allocate at the same time, so the bound is one copy of the file for the four requests.
        (GC.GetTotalAllocatedBytes(true) - before).Should().BeLessThan(4L * content.Length);
    }

    private static byte[] Decode(byte[] body, string? encoding) {
        if (encoding is null) return body;

        using var source = new MemoryStream(body);
        using Stream decoder = encoding == "br"
            ? new BrotliStream(source, CompressionMode.Decompress)
            : new GZipStream(source, CompressionMode.Decompress);
        using var decoded = new MemoryStream();
        decoder.CopyTo(decoded);
        return decoded.ToArray();
    }

    private static void Write(string folder, IEnumerable<KeyValuePair<string, byte[]>> files) {
        foreach (var (path, content) in files) {
            var file = Path.Combine(folder, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, content);
        }
    }

    private static byte[] PackFiles(IEnumerable<KeyValuePair<string, byte[]>> files) {
        var folder = Directory.CreateTempSubdirectory("elarion-web-ui-").FullName;
        var pack = folder + ".pack";
        try {
            Write(folder, files);
            WebUiPacker.Pack(folder, pack);
            return File.ReadAllBytes(pack);
        }
        finally {
            Directory.Delete(folder, true);
            File.Delete(pack);
        }
    }

    private static string? Policy(HttpResponseMessage response) {
        return response.Headers.TryGetValues("Content-Security-Policy", out var values) ? values.Single() : null;
    }

    private sealed class Host(WebApplication app, HttpClient client, WarningCollector warnings) : IAsyncDisposable {
        public IReadOnlyCollection<string> Warnings => warnings.Messages;

        public static async Task<Host> StartAsync(
            IReadOnlyDictionary<string, byte[]>? files = null,
            Action<ElarionWebUiOptions>? options = null,
            string prefix = "",
            Action<WebApplication>? before = null,
            Action<WebApplication>? after = null,
            bool signIn = false,
            Action<IEndpointConventionBuilder>? conventions = null,
            Func<Func<string, string>, IWebUiFiles>? open = null) {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var warnings = new WarningCollector();
            builder.Logging.AddProvider(warnings);
            if (signIn) {
                builder.Services.AddAuthentication("none").AddScheme<AuthenticationSchemeOptions, NobodyHandler>("none", null);
                builder.Services.AddAuthorizationBuilder().SetFallbackPolicy(
                    new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
            }

            var app = builder.Build();
            before?.Invoke(app);
            var settings = new ElarionWebUiOptions();
            options?.Invoke(settings);
            var pack = PackFiles(files ?? Files);
            var mapped = ((IEndpointRouteBuilder)(prefix.Length > 0 ? app.MapGroup(prefix) : app)).MapElarionWebUi(
                settings, open ?? (rule => EmbeddedWebUiFiles.From(() => new MemoryStream(pack, false), rule)));
            conventions?.Invoke(mapped);
            after?.Invoke(app);
            await app.StartAsync(Ct);
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var client = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.None }) {
                BaseAddress = new Uri(address)
            };
            return new Host(app, client, warnings);
        }

        public async Task<HttpResponseMessage> SendAsync(string method, string path, params (string Name, string Value)[] headers) {
            var request = new HttpRequestMessage(new HttpMethod(method), path);
            foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value).Should().BeTrue();
            return await client.SendAsync(request, Ct);
        }

        public async Task<string> TextAsync(string path, params (string Name, string Value)[] headers) {
            var response = await SendAsync("GET", path, headers);
            response.StatusCode.Should().Be(HttpStatusCode.OK, path);
            return await response.Content.ReadAsStringAsync(Ct);
        }

        public async Task<long> DrainAsync(string path) {
            using var response = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, Ct);
            await using var body = await response.Content.ReadAsStreamAsync(Ct);
            var buffer = new byte[64 * 1024];
            var total = 0L;
            int read;
            while ((read = await body.ReadAsync(buffer, Ct)) > 0) total += read;
            return total;
        }

        public async ValueTask DisposeAsync() {
            client.Dispose();
            await app.DisposeAsync();
        }
    }

    private sealed class NobodyHandler(
        Microsoft.Extensions.Options.IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder) {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
            return Task.FromResult(AuthenticateResult.NoResult());
        }
    }

    private sealed class WarningCollector : ILoggerProvider, ILogger {
        public System.Collections.Concurrent.ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) {
            return this;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) {
            return logLevel >= LogLevel.Warning;
        }

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
            if (IsEnabled(logLevel)) Messages.Enqueue(formatter(state, exception));
        }

        public void Dispose() { }
    }
}
