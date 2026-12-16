using Elarion.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Elarion.AspNetCore;

/// <summary>
/// The request body limit of an endpoint (ADR-0215), from the handler's <see cref="RequestLimitsAttribute"/>. The
/// binder enforces it; a lower size limit of the host's on the same endpoint applies on top.
/// </summary>
/// <param name="MaxBytes">The largest accepted request body in bytes.</param>
public sealed record ElarionRequestLimitMetadata(long MaxBytes);

/// <summary>Enforces an endpoint's <see cref="ElarionRequestLimitMetadata"/> when the body is read.</summary>
internal static class ElarionRequestLimits {
    private static readonly object ExceededKey = new();

    /// <summary>Whether <paramref name="exception"/> says the body is over this limit or the server's own.</summary>
    public static bool IsTooLarge(BadHttpRequestException exception) {
        return exception.StatusCode == StatusCodes.Status413PayloadTooLarge;
    }

    /// <summary>
    /// Makes reading the request body fail once it is over the endpoint's declared limit: at once when its length says
    /// so, else when the bytes were counted. Does nothing for an endpoint without one.
    /// </summary>
    public static ElarionRequestLimitMetadata? Apply(HttpContext context) {
        var metadata = context.GetEndpoint()?.Metadata;
        if (metadata?.GetMetadata<ElarionRequestLimitMetadata>() is not { } limit)
            return null;

        // The server's limit is raised so the declared one can be reached, and never lowered: a server that stops
        // reading resets the connection, and the client would see that instead of the answer (ADR-0106). A limit the host
        // gave this endpoint is the host's decision and stays.
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false, MaxRequestBodySize: { } current } feature
            && current < limit.MaxBytes && metadata.GetMetadata<IRequestSizeLimitMetadata>() is null)
            feature.MaxRequestBodySize = limit.MaxBytes;

        context.Request.Body = new LimitedRequestBody(context.Request.Body, limit.MaxBytes, context.Request.ContentLength);
        return limit;
    }

    /// <summary>Reads the form within the endpoint's declared limit, above the default multipart limit if it is higher.</summary>
    public static Task<IFormCollection> ReadFormAsync(HttpContext context) {
        var request = context.Request;
        if (Apply(context) is not { } limit
            || context.GetEndpoint()?.Metadata.GetMetadata<IFormOptionsMetadata>()?.MultipartBodyLengthLimit is not null)
            return request.ReadFormAsync(context.RequestAborted);

        var options = context.RequestServices.GetService<IOptions<FormOptions>>()?.Value ?? new FormOptions();
        return options.MultipartBodyLengthLimit >= limit.MaxBytes
            ? request.ReadFormAsync(context.RequestAborted)
            : request.ReadFormAsync(new FormOptions {
                BufferBody = options.BufferBody,
                BufferBodyLengthLimit = options.BufferBodyLengthLimit,
                KeyLengthLimit = options.KeyLengthLimit,
                MemoryBufferThreshold = options.MemoryBufferThreshold,
                MultipartBodyLengthLimit = limit.MaxBytes,
                MultipartBoundaryLengthLimit = options.MultipartBoundaryLengthLimit,
                MultipartHeadersCountLimit = options.MultipartHeadersCountLimit,
                MultipartHeadersLengthLimit = options.MultipartHeadersLengthLimit,
                ValueCountLimit = options.ValueCountLimit,
                ValueLengthLimit = options.ValueLengthLimit
            }, context.RequestAborted);
    }

    /// <summary>Remembers that the form was too large, for the problem written after the admission check.</summary>
    public static void MarkExceeded(HttpContext context) {
        context.Items[ExceededKey] = true;
    }

    public static bool IsExceeded(HttpContext context) {
        return context.Items.ContainsKey(ExceededKey);
    }

    /// <summary>Writes the <c>413</c> problem with <see cref="ErrorCodes.RequestTooLarge"/> and the limit that applied.</summary>
    public static Task WriteTooLargeAsync(HttpContext context) {
        var maxBytes = context.GetEndpoint()?.Metadata.GetMetadata<ElarionRequestLimitMetadata>()?.MaxBytes;
        var serverLimit = context.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize;
        if (maxBytes is null || serverLimit < maxBytes) maxBytes = serverLimit ?? maxBytes;

        var extensions = new Dictionary<string, object?> {
            [HttpAppErrorMapper.CodeExtensionName] = ErrorCodes.RequestTooLarge
        };
        if (maxBytes is { } limit)
            extensions[HttpAppErrorMapper.DataExtensionName] = new RequestTooLargeData { MaxBytes = limit };

        return Results.Problem(
                maxBytes is null
                    ? "The request body is too large."
                    : $"The request body is larger than the {maxBytes} bytes this endpoint accepts.",
                statusCode: StatusCodes.Status413PayloadTooLarge, extensions: extensions)
            .ExecuteAsync(context);
    }

    /// <summary>The request body, failing as the server does once more than the limit was sent.</summary>
    private sealed class LimitedRequestBody(Stream body, long maxBytes, long? contentLength) : Stream {
        private long _read;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position {
            get => _read;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) {
            Check(contentLength ?? 0);
            return Count(body.Read(buffer, offset, count));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) {
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
            Check(contentLength ?? 0);
            return Count(await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));
        }

        private int Count(int read) {
            _read += read;
            Check(_read);
            return read;
        }

        private void Check(long length) {
            if (length > maxBytes)
                throw new BadHttpRequestException(
                    "The request body is larger than the handler's declared limit.", StatusCodes.Status413PayloadTooLarge);
        }

        public override void Flush() {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
