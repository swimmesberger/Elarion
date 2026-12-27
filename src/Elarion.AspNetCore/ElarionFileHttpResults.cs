using Elarion.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Elarion.AspNetCore;

/// <summary>What every file response of the framework carries, whatever produced its bytes.</summary>
internal static class ElarionFileResponseHeaders {
    /// <summary>
    /// <c>X-Content-Type-Options: nosniff</c>: a file is often somebody's upload served from the application's own
    /// origin, so the browser must take its declared content type and never sniff the bytes into one it renders.
    /// </summary>
    public static void ForbidSniffing(HttpResponse response) {
        response.Headers.XContentTypeOptions = "nosniff";
    }

    /// <summary>The file's own <c>Cache-Control</c>; without one the response keeps what it has.</summary>
    public static void StateCaching(HttpResponse response, string? cacheControl) {
        if (cacheControl is not null) response.Headers.CacheControl = cacheControl;
    }
}

/// <summary>An <see cref="ElarionFile"/> response: the ASP.NET bytes result, with the framework's file headers.</summary>
internal sealed class ElarionFileHttpResult(IResult inner, string? cacheControl) : IResult {
    /// <summary>The ASP.NET result that writes the bytes.</summary>
    public IResult Inner => inner;

    public Task ExecuteAsync(HttpContext httpContext) {
        ArgumentNullException.ThrowIfNull(httpContext);
        ElarionFileResponseHeaders.ForbidSniffing(httpContext.Response);
        ElarionFileResponseHeaders.StateCaching(httpContext.Response, cacheControl);
        return inner.ExecuteAsync(httpContext);
    }
}

/// <summary>
/// An <see cref="ElarionStreamedFile"/> response: the file's headers, the answer its request asks for
/// (<see cref="FileRequestDecision"/>: the whole file, one range of it, or no content), and the content. The file's
/// lifetime is tied to the response, and the connection is aborted when the content fails mid-stream. A deferred file is
/// opened first, and a ranged file's content once the answer is decided; a refusal of either is sent as the ordinary
/// problem response.
/// </summary>
internal sealed class ElarionStreamedFileHttpResult(ElarionStreamedFile file) : IResult {
    /// <summary>The largest run of synchronous writes a writer's body holds before the next asynchronous write.</summary>
    internal const int SynchronousWriteLimit = 1024 * 1024;

    private const int CopyBufferSize = 64 * 1024;

    public ElarionStreamedFile File => file;

    public async Task ExecuteAsync(HttpContext httpContext) {
        ArgumentNullException.ThrowIfNull(httpContext);
        httpContext.Response.RegisterForDisposeAsync(file);
        try {
            if (!file.IsDeferred) {
                await ServeAsync(httpContext, file).ConfigureAwait(false);
                return;
            }

            var opened = await file.OpenAsync(httpContext.RequestAborted).ConfigureAwait(false);
            if (!opened.IsSuccess) {
                // Nothing is written yet, so the refusal is an ordinary failure: its status, ProblemDetails and error code.
                await ElarionHttpResults.ToProblem(opened.Error).ExecuteAsync(httpContext).ConfigureAwait(false);
                return;
            }

            httpContext.Response.RegisterForDisposeAsync(opened.Value);
            await ServeAsync(httpContext, opened.Value).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested) {
            // The client went away: a normal end of a download, not a failure.
        }
    }

