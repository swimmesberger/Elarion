using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Dispatch;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Elarion.AspNetCore;

/// <summary>Reads from <c>Cache-Control</c> whether a request needs an answer that contains every change so far.</summary>
internal static class CacheFreshnessHeader {
    public static void SetCacheFreshness(this DispatchScopeContext dispatch, HttpRequest request) {
        // RFC 9111, 5.2.1: no-cache asks for an answer that was checked, and max-age=0, which a browser's reload and the fetch
        // mode of the generated client send, for one that is no older than the question.
        var header = request.Headers.CacheControl;
        if (header.Count == 0 || !CacheControlHeaderValue.TryParse(header.ToString(), out var asked)) return;
        if (asked.NoCache || asked.MaxAge == TimeSpan.Zero) dispatch.Set(CacheFreshness.Current);
    }
}
