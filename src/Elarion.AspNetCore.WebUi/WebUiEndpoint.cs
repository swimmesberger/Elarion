using Elarion.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Elarion.AspNetCore.WebUi;

/// <summary>Answers every request no other endpoint matched: with a file, with the start page, or with <c>404</c>.</summary>
/// <remarks>
/// The start page is for a person who opens an address, and only such a request names <c>text/html</c> in <c>Accept</c>.
/// What a page loads (a script, a style sheet, an image, a <c>fetch</c>) never does, so a missing one is <c>404</c>
/// whatever its path looks like, and a route with a dot in it still works.
/// </remarks>
internal sealed class WebUiEndpoint(
    IWebUiFiles files,
    IReadOnlyList<string> assetPaths,
    IReadOnlyList<string> apiPaths,
    string? contentSecurityPolicy) {
    /// <summary>The route parameter that holds the path below the prefix the web UI is mapped at.</summary>
    public const string PathParameter = "path";

    internal const string MissingText =
        "This application was built without its web UI. Build the web application into the folder that "
        + "ElarionWebUiDirectory names in the host's project file, then build the host again. While you work on the web "
        + "application, open its dev server instead.";

    private const string Index = "index.html";

    // Kestrel starts to wait for the client at this size too, so a slow client holds no more than this of a file.
    private const int FlushSize = 64 * 1024;

    public Task InvokeAsync(HttpContext context) {
        var path = context.Request.RouteValues[PathParameter] as string ?? "";
        var isRead = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method);

        var isFolder = path.Length == 0 || path.EndsWith('/');
        if (files.Find(isFolder ? path + Index : path) is { } file) {
            if (isRead) return SendAsync(context, file, false);

            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            context.Response.Headers.Allow = "GET, HEAD";
            return Task.CompletedTask;
        }

        if (isRead && (path.Length == 0 || IsApplicationRoute(context.Request, path))) {
            if (files.Find(Index) is { } start) return SendAsync(context, start, true);

            context.Response.StatusCode = StatusCodes.Status404NotFound;
            context.Response.Headers.CacheControl = "no-store";
            return context.Response.WriteAsync(MissingText, context.RequestAborted);
        }

        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return Task.CompletedTask;
    }

    private bool IsApplicationRoute(HttpRequest request, string path) {
        foreach (var asset in assetPaths)
            if (IsBelow(path, asset, StringComparison.Ordinal))
                return false;

        // Routing ignores the case, so an address in another case would have reached the endpoint too.
        foreach (var api in apiPaths)
            if (path.Equals(api, StringComparison.OrdinalIgnoreCase) || IsBelow(path, api, StringComparison.OrdinalIgnoreCase))
                return false;

        foreach (var accepted in request.GetTypedHeaders().Accept)
            if (accepted.MediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase) && accepted.Quality is not 0)
                return true;

        return false;
    }

    /// <summary>Whether <paramref name="path"/> lies in <paramref name="folder"/>; neither starts with a slash.</summary>
    internal static bool IsBelow(string path, string folder, StringComparison comparison) {
        return path.Length > folder.Length && path[folder.Length] == '/' && path.StartsWith(folder, comparison);
    }

    private async Task SendAsync(HttpContext context, WebUiFile file, bool chosenByAccept) {
        var response = context.Response;
        var form = Choose(file.Forms, context.Request.Headers.AcceptEncoding);
        var decision = FileRequestDecision.Decide(context.Request, form.EntityTag, null, form.Length);

        ElarionFileResponseHeaders.ForbidSniffing(response);
        // On every status: a browser that keeps its unchanged page takes the current policy from the 304.
        if (contentSecurityPolicy is not null && file.ContentType.StartsWith("text/html", StringComparison.Ordinal)
                                              && StringValues.IsNullOrEmpty(response.Headers.ContentSecurityPolicy))
            response.Headers.ContentSecurityPolicy = contentSecurityPolicy;
        response.StatusCode = decision.StatusCode;
        response.Headers.ETag = form.EntityTag.ToString();
        var varies = file.Forms.Count > 1;
        if (varies || chosenByAccept)
            response.Headers.Vary = !chosenByAccept ? "Accept-Encoding" : varies ? "Accept, Accept-Encoding" : "Accept";

        // A 412 and a 416 say which version the server holds, and are not cached under the file's own rules.
        if (decision.StatusCode is StatusCodes.Status412PreconditionFailed or StatusCodes.Status416RangeNotSatisfiable) {
            response.ContentLength = 0;
            if (decision.StatusCode == StatusCodes.Status416RangeNotSatisfiable)
                response.Headers.ContentRange = new ContentRangeHeaderValue(form.Length).ToString();
            return;
        }

        response.Headers.CacheControl = file.CacheControl;
        if (decision.StatusCode == StatusCodes.Status304NotModified) return;

        response.ContentType = file.ContentType;
        response.Headers.AcceptRanges = "bytes";
        if (form.Encoding != WebUiEncoding.Identity)
            response.Headers.ContentEncoding = form.Encoding == WebUiEncoding.Brotli ? "br" : "gzip";

        var range = new ByteRange { Offset = 0, Length = form.Length };
        if (decision.StatusCode == StatusCodes.Status206PartialContent) {
            range = decision.Range;
            response.Headers.ContentRange = new ContentRangeHeaderValue(
                range.Offset, range.Offset + range.Length - 1, form.Length).ToString();
        }

        response.ContentLength = range.Length;
        if (range.Length == 0 || HttpMethods.IsHead(context.Request.Method)) return;

        try {
            await using var content = form.Open();
            content.Position += range.Offset;
            await CopyAsync(content, response, range.Length, context.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) {
            // The client went away: a normal end of a request, not a failure.
        }
    }

    // Reads into the response's own buffers, so no buffer of the file's size, and none per request, is allocated.
    private static async Task CopyAsync(Stream content, HttpResponse response, long length, CancellationToken cancellationToken) {
        var writer = response.BodyWriter;
        var unflushed = 0;
        while (length > 0) {
            var buffer = writer.GetMemory((int)Math.Min(length, 4096));
            var read = content.Read(buffer.Span[..(int)Math.Min(length, buffer.Length)]);
            if (read == 0) throw new EndOfStreamException("The web UI in the application ends before one of its files does.");

            writer.Advance(read);
            length -= read;
            unflushed += read;
            if (unflushed < FlushSize && length > 0) continue;

            unflushed = 0;
            var flushed = await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            if (flushed.IsCompleted) return;
        }
    }

    /// <summary>
    /// The form the client weights highest, the server's order deciding between equals. The file itself is always
    /// allowed (RFC 9110, section 12.5.3), but taken over a compressed form only when the client weights it higher.
    /// </summary>
    internal static WebUiForm Choose(IReadOnlyList<WebUiForm> forms, StringValues acceptEncoding) {
        var identity = forms[^1];
        if (forms.Count == 1 || StringValues.IsNullOrEmpty(acceptEncoding)
                             || !StringWithQualityHeaderValue.TryParseList(acceptEncoding, out var accepted))
            return identity;

        var chosen = identity;
        var weight = WeightOf("identity", accepted, false);
        for (var i = forms.Count - 2; i >= 0; i--) {
            var name = forms[i].Encoding == WebUiEncoding.Brotli ? "br" : "gzip";
            if (WeightOf(name, accepted, true) is var candidate && candidate > 0 && candidate >= weight)
                (chosen, weight) = (forms[i], candidate);
        }

        return chosen;
    }

    // An encoding the header does not name has the weight of "*", when there is one that applies.
    private static double WeightOf(string encoding, IList<StringWithQualityHeaderValue> accepted, bool orAny) {
        var any = 0d;
        foreach (var value in accepted) {
            if (value.Value.Equals(encoding, StringComparison.OrdinalIgnoreCase)) return value.Quality ?? 1;
            if (orAny && value.Value.Equals("*", StringComparison.Ordinal)) any = value.Quality ?? 1;
        }

        return any;
    }
}
