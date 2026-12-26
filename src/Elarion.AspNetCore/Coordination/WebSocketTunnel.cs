using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;

namespace Elarion.AspNetCore;

/// <summary>
/// The WebSocket leg of the role-holder proxy (ADR-0050): forwards the handshake and then relays bytes in both
/// directions. It never reads a frame, so the subprotocol, the extensions (compression) and the close handshake are
/// agreed between the client and the holder. The leg to the holder is always an HTTP/1.1 upgrade; the client's is that
/// or the <c>CONNECT</c> of HTTP/2 (RFC 8441), which browsers use when they already hold an HTTP/2 connection.
/// </summary>
internal static class WebSocketTunnel {
    // Per direction and socket, for as long as the socket is open: many idle device links are the expected load.
    private const int BufferSize = 4096;

    /// <summary>
    /// How long the holder keeps its leg after the client's ended. The last bytes of a client are usually its close
    /// frame; closing the leg at once could reset the connection before the holder has read them.
    /// </summary>
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(1);

    /// <summary>Whether the request opens a WebSocket, whichever HTTP version carries it.</summary>
    public static bool IsHandshake(HttpContext context) {
        if (IsExtendedConnect(context)) return true;

        return HttpMethods.IsGet(context.Request.Method)
               && context.Features.Get<IHttpUpgradeFeature>() is { IsUpgradableRequest: true }
               && context.Request.Headers.Upgrade.Any(static value =>
                   value?.Split(',').Any(static token =>
                       token.Trim().Equals("websocket", StringComparison.OrdinalIgnoreCase)) == true);
    }

    /// <summary>Makes the forwarded request, whose end-to-end headers are already copied, a handshake of its own.</summary>
    public static void PrepareRequest(HttpContext context, HttpRequestMessage upstreamRequest) {
        upstreamRequest.Method = HttpMethod.Get;
        upstreamRequest.Version = HttpVersion.Version11;
        upstreamRequest.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        // The two hop-by-hop headers of a handshake: stripped with the others, and set again for this hop.
        upstreamRequest.Headers.Connection.Add("Upgrade");
        upstreamRequest.Headers.Upgrade.Add(new ProductHeaderValue("websocket"));
        // An HTTP/2 handshake carries no key (RFC 8441 §5); the holder's HTTP/1.1 handshake needs one.
        if (IsExtendedConnect(context))
            upstreamRequest.Headers.TryAddWithoutValidation(
                "Sec-WebSocket-Key", Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)));
    }

    /// <summary>
    /// Whether the holder answered an HTTP/2 handshake with a success that opened no socket. The client would read
    /// any 2xx as an open socket, so that answer cannot be relayed.
    /// </summary>
    public static bool IsMisleadingSuccess(HttpContext context, HttpResponseMessage upstreamResponse) {
        return IsExtendedConnect(context) && upstreamResponse.IsSuccessStatusCode;
    }

    /// <summary>
    /// Opens the client's side of the socket the holder accepted and relays until either side ends. The response
    /// headers are already copied.
    /// </summary>
    public static async Task RunAsync(HttpContext context, HttpResponseMessage upstreamResponse) {
        var client = await AcceptAsync(context);
        await using var holder = await upstreamResponse.Content.ReadAsStreamAsync(CancellationToken.None);

        // The request's abort token is deliberately not observed: it fires together with the end of the client's
        // stream, and cancelling the copy then would drop the last bytes the client sent.
        using var stop = new CancellationTokenSource();
        var toHolder = CopyAsync(client, holder, stop.Token);
        var toClient = CopyAsync(holder, client, stop.Token);

        // A socket is over when one side is: a client that vanished must not stay connected at the holder, and a
        // holder that closed has nothing left to hear.
        if (await Task.WhenAny(toHolder, toClient) == toHolder)
            stop.CancelAfter(DrainTimeout);
        else
            await stop.CancelAsync();

        await Task.WhenAll(toHolder, toClient);
    }

    private static bool IsExtendedConnect(HttpContext context) {
        return context.Features.Get<IHttpExtendedConnectFeature>() is { IsExtendedConnect: true } connect
               && string.Equals(connect.Protocol, "websocket", StringComparison.OrdinalIgnoreCase);
    }

    private static async ValueTask<Stream> AcceptAsync(HttpContext context) {
        // As ASP.NET Core does for a socket it accepts itself: a limit made for one request must not end it.
        context.Features.Get<IHttpRequestTimeoutFeature>()?.DisableTimeout();
        if (!IsExtendedConnect(context)) {
            context.Response.Headers.Upgrade = "websocket";
            return await context.Features.GetRequiredFeature<IHttpUpgradeFeature>().UpgradeAsync();
        }

        // The key was ours, so its answer is not the client's.
        context.Response.Headers.Remove("Sec-WebSocket-Accept");
        context.Response.StatusCode = StatusCodes.Status200OK;
        // An HTTP/2 socket is a request body to the server, which limits its size and its slowness.
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            size.MaxRequestBodySize = null;
        if (context.Features.Get<IHttpMinRequestBodyDataRateFeature>() is { } rate) rate.MinDataRate = null;

        return await context.Features.GetRequiredFeature<IHttpExtendedConnectFeature>().AcceptAsync();
    }

    // Completes when the source ends or either stream fails; a broken connection is the ordinary end of a socket.
    private static async Task CopyAsync(Stream source, Stream destination, CancellationToken ct) {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try {
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0) {
                await destination.WriteAsync(buffer.AsMemory(0, read), ct);
                await destination.FlushAsync(ct);
            }
        }
        catch (Exception failure) when (failure is IOException or OperationCanceledException) {
        }
        finally {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
