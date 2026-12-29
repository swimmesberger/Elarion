using Elarion.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Elarion.AspNetCore;

/// <summary>
/// How a request for a file is answered, decided from its headers and what the file states about itself, before any of its
/// content is opened (RFC 9110, sections 13 and 14).
/// </summary>
/// <remarks>
/// <para>
/// It does not use ASP.NET's file results, which decide the same for a stream that is already open: a content that is
/// opened by range must know the range first. They also serve the range when <c>If-Range</c> names a tag and the file has
/// none, which lets a client join parts of two versions, and refuse to read numbers past 64 bits.
/// </para>
/// <para>
/// Several ranges in one request are answered with the whole file, as RFC 9110 allows: a <c>multipart/byteranges</c>
/// answer opens the content once per range, which a client can multiply at will, and clients that ask for one fall back
/// to the whole file (ADR-0257).
/// </para>
/// </remarks>
internal readonly record struct FileRequestDecision {
    /// <summary>
    /// <c>200</c>, <c>206</c>, <c>304</c>, <c>412</c> or <c>416</c>. Only the first two send the file, and only to a
    /// request that is not a <c>HEAD</c>.
    /// </summary>
    public required int StatusCode { get; init; }

    /// <summary>The bytes to send with a <c>206</c>.</summary>
    public ByteRange Range { get; init; }

    /// <summary>Decides the answer.</summary>
    /// <param name="request">The request; conditions and ranges count for <c>GET</c> and <c>HEAD</c> only.</param>
    /// <param name="entityTag">The strong entity tag of the file, or <see langword="null"/>.</param>
    /// <param name="lastModified">When the file last changed, or <see langword="null"/>.</param>
    /// <param name="rangedLength">The size of a file that offers ranges; <see langword="null"/> for one that does not.</param>
    public static FileRequestDecision Decide(
        HttpRequest request,
        EntityTagHeaderValue? entityTag,
        DateTimeOffset? lastModified,
        long? rangedLength) {
        var isGet = HttpMethods.IsGet(request.Method);
        if (!isGet && !HttpMethods.IsHead(request.Method)) return Of(StatusCodes.Status200OK);

        var headers = request.GetTypedHeaders();
        // An HTTP date has whole seconds, so the file's time is compared as the client saw it.
        DateTimeOffset? modified = lastModified is { } time
            ? DateTimeOffset.FromUnixTimeSeconds(time.ToUnixTimeSeconds())
            : null;

        // The order is that of RFC 9110, section 13.2.2.
        if (headers.IfMatch is { Count: > 0 } ifMatch) {
            if (!Matches(ifMatch, entityTag, true)) return Of(StatusCodes.Status412PreconditionFailed);
        }
        else if (headers.IfUnmodifiedSince is { } unmodifiedSince && modified > unmodifiedSince) {
            return Of(StatusCodes.Status412PreconditionFailed);
        }

        if (headers.IfNoneMatch is { Count: > 0 } ifNoneMatch) {
            if (Matches(ifNoneMatch, entityTag, false)) return Of(StatusCodes.Status304NotModified);
        }
        else if (headers.IfModifiedSince is { } modifiedSince && modified <= modifiedSince) {
            return Of(StatusCodes.Status304NotModified);
        }

        // GET is the only method a range is defined for (section 14.2).
        if (!isGet || rangedLength is not { } length
            || !TryReadRange(request.Headers.Range, out var first, out var last)
            || !AllowsRange(request.Headers.IfRange, entityTag, modified))
            return Of(StatusCodes.Status200OK);

        return Settle(first, last, length);
    }

    private static FileRequestDecision Of(int statusCode) {
        return new FileRequestDecision { StatusCode = statusCode };
    }

    private static bool Matches(IList<EntityTagHeaderValue> tags, EntityTagHeaderValue? entityTag, bool strong) {
        foreach (var tag in tags)
            if (tag.Equals(EntityTagHeaderValue.Any) || (entityTag is not null && tag.Compare(entityTag, strong)))
                return true;

        return false;
    }

    // Section 13.1.5: the range counts only when the validator is exactly the file's. A validator that cannot be read, or
    // that the file has no counterpart for, does not match, so the client gets the whole file.
    private static bool AllowsRange(StringValues ifRange, EntityTagHeaderValue? entityTag, DateTimeOffset? modified) {
        if (StringValues.IsNullOrEmpty(ifRange)) return true;
        if (!RangeConditionHeaderValue.TryParse(ifRange.ToString(), out var condition)) return false;

        return condition.EntityTag is { } tag
            ? entityTag is not null && tag.Compare(entityTag, true)
            : modified is not null && condition.LastModified == modified;
    }

    // One byte range: `first` and `last` as in "first-last", `last` null for "first-", `first` null for the suffix
    // "-last". Anything else, several ranges included, is not read, and the header is ignored.
    private static bool TryReadRange(StringValues header, out long? first, out long? last) {
        first = last = null;
        if (header.Count != 1 || header[0] is not { } text) return false;

        var value = text.AsSpan().Trim();
        const string unit = "bytes=";
        if (!value.StartsWith(unit, StringComparison.OrdinalIgnoreCase)) return false;

        value = value[unit.Length..].Trim();
        var dash = value.IndexOf('-');
        if (dash < 0
            || !TryReadPosition(value[..dash], out first)
            || !TryReadPosition(value[(dash + 1)..], out last))
            return false;

        return first is null ? last is not null : last is null || first <= last;
    }

    // Digits only, or nothing. A number past 64 bits is read as the largest one: it is past the end of any file, and
    // section 14.1.2 asks that such numbers do not fail.
    private static bool TryReadPosition(ReadOnlySpan<char> digits, out long? position) {
        position = null;
        if (digits.IsEmpty) return true;

        var value = 0L;
        foreach (var digit in digits) {
            if (!char.IsAsciiDigit(digit)) return false;

            value = value > (long.MaxValue - 9) / 10 ? long.MaxValue : value * 10 + (digit - '0');
        }

        position = value;
        return true;
    }

    private static FileRequestDecision Settle(long? first, long? last, long length) {
        if (first is { } start) {
            if (start >= length) return Of(StatusCodes.Status416RangeNotSatisfiable);

            var end = Math.Min(last ?? long.MaxValue, length - 1);
            return Partial(start, end - start + 1);
        }

        var suffix = Math.Min(last!.Value, length);
        if (last == 0) return Of(StatusCodes.Status416RangeNotSatisfiable);

        // The last bytes of an empty file are a satisfiable range that no Content-Range can describe.
        return suffix == 0 ? Of(StatusCodes.Status200OK) : Partial(length - suffix, suffix);
    }

    private static FileRequestDecision Partial(long offset, long length) {
        return new FileRequestDecision {
            StatusCode = StatusCodes.Status206PartialContent,
            Range = new ByteRange { Offset = offset, Length = length }
        };
    }
}
