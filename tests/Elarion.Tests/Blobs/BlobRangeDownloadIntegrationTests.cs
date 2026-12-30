using System.Net;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.AspNetCore;
using Elarion.Blobs;
using Elarion.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using static Elarion.Tests.Blobs.BlobTestContent;
using static Elarion.Tests.Blobs.PostgreSqlBlobContentRowsIntegrationTests;

namespace Elarion.Tests.Blobs;

/// <summary>
/// A stored blob over HTTP, from a real PostgreSQL through a real Kestrel host (spec 0096): the built-in download endpoint
/// and one the host maps itself answer a range by reading only that part, a client joins a resumed download to the exact
/// file, and a client that leaves gives the database its connection back. Skips when Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class BlobRangeDownloadIntegrationTests(PostgreSqlBlobStoreFixture fixture)
    : IClassFixture<PostgreSqlBlobStoreFixture> {
    private const int MiB = 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, "/_elarion/blobs/")]
    [InlineData(StoreHost.EntityFrameworkCore, "/own/")]
    [InlineData(StoreHost.Sql, "/_elarion/blobs/")]
    [InlineData(StoreHost.Sql, "/own/")]
    public async Task ADownloadThatBrokeOff_IsResumedToTheExactFile(StoreHost kind, string path) {
        var stored = await fixture.GetHostAsync(kind);
        await using var web = await StartAsync(stored);
        var content = Random(3 * MiB + 17, 61);
        var blobRef = await SaveAsync(stored, content);

        // Off a row boundary, and off the end of the first row.
        const int have = MiB + 4711;
        var first = await web.SendAsync("GET", path, blobRef, ("Range", $"bytes=0-{have - 1}"));
        var rest = await web.SendAsync("GET", path, blobRef,
            ("Range", $"bytes={have}-"), ("If-Range", first.Headers.ETag!.ToString()));

        first.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        first.Headers.ETag!.Tag.Should().Be($"\"{Sha256(content)}\"");
        rest.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        rest.Content.Headers.ContentRange!.ToString().Should().Be($"bytes {have}-{content.Length - 1}/{content.Length}");
        byte[] joined = [
            .. await first.Content.ReadAsByteArrayAsync(Ct), .. await rest.Content.ReadAsByteArrayAsync(Ct)
        ];
        Sha256(joined).Should().Be(Sha256(content));
    }

    [Fact]
    public async Task ABlobSavedAgain_IsNotJoinedToAPartOfTheOldOne() {
        var stored = await fixture.GetHostAsync(StoreHost.Sql);
        await using var web = await StartAsync(stored);
        var request = NewOwnedRequest();
        var old = Random(4000, 62);
        var replaced = Random(4000, 63);
        var blobRef = await SaveAsync(stored, old, request);
        var first = await web.SendAsync("GET", "/own/", blobRef, ("Range", "bytes=0-999"));
        await SaveAsync(stored, replaced, request);

        var rest = await web.SendAsync("GET", "/own/", blobRef,
            ("Range", "bytes=1000-"), ("If-Range", first.Headers.ETag!.ToString()));

        rest.StatusCode.Should().Be(HttpStatusCode.OK);
        (await rest.Content.ReadAsByteArrayAsync(Ct)).Should().Equal(replaced);
    }

    [Fact]
    public async Task ASmallPartOfALargeBlob_ReceivesThatPart_AndTheOtherAnswersNoContentAtAll() {
        await using var saving = await fixture.CreateHostAsync(StoreHost.Sql);
        var content = Random(32 * MiB, 64);
        var blobRef = await SaveAsync(saving, content);
        await using var traffic = new CountingForwarder(saving.ConnectionString);
        await using var stored = fixture.CreatePeer(saving, through: traffic);
        await using var web = await StartAsync(stored);
        const int offset = 16 * MiB - 100;

        async Task<(HttpResponseMessage Response, byte[] Body, long Received)> MeasureAsync(
            string method, params (string, string)[] headers) {
            var before = traffic.Received;
            var response = await web.SendAsync(method, "/_elarion/blobs/", blobRef, headers);
            var body = await response.Content.ReadAsByteArrayAsync(Ct);
            // Asked on a connection of its own, which is not counted.
            if (body.Length > 0) await ReadEndedAsync(saving);
            return (response, body, traffic.Received - before);
        }

        // The first request opens connections and loads the database's types.
        await MeasureAsync("GET", ("Range", "bytes=0-0"));
        var head = await MeasureAsync("HEAD");
        var unchanged = await MeasureAsync("GET", ("If-None-Match", $"\"{Sha256(content)}\""), ("Range", "bytes=0-"));
        var outside = await MeasureAsync("GET", ("Range", $"bytes={content.Length}-"));
        var part = await MeasureAsync("GET", ("Range", $"bytes={offset}-{offset + 999}"));

        part.Body.Should().Equal(content[offset..(offset + 1000)]);
        part.Received.Should().BeInRange(1000, 16 * 1024);
        head.Response.StatusCode.Should().Be(HttpStatusCode.OK);
        head.Response.Content.Headers.ContentLength.Should().Be(content.Length);
        unchanged.Response.StatusCode.Should().Be(HttpStatusCode.NotModified);
        outside.Response.StatusCode.Should().Be(HttpStatusCode.RequestedRangeNotSatisfiable);
        // The metadata row and nothing of the content.
        new[] { head.Received, unchanged.Received, outside.Received }.Should().OnlyContain(bytes => bytes < 16 * 1024);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("bytes=1000000-")]
    public async Task AClientThatLeaves_EndsTheReadOnTheServer(string? range) {
        await using var saving = await fixture.CreateHostAsync(StoreHost.Sql);
        var content = Random(64 * MiB, 65);
        var blobRef = await SaveAsync(saving, content);
        await using var traffic = new CountingForwarder(saving.ConnectionString);
        await using var stored = fixture.CreatePeer(saving, through: traffic);
        await using var web = await StartAsync(stored);
        (string, string)[] headers = range is null ? [] : [("Range", range)];

        using (var response = await web.SendAsync("GET", "/_elarion/blobs/", blobRef, headers)) {
            await using var body = await response.Content.ReadAsStreamAsync(Ct);
            await body.ReadExactlyAsync(new byte[4096], Ct);
            // The client takes no more, so the statement stays open behind it.
            (await RunningReadsAsync(saving)).Should().Be(1);
        }

        await ReadEndedAsync(saving);

        traffic.Received.Should().BeInRange(4096, content.Length / 2);
        // The connection went back to the pool in working order.
        var again = await web.SendAsync("GET", "/_elarion/blobs/", blobRef, ("Range", "bytes=-5"));
        (await again.Content.ReadAsByteArrayAsync(Ct)).Should().Equal(content[^5..]);
    }

    private static async Task ReadEndedAsync(StoreTestHost host) {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (await RunningReadsAsync(host) > 0) {
            DateTime.UtcNow.Should().BeBefore(deadline, "the read must end with the response");
            await Task.Delay(50, Ct);
        }
    }

    private static Task<long> RunningReadsAsync(StoreTestHost host) {
        return host.ScalarAsync<long>(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND state = 'active' " +
            "AND pid <> pg_backend_pid() AND query LIKE '%blob_contents%'");
    }

    private static BlobUploadRequest NewOwnedRequest() {
        return NewRequest("uploads", $"user-1/{Guid.NewGuid():N}/scan.pdf") with {
            OwnerId = "user-1",
            InitialState = BlobLifecycleState.Pending,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
        };
    }

    private static async Task<BlobRef> SaveAsync(StoreTestHost host, byte[] content, BlobUploadRequest? request = null) {
        await using var scope = host.CreateScope();
        return await scope.Get<IBlobStore>().SaveAsync(request ?? NewOwnedRequest(), new MemoryStream(content), Ct);
    }

    private static async Task<WebHost> StartAsync(StoreTestHost stored) {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddProblemDetails();
        // One scope of the store's host per request, disposed with the request as its own scope would be.
        builder.Services.AddScoped(_ => stored.CreateScope());
        builder.Services.AddScoped(services => services.GetRequiredService<StoreTestScope>().Get<IBlobStore>());
        builder.Services.AddScoped<ICurrentUser, Owner>();
        builder.Services.AddElarionBlobUploads();

        var app = builder.Build();
        app.MapElarionBlobDownloads();
        app.MapMethods("/own/{id}", ["GET", "HEAD"], async (string id, IBlobStore blobs, CancellationToken ct) => {
            var file = await blobs.ToStreamedFileAsync(new BlobRef { Value = id }, ct);
            return ElarionHttpResults.ToStreamedFileResult(
                file is null ? AppError.NotFound("No such document.") : file with { FileName = "scan.pdf" });
        });

        await app.StartAsync(Ct);
        var baseAddress = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new WebHost(app, new HttpClient { BaseAddress = new Uri(baseAddress) });
    }

    private sealed class WebHost(WebApplication app, HttpClient client) : IAsyncDisposable {
        public async Task<HttpResponseMessage> SendAsync(
            string method, string path, BlobRef blobRef, params (string Name, string Value)[] headers) {
            using var request = new HttpRequestMessage(new HttpMethod(method), path + Uri.EscapeDataString(blobRef.Value));
            foreach (var (name, value) in headers)
                request.Headers.TryAddWithoutValidation(name, value).Should().BeTrue();

            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        }

        public async ValueTask DisposeAsync() {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    private sealed class Owner : ICurrentUser {
        public string UserId => "user-1";

        public string? Email => null;

        public IReadOnlyList<string> Roles => [];

        public bool IsAuthenticated => true;

        public bool IsInRole(string role) {
            return false;
        }
    }
}
