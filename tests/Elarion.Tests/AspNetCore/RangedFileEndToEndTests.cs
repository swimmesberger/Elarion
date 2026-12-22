using System.Net;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.AspNetCore;

/// <summary>
/// Range, conditional and <c>HEAD</c> requests for a file that opens the part it answers (spec 0096), over a real Kestrel
/// host and an endpoint the host maps itself. The file is the ten bytes <c>0123456789</c> with the entity tag
/// <c>v1</c>, last changed at 08:00:00.5 on 1 November 2026, and records every range it is asked to open.
/// </summary>
public sealed class RangedFileEndToEndTests {
    private const string Digits = "0123456789";
    private static readonly DateTimeOffset Changed = new(2026, 11, 1, 8, 0, 0, 500, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AGet_AnswersTheWholeFile_AndOffersRanges() {
        await using var host = await StartAsync();

        var response = await host.SendAsync("GET");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentLength.Should().Be(10);
        response.Content.Headers.ContentRange.Should().BeNull();
        response.Headers.AcceptRanges.Should().Equal("bytes");
        response.Headers.ETag!.ToString().Should().Be("\"v1\"");
        (await response.Content.ReadAsStringAsync(Ct)).Should().Be(Digits);
        host.Opened.Should().Equal(new ByteRange { Offset = 0, Length = 10 });
    }

    [Theory]
    [InlineData("bytes=0-0", 0, 1)]
    [InlineData("bytes=2-4", 2, 3)]
    [InlineData("bytes=9-9", 9, 1)]
    [InlineData("bytes=0-9", 0, 10)]
    [InlineData("bytes=4-", 4, 6)]
    [InlineData("bytes=0-", 0, 10)]
    [InlineData("bytes=-3", 7, 3)]
    [InlineData("bytes=-10", 0, 10)]
    [InlineData("bytes=-500", 0, 10)]
    [InlineData("bytes=5-500", 5, 5)]
    [InlineData("BYTES=2-4", 2, 3)]
    [InlineData("bytes=5-99999999999999999999999999", 5, 5)]
    [InlineData("bytes=-99999999999999999999999999", 0, 10)]
    [InlineData("bytes=0-9223372036854775807", 0, 10)]
    public async Task OneRange_IsAnsweredWith206_AndOnlyThatPartIsOpened(string range, int offset, int length) {
        await using var host = await StartAsync();

        var response = await host.SendAsync("GET", ("Range", range));

        response.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        response.Content.Headers.GetValues("Content-Range")
            .Should().Equal($"bytes {offset}-{offset + length - 1}/10");
        response.Content.Headers.ContentLength.Should().Be(length);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/plain");
        response.Headers.AcceptRanges.Should().Equal("bytes");
        response.Headers.ETag!.ToString().Should().Be("\"v1\"");
        (await response.Content.ReadAsStringAsync(Ct)).Should().Be(Digits.Substring(offset, length));
        host.Opened.Should().Equal(new ByteRange { Offset = offset, Length = length });
    }

    [Theory]
    [InlineData("bytes=10-")]
    [InlineData("bytes=10-20")]
    [InlineData("bytes=-0")]
    [InlineData("bytes=99999999999999999999999999-")]
    [InlineData("bytes=9223372036854775807-9223372036854775807")]
    public async Task ARangeOutsideTheFile_IsAnsweredWith416_AndNothingIsOpened(string range) {
        await using var host = await StartAsync();

        var response = await host.SendAsync("GET", ("Range", range));

        response.StatusCode.Should().Be(HttpStatusCode.RequestedRangeNotSatisfiable);
        response.Content.Headers.GetValues("Content-Range").Should().Equal("bytes */10");
        response.Content.Headers.ContentLength.Should().Be(0);
        response.Content.Headers.ContentDisposition.Should().BeNull();
        response.Headers.CacheControl.Should().BeNull();
        host.Opened.Should().BeEmpty();
    }

    [Theory]
    [InlineData("bytes=0-1,3-4")]
    [InlineData("bytes=0-1, 8-")]
    [InlineData("bytes=4-2")]
    [InlineData("bytes=-")]
    [InlineData("bytes=")]
    [InlineData("bytes=a-b")]
    [InlineData("bytes=1")]
    [InlineData("bytes=--1")]
    [InlineData("bytes=+1-2")]
    [InlineData("bytes 0-1")]
    [InlineData("items=0-1")]
    [InlineData("0-1")]
    public async Task ARangeThatIsNotOneByteRange_IsIgnored(string range) {
        await using var host = await StartAsync();

        var response = await host.SendAsync("GET", ("Range", range));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentRange.Should().BeNull();
        response.Content.Headers.ContentLength.Should().Be(10);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Be(Digits);
    }

    [Theory]
    [InlineData("\"v1\"", true)]
    [InlineData("\"v2\"", false)]
    [InlineData("W/\"v1\"", false)]
    [InlineData("Sun, 01 Nov 2026 08:00:00 GMT", true)]
    [InlineData("Sun, 01 Nov 2026 08:00:01 GMT", false)]
    [InlineData("Sun, 01 Nov 2026 07:59:59 GMT", false)]
    [InlineData("v1", false)]
    [InlineData("*", false)]
    public async Task IfRange_AllowsTheRange_OnlyForExactlyThisVersion(string ifRange, bool allowed) {
        await using var host = await StartAsync();

        var response = await host.SendAsync("GET", ("Range", "bytes=2-4"), ("If-Range", ifRange));

        response.StatusCode.Should().Be(allowed ? HttpStatusCode.PartialContent : HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Be(allowed ? "234" : Digits);
    }

    [Theory]
    [InlineData("\"v1\"")]
    [InlineData("Sun, 01 Nov 2026 08:00:00 GMT")]
    public async Task IfRange_ForAFileThatStatesNoVersion_AnswersTheWholeFile(string ifRange) {
        // The client holds a part of some version and asks whether it is still this one: nobody knows, so not a part.
        await using var host = await StartAsync(file => file with { EntityTag = null, LastModified = null });

        var checkedRange = await host.SendAsync("GET", ("Range", "bytes=2-4"), ("If-Range", ifRange));
        var plainRange = await host.SendAsync("GET", ("Range", "bytes=2-4"));

        checkedRange.StatusCode.Should().Be(HttpStatusCode.OK);
        plainRange.StatusCode.Should().Be(HttpStatusCode.PartialContent);
    }

    [Fact]
    public async Task IfRange_DoesNotTurnAnUnsatisfiableRangeOfAnotherVersionInto416() {
        await using var host = await StartAsync();

        var response = await host.SendAsync("GET", ("Range", "bytes=500-"), ("If-Range", "\"longer\""));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Be(Digits);
    }

    // The order of RFC 9110, section 13.2.2: a precondition decides before the range is looked at.
    [Theory]
    [InlineData("If-None-Match", "\"v1\"", 304)]
    [InlineData("If-None-Match", "W/\"v1\"", 304)]
    [InlineData("If-None-Match", "\"v0\", \"v1\"", 304)]
    [InlineData("If-None-Match", "*", 304)]
    [InlineData("If-None-Match", "\"v0\"", 206)]
    [InlineData("If-Modified-Since", "Sun, 01 Nov 2026 08:00:00 GMT", 304)]
    [InlineData("If-Modified-Since", "Sun, 01 Nov 2026 07:59:59 GMT", 206)]
    [InlineData("If-Match", "\"v1\"", 206)]
    [InlineData("If-Match", "*", 206)]
    [InlineData("If-Match", "\"v0\"", 412)]
    [InlineData("If-Match", "W/\"v1\"", 412)]
    [InlineData("If-Unmodified-Since", "Sun, 01 Nov 2026 08:00:00 GMT", 206)]
    [InlineData("If-Unmodified-Since", "Sun, 01 Nov 2026 07:59:59 GMT", 412)]
    public async Task APrecondition_DecidesBeforeTheRange(string header, string value, int status) {
        await using var host = await StartAsync();

        var response = await host.SendAsync("GET", (header, value), ("Range", "bytes=2-4"));

        ((int)response.StatusCode).Should().Be(status);
        response.Headers.ETag!.ToString().Should().Be("\"v1\"");
        host.Opened.Should().HaveCount(status == 206 ? 1 : 0);
        response.Content.Headers.Contains("Content-Range").Should().Be(status == 206);
        if (status == 304) response.Headers.CacheControl!.NoCache.Should().BeTrue();
    }

    [Fact]
    public async Task ATagCondition_OutranksTheTimeCondition() {
        await using var host = await StartAsync();

        var changed = await host.SendAsync("GET",
            ("If-None-Match", "\"v0\""), ("If-Modified-Since", "Sun, 01 Nov 2026 08:00:00 GMT"));
        var matching = await host.SendAsync("GET",
            ("If-Match", "\"v1\""), ("If-Unmodified-Since", "Sun, 01 Nov 2026 07:59:59 GMT"));

        changed.StatusCode.Should().Be(HttpStatusCode.OK);
        matching.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("bytes=2-4")]
    [InlineData("bytes=500-")]
    public async Task AHead_AnswersTheHeadersOfTheGet_AndOpensNothing(string? range) {
        await using var host = await StartAsync();
        (string, string)[] headers = range is null ? [] : [("Range", range)];

        var get = await host.SendAsync("GET");
        host.Opened.Clear();
        var head = await host.SendAsync("HEAD", headers);

        head.StatusCode.Should().Be(HttpStatusCode.OK);
        HeadersOf(head).Should().BeEquivalentTo(HeadersOf(get));
        (await head.Content.ReadAsByteArrayAsync(Ct)).Should().BeEmpty();
        host.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task AHead_WithAMatchingTag_AnswersWith304() {
        await using var host = await StartAsync();

        var response = await host.SendAsync("HEAD", ("If-None-Match", "\"v1\""));

        response.StatusCode.Should().Be(HttpStatusCode.NotModified);
        host.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task AnotherMethod_AnswersTheWholeFile() {
        // A query sent as POST may answer with a file; conditions and ranges are defined for GET.
        await using var host = await StartAsync();

        var response = await host.SendAsync("POST", ("Range", "bytes=2-4"), ("If-None-Match", "\"v1\""));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Be(Digits);
    }

    [Theory]
    [InlineData(null, 200)]
    [InlineData("bytes=0-", 416)]
    [InlineData("bytes=0-0", 416)]
    [InlineData("bytes=-5", 200)]
    [InlineData("bytes=-0", 416)]
    public async Task AnEmptyFile_IsAnsweredWithoutOpeningIt(string? range, int status) {
        await using var host = await StartAsync(content: "");
        (string, string)[] headers = range is null ? [] : [("Range", range)];

        var response = await host.SendAsync("GET", headers);

        ((int)response.StatusCode).Should().Be(status);
        response.Content.Headers.ContentLength.Should().Be(0);
        if (status == 416) response.Content.Headers.GetValues("Content-Range").Should().Equal("bytes */0");
        host.Opened.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("bytes=2-4")]
    public async Task ARefusedOpen_IsAnOrdinaryFailure_WithoutTheHeadersOfTheFile(string? range) {
        await using var host = await StartAsync(open: (_, _) =>
            ValueTask.FromResult<Result<ElarionStreamedFile>>(AppError.NotFound("Gone.", "files.gone")));
        (string, string)[] headers = range is null ? [] : [("Range", range)];

        var response = await host.SendAsync("GET", headers);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("files.gone");
        response.Headers.ETag.Should().BeNull();
        response.Headers.AcceptRanges.Should().BeEmpty();
        response.Headers.CacheControl.Should().BeNull();
        response.Content.Headers.Contains("Content-Range").Should().BeFalse();
        response.Content.Headers.ContentDisposition.Should().BeNull();
        response.Content.Headers.LastModified.Should().BeNull();
    }

    [Fact]
    public async Task APartWrittenByAWriter_IsServed_AndEveryOpenedPartIsDisposed() {
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await StartAsync(open: (range, _) => {
            var part = Digits.Substring((int)range.Offset, (int)range.Length);
            var file = range.Offset == 0
                ? ElarionStreamedFile.FromStream(new MemoryStream("012"u8.ToArray()), "x/ignored", new Probe(disposed))
                : ElarionStreamedFile.FromWriter(
                    (body, ct) => body.WriteAsync(System.Text.Encoding.ASCII.GetBytes(part), ct).AsTask(), "x/ignored");
            return ValueTask.FromResult<Result<ElarionStreamedFile>>(file);
        });

        var written = await host.SendAsync("GET", ("Range", "bytes=4-6"));
        var streamed = await host.SendAsync("GET", ("Range", "bytes=0-2"));

        (await written.Content.ReadAsStringAsync(Ct)).Should().Be("456");
        // Name, type and headers are the file's, not the part's.
        written.Content.Headers.ContentType!.MediaType.Should().Be("text/plain");
        (await streamed.Content.ReadAsStringAsync(Ct)).Should().Be("012");
        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Theory]
    [InlineData("01")]
    [InlineData("0123")]
    public async Task APartOfTheWrongLength_BreaksTheResponse(string part) {
        await using var host = await StartAsync(open: (_, _) => ValueTask.FromResult<Result<ElarionStreamedFile>>(
            ElarionStreamedFile.FromStream(new MemoryStream(System.Text.Encoding.ASCII.GetBytes(part)), "text/plain")));

        // Before the first byte is on its way it is a 500, after it a broken connection: never three plausible bytes.
        var send = async () => {
            var response = await host.SendAsync("GET", ("Range", "bytes=0-2"));
            response.EnsureSuccessStatusCode();
            await response.Content.ReadAsByteArrayAsync(Ct);
        };

        await send.Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task ADeferredFile_MayAnswerARangedFile() {
        await using var host = await StartAsync(wrap: file => ElarionStreamedFile.Deferred(
            _ => ValueTask.FromResult<Result<ElarionStreamedFile>>(file)));

        var response = await host.SendAsync("GET", ("Range", "bytes=-2"));

        response.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Be("89");
    }

    [Fact]
    public async Task OpenRangeAsync_RefusesWhatIsNotAPartOfARangedFile() {
        var ranged = ElarionStreamedFile.FromRanges(
            (_, _) => ValueTask.FromResult<Result<ElarionStreamedFile>>(
                ElarionStreamedFile.Deferred(_ => throw new InvalidOperationException("never opened"))),
            "text/plain", 10);
        var plain = ElarionStreamedFile.FromStream(new MemoryStream(), "text/plain");

        var past = async () => await ranged.OpenRangeAsync(new ByteRange { Offset = 5, Length = 6 }, Ct);
        var overflow = async () => await ranged.OpenRangeAsync(new ByteRange { Offset = 5, Length = long.MaxValue }, Ct);
        var nested = async () => await ranged.OpenRangeAsync(new ByteRange { Offset = 5, Length = 5 }, Ct);
        var notRanged = async () => await plain.OpenRangeAsync(new ByteRange { Offset = 0, Length = 0 }, Ct);
        var anotherLength = () => ranged with { Length = 11 };

        await past.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await overflow.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await nested.Should().ThrowAsync<InvalidOperationException>().WithMessage("*deferred or ranged*");
        await notRanged.Should().ThrowAsync<InvalidOperationException>().WithMessage("*FromRanges*");
        anotherLength.Should().Throw<InvalidOperationException>();
        (ranged with { FileName = "a.txt" }).Length.Should().Be(10);
        ranged.IsRanged.Should().BeTrue();
        plain.IsRanged.Should().BeFalse();
    }

    [Fact]
    public async Task WriteToAsync_WritesTheWholeOfARangedFile_OrFailsWhenItIsRefused() {
        var file = ElarionStreamedFile.FromRanges(
            (range, _) => ValueTask.FromResult<Result<ElarionStreamedFile>>(ElarionStreamedFile.FromStream(
                new MemoryStream("0123456789"u8.ToArray(), (int)range.Offset, (int)range.Length), "text/plain")),
            "text/plain", 10);
        var refused = ElarionStreamedFile.FromRanges(
            (_, _) => ValueTask.FromResult<Result<ElarionStreamedFile>>(AppError.NotFound("Gone.")), "text/plain", 10);
        using var destination = new MemoryStream();

        await file.WriteToAsync(destination, Ct);
        var write = () => refused.WriteToAsync(Stream.Null, Ct);

        destination.ToArray().Should().Equal("0123456789"u8.ToArray());
        await write.Should().ThrowAsync<IOException>().WithMessage("*Gone.*");
    }

    private static Dictionary<string, string> HeadersOf(HttpResponseMessage response) {
        return response.Headers.Concat(response.Content.Headers)
            .Where(static header => header.Key != "Date")
            .ToDictionary(static header => header.Key, static header => string.Join(", ", header.Value));
    }

    private static async Task<TestHost> StartAsync(
        Func<ElarionStreamedFile, ElarionStreamedFile>? wrap = null,
        Func<ByteRange, CancellationToken, ValueTask<Result<ElarionStreamedFile>>>? open = null,
        string content = Digits) {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddProblemDetails();
        var opened = new List<ByteRange>();
        var bytes = System.Text.Encoding.ASCII.GetBytes(content);

        var app = builder.Build();
        app.MapMethods("/file", ["GET", "HEAD", "POST"], () => {
            var file = ElarionStreamedFile.FromRanges(async (range, ct) => {
                await Task.Yield();
                opened.Add(range);
                if (open is not null) return await open(range, ct);

                return ElarionStreamedFile.FromStream(
                    new MemoryStream(bytes, (int)range.Offset, (int)range.Length, false), "x/ignored");
            }, "text/plain", bytes.Length) with {
                FileName = "digits.txt",
                EntityTag = "v1",
                LastModified = Changed,
                CacheControl = "no-cache"
            };
            return ElarionHttpResults.ToStreamedFileResult(wrap is null ? file : wrap(file));
        });

        await app.StartAsync(Ct);
        var baseAddress = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new TestHost(app, new HttpClient { BaseAddress = new Uri(baseAddress) }, opened);
    }

    private sealed class Probe(TaskCompletionSource disposed) : IAsyncDisposable {
        public ValueTask DisposeAsync() {
            disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TestHost(WebApplication app, HttpClient client, List<ByteRange> opened) : IAsyncDisposable {
        public List<ByteRange> Opened => opened;

        public async Task<HttpResponseMessage> SendAsync(string method, params (string Name, string Value)[] headers) {
            using var request = new HttpRequestMessage(new HttpMethod(method), "/file");
            foreach (var (name, value) in headers)
                request.Headers.TryAddWithoutValidation(name, value).Should().BeTrue();

            return await client.SendAsync(request, Ct);
        }

        public async ValueTask DisposeAsync() {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
