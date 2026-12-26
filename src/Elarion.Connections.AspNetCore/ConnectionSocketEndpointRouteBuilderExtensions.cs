using System.Diagnostics.CodeAnalysis;
using Elarion.Abstractions.Connections;
using Elarion.Connections.AspNetCore;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary>
/// Maps a WebSocket connection endpoint: accept → the handler's handshake (reject closes with
/// <c>PolicyViolation</c>, nothing registered) → mint the <see cref="ClientConnection"/> → register with the
/// kernel registry (observers fire — the client-events bridge and any presence projection hook in here) →
/// awaited protocol initialization → one receive loop dispatching complete messages to the connection's codec → unregister on any exit. The
/// app supplies exactly two things via its <see cref="WebSocketConnectionHandler"/>: the authenticator and
/// the codec.
/// </summary>
/// <remarks>
/// Requires <c>app.UseWebSockets()</c> and <c>AddElarionConnections()</c>; register the concrete handler
/// type in DI. A non-upgrade request and one that offers none of the endpoint's
/// <see cref="ElarionConnectionSocketOptions.Subprotocols"/> get a bodyless 400, a WebSocket request to a
/// host that is stopping a 503 with <c>Retry-After</c>, and a refused one the status of the
/// <see cref="WebSocketConnectionAdmission"/>. Per-endpoint auth
/// conventions (e.g. <c>RequireAuthorization()</c> for cookie-carried browser links) are the host's to
/// apply on the returned builder — device handshakes typically stay anonymous at the HTTP level and
/// authenticate in-socket.
/// </remarks>
public static class ConnectionSocketEndpointRouteBuilderExtensions {
    /// <summary>Maps the endpoint at <paramref name="pattern"/> using <typeparamref name="THandler"/>.</summary>
    /// <typeparam name="THandler">The app's connection handler, resolved from the request's services.</typeparam>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The route pattern (e.g. <c>"/gateway/ws"</c>).</param>
    /// <param name="configure">Optional per-endpoint tuning.</param>
    public static IEndpointConventionBuilder MapElarionConnectionSocket<THandler>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern,
        Action<ElarionConnectionSocketOptions>? configure = null)
        where THandler : WebSocketConnectionHandler {
        ArgumentNullException.ThrowIfNull(endpoints);
        var options = new ElarionConnectionSocketOptions();
        configure?.Invoke(options);
        options.Validate();
        // The AOT-safe RequestDelegate overload: a typed lambda here would route through the reflection-based
        // RequestDelegateFactory, which is broken under Native AOT for framework-owned call sites (ADR-0071).
        return endpoints.MapGet(pattern, (RequestDelegate)(async context => {
            var result = await HandleAsync<THandler>(context, options, context.RequestAborted);
            await result.ExecuteAsync(context);
        }));
    }

    private static async Task<IResult> HandleAsync<THandler>(
        HttpContext context, ElarionConnectionSocketOptions options, CancellationToken ct)
        where THandler : WebSocketConnectionHandler {
        if (!context.WebSockets.IsWebSocketRequest) return Results.BadRequest();

        return await WebSocketConnectionRunner.RunAsync(
            context, context.RequestServices.GetRequiredService<THandler>(), options, ct);
    }
}