    private static async Task ServeAsync(HttpContext httpContext, ElarionStreamedFile file) {
        var response = httpContext.Response;
        ElarionFileResponseHeaders.ForbidSniffing(response);

        var seekable = file.Content is { CanSeek: true } stream ? stream : null;
        var length = file.Length;
        if (seekable is not null) {
            // A seekable stream states its own length, counted from where it stands; a stated length must agree with it.
            var rest = seekable.Length - seekable.Position;
            if (length is { } stated && stated != rest)
                throw new InvalidOperationException(
                    $"The streamed file {file.FileName} states a length of {stated} bytes, but its content holds {rest}.");

            length = rest;
        }

        var entityTag = file.EntityTag is { } tag ? new EntityTagHeaderValue($"\"{tag}\"") : null;
        // Every request opens a seekable stream anew, so its author must say that the bytes are the same as last time
        // before a client may join two answers. The author of a ranged file says so by offering it.
        var statesVersion = entityTag is not null || file.LastModified is not null;
        var offersRanges = file.IsRanged || (seekable is not null && statesVersion);
        var decision = FileRequestDecision.Decide(
            httpContext.Request, entityTag, file.LastModified, offersRanges ? length : null);

        if (decision.StatusCode is not (StatusCodes.Status200OK or StatusCodes.Status206PartialContent)) {
            StateWithoutContent(response, file, entityTag, decision.StatusCode, length);
            return;
        }

        var range = decision.StatusCode == StatusCodes.Status206PartialContent
            ? decision.Range
            : new ByteRange { Offset = 0, Length = length ?? 0 };
        var sendsContent = !HttpMethods.IsHead(httpContext.Request.Method);

        // Opened before any header of the file is set, so a refusal is an ordinary failure without them.
        var content = file;
        if (file.IsRanged && sendsContent && range.Length > 0) {
            var opened = await file.OpenRangeAsync(range, httpContext.RequestAborted).ConfigureAwait(false);
            if (!opened.IsSuccess) {
                await ElarionHttpResults.ToProblem(opened.Error).ExecuteAsync(httpContext).ConfigureAwait(false);
                return;
            }

            content = opened.Value;
            response.RegisterForDisposeAsync(content);
        }

        StateContent(response, file, entityTag, decision, length, offersRanges);
        if (!sendsContent || (length is not null && range.Length == 0)) return;

        try {
            if (seekable is null) {
                await WriteAsync(content, response.Body, length is null ? null : range.Length, httpContext.RequestAborted)
                    .ConfigureAwait(false);
                return;
            }

            if (range.Offset > 0) seekable.Seek(range.Offset, SeekOrigin.Current);
            await StreamCopyOperation
                .CopyToAsync(seekable, response.Body, range.Length, CopyBufferSize, httpContext.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (response.HasStarted && !httpContext.RequestAborted.IsCancellationRequested) {
            // The status and part of the file are sent; completing the response would present a truncated file as a
            // complete one. Aborting makes the failure visible to the client.
            httpContext.RequestServices.GetService<ILoggerFactory>()
                ?.CreateLogger(typeof(ElarionStreamedFileHttpResult))
                .LogError(exception, "The streamed file {FileName} failed after its first byte; the connection is aborted.",
                    file.FileName);
            httpContext.Abort();
        }
    }

    // A 304 repeats what a cache needs to go on using what it has (RFC 9110, section 15.4.5). A 412 or 416 says which
    // version the server holds, and is not cached under the file's own rules.
    private static void StateWithoutContent(
        HttpResponse response,
        ElarionStreamedFile file,
        EntityTagHeaderValue? entityTag,
        int statusCode,
        long? length) {
        response.StatusCode = statusCode;
        StateVersion(response, file, entityTag);
        if (statusCode == StatusCodes.Status304NotModified) {
            ElarionFileResponseHeaders.StateCaching(response, file.CacheControl);
            return;
        }

        response.ContentLength = 0;
        if (statusCode != StatusCodes.Status416RangeNotSatisfiable) return;

        response.Headers.AcceptRanges = "bytes";
        response.Headers.ContentRange = new ContentRangeHeaderValue(length!.Value).ToString();
    }

    private static void StateContent(
        HttpResponse response,
        ElarionStreamedFile file,
        EntityTagHeaderValue? entityTag,
        FileRequestDecision decision,
        long? length,
        bool offersRanges) {
        var headers = response.Headers;
        StateVersion(response, file, entityTag);
        ElarionFileResponseHeaders.StateCaching(response, file.CacheControl);
        response.ContentType = file.ContentType;
        var disposition = new ContentDispositionHeaderValue(
            file.Disposition == FileDisposition.Inline ? "inline" : "attachment");
        // SetHttpFileName sends the name as UTF-8 (filename*) with a sanitized ASCII fallback (filename).
        if (file.FileName is { Length: > 0 } fileName) disposition.SetHttpFileName(fileName);
        headers.ContentDisposition = disposition.ToString();
        if (offersRanges) headers.AcceptRanges = "bytes";

        if (decision.StatusCode != StatusCodes.Status206PartialContent) {
            response.ContentLength = length;
            return;
        }

        var range = decision.Range;
        response.StatusCode = StatusCodes.Status206PartialContent;
        response.ContentLength = range.Length;
        headers.ContentRange = new ContentRangeHeaderValue(
            range.Offset, range.Offset + range.Length - 1, length!.Value).ToString();
    }

    private static void StateVersion(HttpResponse response, ElarionStreamedFile file, EntityTagHeaderValue? entityTag) {
        if (entityTag is not null) response.Headers.ETag = entityTag.ToString();
        if (file.LastModified is { } lastModified) response.Headers.LastModified = HeaderUtilities.FormatDate(lastModified);
    }

    // A forward-only stream or a writer. A known length is checked against the bytes written.
    private static async Task WriteAsync(
        ElarionStreamedFile file,
        Stream body,
        long? length,
        CancellationToken cancellationToken) {
        LengthCheckingStream? counted = null;
        if (length is { } expected) body = counted = new LengthCheckingStream(body, expected);

        if (file.Content is { } content) {
            // Copied asynchronously, so it needs no tolerance for synchronous writes.
            await content.CopyToAsync(body, cancellationToken).ConfigureAwait(false);
        }
        else {
            var tolerant = new SynchronousWriteBufferingStream(body, SynchronousWriteLimit);
            await file.WriteToAsync(tolerant, cancellationToken).ConfigureAwait(false);
            await tolerant.FlushPendingAsync(cancellationToken).ConfigureAwait(false);
        }

        counted?.EnsureComplete();
    }
}

/// <summary>
/// The response body of a streamed file whose length, or whose part's length, is stated: counts what is
/// written and fails as soon as the content writes past the stated length, or, at the end, when it wrote fewer bytes.
/// Either failure comes after the first byte, so the response aborts instead of sending a file of the wrong size.
/// </summary>
internal sealed class LengthCheckingStream(Stream inner, long length) : Stream {
    private long _written;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();

    public override long Position {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count) {
        ValidateBufferArguments(buffer, offset, count);
        Count(count);
        inner.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer) {
        Count(buffer.Length);
        inner.Write(buffer);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) {
        ValidateBufferArguments(buffer, offset, count);
        return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) {
        Count(buffer.Length);
        return inner.WriteAsync(buffer, cancellationToken);
    }

    public override void Flush() {
        inner.Flush();
    }

    public override Task FlushAsync(CancellationToken cancellationToken) {
        return inner.FlushAsync(cancellationToken);
    }

    /// <summary>Fails when the content wrote fewer bytes than it stated.</summary>
    public void EnsureComplete() {
        if (_written != length)
            throw new InvalidOperationException(
                $"The streamed file stated a length of {length} bytes but its content wrote {_written}.");
    }

    private void Count(int count) {
        if (_written + count > length)
            throw new InvalidOperationException(
                $"The streamed file stated a length of {length} bytes but its content writes more.");

        _written += count;
    }

    public override int Read(byte[] buffer, int offset, int count) {
        throw new NotSupportedException();
    }

    public override long Seek(long offset, SeekOrigin origin) {
        throw new NotSupportedException();
    }

    public override void SetLength(long value) {
        throw new NotSupportedException();
    }

    // The response body belongs to the server.
    protected override void Dispose(bool disposing) {
    }

    public override ValueTask DisposeAsync() {
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// The response body a streamed file's writer receives. A server body refuses synchronous writes (Kestrel's
/// <c>AllowSynchronousIO</c> is off), but some writers make a few while disposing — an entry stream of
/// <see cref="System.IO.Compression.ZipArchive"/> flushes its compressed trailer and data descriptor through the
/// synchronous <c>Dispose</c> even when opened with <c>OpenAsync</c>. Those bytes are held here and sent with the next
/// asynchronous write or flush, so the writer needs no <c>AllowSynchronousIO</c> for the whole response. The hold is
/// bounded: a writer that writes everything synchronously fails at <c>limit</c> bytes instead of buffering the file.
/// </summary>
internal sealed class SynchronousWriteBufferingStream(Stream inner, int limit) : Stream {
    private byte[] _pending = [];
    private int _pendingCount;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();

    public override long Position {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count) {
        ValidateBufferArguments(buffer, offset, count);
        Write(buffer.AsSpan(offset, count));
    }

    public override void Write(ReadOnlySpan<byte> buffer) {
        if (buffer.IsEmpty) return;

        var required = _pendingCount + buffer.Length;
        if (required > limit)
            throw new InvalidOperationException(
                $"The file writer wrote more than {limit} bytes synchronously; the response body accepts only asynchronous " +
                "writes. Use WriteAsync (and the async APIs of the library that writes, such as ZipArchive.CreateAsync and " +
                "ZipArchiveEntry.OpenAsync).");

        if (required > _pending.Length)
            Array.Resize(ref _pending, Math.Min(limit, Math.Max(required, Math.Max(256, _pending.Length * 2))));

        buffer.CopyTo(_pending.AsSpan(_pendingCount));
        _pendingCount = required;
    }

    public override void WriteByte(byte value) {
        Write([value]);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) {
        ValidateBufferArguments(buffer, offset, count);
        return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) {
        await FlushPendingAsync(cancellationToken).ConfigureAwait(false);
        await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    // Held bytes go out with the next asynchronous write or flush; a synchronous flush cannot send them.
    public override void Flush() {
    }

    public override async Task FlushAsync(CancellationToken cancellationToken) {
        await FlushPendingAsync(cancellationToken).ConfigureAwait(false);
        await inner.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends the bytes held from synchronous writes.</summary>
    public async Task FlushPendingAsync(CancellationToken cancellationToken) {
        if (_pendingCount == 0) return;

        var count = _pendingCount;
        _pendingCount = 0;
        await inner.WriteAsync(_pending.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
    }

    public override int Read(byte[] buffer, int offset, int count) {
        throw new NotSupportedException();
    }

    public override long Seek(long offset, SeekOrigin origin) {
        throw new NotSupportedException();
    }

    public override void SetLength(long value) {
        throw new NotSupportedException();
    }

    // The response body belongs to the server: disposing the writer's view of it (a writer's leaveOpen: false) only
    // keeps the held bytes for the final flush.
    protected override void Dispose(bool disposing) {
    }

    public override ValueTask DisposeAsync() {
        return ValueTask.CompletedTask;
    }
}
