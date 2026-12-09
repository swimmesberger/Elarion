using Elarion.AspNetCore.Idempotency;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary>Middleware registration helper for HTTP idempotency-key capture.</summary>
public static class IdempotencyKeyApplicationBuilderExtensions {
    /// <summary>
    /// Captures the <c>Idempotency-Key</c> (or legacy <c>X-Idempotency-Key</c>) HTTP header into the request
    /// scope for <c>[HttpEndpoint]</c> handlers. Place after authentication and <c>UseElarion()</c>.
    /// </summary>
    public static IApplicationBuilder UseElarionIdempotencyKey(this IApplicationBuilder app) {
        return app.UseMiddleware<IdempotencyKeyMiddleware>();
    }
}
