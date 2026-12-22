using System.Net;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Blobs;
using Elarion.Blobs.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Blobs;

/// <summary>
/// End-to-end tests for the owner-scoped streaming download endpoint over a real Kestrel host — the download
/// leg of the staged-blob file tier: only the exact recorded owner can read a blob, everything else is 404
/// (never leaking ownership), and the payload streams with its content type and leaf file name.
/// </summary>
public sealed class BlobDownloadEndpointsTests {
    private static readonly BlobRef ExportRef = new() { Value = "export-1" };

    private static BlobMetadata ExportMetadata(
        string? ownerId = "user-1", string container = "uploads", BlobLifecycleState state = BlobLifecycleState.Pending) {
        return new BlobMetadata {
            Id = ExportRef.Value,
            Container = container,
            Name = $"{ownerId ?? "nobody"}/abc123/clients.xlsx",
            ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            Size = 3,
            CreatedAt = DateTimeOffset.UnixEpoch,
            State = state,
            OwnerId = ownerId
        };
    }

    [Fact]
    public async Task Download_OwnersBlob_StreamsContentWithTypeAndLeafName() {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(ct);
        host.Store.Seed(ExportRef, ExportMetadata(), [1, 2, 3]);

        var response = await host.Client.GetAsync($"/_elarion/blobs/{ExportRef.Value}", ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType
            .Should().Be("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        response.Content.Headers.ContentDisposition!.ToString()
            .Should().Contain("attachment").And.Contain("clients.xlsx");
        response.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        (await response.Content.ReadAsByteArrayAsync(ct)).Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task Download_OtherUsersBlob_Returns404() {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(ct);
        host.Store.Seed(ExportRef, ExportMetadata("user-2"), [1]);

        var response = await host.Client.GetAsync($"/_elarion/blobs/{ExportRef.Value}", ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Download_UnownedBlob_Returns404() {
        // Fail closed: a blob with no recorded owner is readable by no one.
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(ct);
        host.Store.Seed(ExportRef, ExportMetadata(null), [1]);

        var response = await host.Client.GetAsync($"/_elarion/blobs/{ExportRef.Value}", ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Download_ForeignContainer_Returns404() {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(ct);
        host.Store.Seed(ExportRef, ExportMetadata(container: "avatars"), [1]);

        var response = await host.Client.GetAsync($"/_elarion/blobs/{ExportRef.Value}", ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Download_OwnersCommittedBlob_Returns404() {
        // A committed blob belongs to a record and is read through that record's own authorized path.
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(ct);
        host.Store.Seed(ExportRef, ExportMetadata(state: BlobLifecycleState.Committed), [1]);

        var response = await host.Client.GetAsync($"/_elarion/blobs/{ExportRef.Value}", ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Download_MissingBlob_Returns404() {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(ct);

        var response = await host.Client.GetAsync("/_elarion/blobs/nope", ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Download_Unauthenticated_Returns401() {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(ct, new FakeCurrentUser("user-1", false));
        host.Store.Seed(ExportRef, ExportMetadata(), [1]);

        var response = await host.Client.GetAsync($"/_elarion/blobs/{ExportRef.Value}", ct);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Download_AnswersARange_AndAHead() {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(ct);
        host.Store.Seed(ExportRef, ExportMetadata() with { ContentSha256 = "abc" }, [1, 2, 3]);

        var part = await SendAsync(host, HttpMethod.Get, "bytes=1-");
        var head = await SendAsync(host, HttpMethod.Head, null);

        part.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        part.Content.Headers.ContentRange!.ToString().Should().Be("bytes 1-2/3");
        part.Content.Headers.ContentDisposition!.FileName.Should().Be("clients.xlsx");
        part.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        (await part.Content.ReadAsByteArrayAsync(ct)).Should().Equal(2, 3);
        head.StatusCode.Should().Be(HttpStatusCode.OK);
        head.Content.Headers.ContentLength.Should().Be(3);
        head.Headers.ETag!.Tag.Should().Be("\"abc\"");
        head.Headers.AcceptRanges.Should().Equal("bytes");
        // Only the range was opened, for both.
        host.Store.Opened.Should().Equal(new ByteRange { Offset = 1, Length = 2 });
    }

    // Who may read a blob is decided before the range, the condition or the method: none of them tells a stranger that
    // the blob exists, how large it is or which version it has.
    [Theory]
    [InlineData("other user", 404)]
    [InlineData("no owner", 404)]
    [InlineData("other container", 404)]
    [InlineData("committed", 404)]
    [InlineData("missing", 404)]
    [InlineData("anonymous", 401)]
    public async Task Download_ItsRulesHoldForEveryFormOfTheRequest(string scenario, int status) {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(ct, new FakeCurrentUser("user-1", scenario != "anonymous"));
        var metadata = scenario switch {
            "other user" => ExportMetadata("user-2"),
            "no owner" => ExportMetadata(null),
            "other container" => ExportMetadata(container: "avatars"),
            "committed" => ExportMetadata(state: BlobLifecycleState.Committed),
            _ => ExportMetadata()
        };
        if (scenario != "missing")
            host.Store.Seed(ExportRef, metadata with { ContentSha256 = "abc" }, [1, 2, 3]);

        HttpResponseMessage[] responses = [
            await SendAsync(host, HttpMethod.Get, null),
            await SendAsync(host, HttpMethod.Get, "bytes=0-1"),
            await SendAsync(host, HttpMethod.Get, "bytes=500-"),
            await SendAsync(host, HttpMethod.Get, null, "\"abc\""),
            await SendAsync(host, HttpMethod.Head, null),
            await SendAsync(host, HttpMethod.Head, null, "\"abc\"")
        ];

        foreach (var response in responses) {
            ((int)response.StatusCode).Should().Be(status);
            response.Headers.ETag.Should().BeNull();
            response.Headers.AcceptRanges.Should().BeEmpty();
            response.Content.Headers.Contains("Content-Range").Should().BeFalse();
        }

        host.Store.Opened.Should().BeEmpty();
    }

    private static async Task<HttpResponseMessage> SendAsync(
        TestHost host, HttpMethod method, string? range, string? ifNoneMatch = null) {
        using var request = new HttpRequestMessage(method, $"/_elarion/blobs/{ExportRef.Value}");
        if (range is not null) request.Headers.TryAddWithoutValidation("Range", range);
        if (ifNoneMatch is not null) request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
        return await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static async Task<TestHost> StartAsync(
        CancellationToken cancellationToken,
        FakeCurrentUser? user = null) {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        var store = new FakeBlobStore();
        builder.Services.AddSingleton<IBlobStore>(store);
        builder.Services.AddScoped<ICurrentUser>(_ => user ?? new FakeCurrentUser("user-1", true));
        builder.Services.AddProblemDetails();
        builder.Services.AddElarionBlobUploads();

        var app = builder.Build();
        app.MapElarionBlobDownloads();
        await app.StartAsync(cancellationToken);

        var baseAddress = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var client = new HttpClient { BaseAddress = new Uri(baseAddress) };
        return new TestHost(app, client, store);
    }

    private sealed class TestHost(WebApplication app, HttpClient client, FakeBlobStore store) : IAsyncDisposable {
        public HttpClient Client { get; } = client;

        public FakeBlobStore Store { get; } = store;

        public async ValueTask DisposeAsync() {
            Client.Dispose();
            await app.DisposeAsync();
        }
    }

    private sealed class FakeCurrentUser(string userId, bool isAuthenticated) : ICurrentUser {
        public string UserId { get; } = userId;

        public string? Email => null;

        public IReadOnlyList<string> Roles => [];

        public bool IsAuthenticated { get; } = isAuthenticated;

        public bool IsInRole(string role) {
            return false;
        }
    }
}
