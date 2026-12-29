using Microsoft.AspNetCore.Http;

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
