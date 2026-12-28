using System.Diagnostics.CodeAnalysis;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Elarion;
using Elarion.Abstractions.Identity;
using Elarion.ClientEvents;
using Elarion.ClientEvents.AspNetCore;
using Elarion.Hosting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary>
/// Maps the client-event Server-Sent Events endpoint: one <c>GET</c> connection multiplexing the caller's
/// authorized subscriptions, each event framed as <c>event: {topic}</c> / <c>data: {canonical JSON}</c> via
/// the framework's native SSE result. Control signals are named <c>elarion.*</c> events:
/// <c>elarion.connected</c> once the stream is live (treat every occurrence as "you may have missed events" —
/// re-query), and <c>elarion.keepAlive</c> on idle so proxies keep the connection open.
/// </summary>
/// <remarks>
/// <para>
/// Subscriptions arrive as the <c>subscriptions</c> query parameter — a URL-encoded JSON array of
/// <c>{"topic":"…","resource":"…?"}</c> — because <c>EventSource</c> cannot POST; changing the subscription
/// set means reconnecting. Authorization is <b>fail-closed</b> at subscribe time: unauthenticated → 401;
/// an unknown topic, a failed topic requirement, or a resource scope without a passing
/// <see cref="Elarion.Abstractions.ClientEvents.IClientEventSubscriptionAuthorizer"/> → 404, so a topic's existence is never leaked (a topic
/// declaring <c>AllowAnyResource</c> skips the authorizer — its resource segment is a routing key). User
/// scope is always the caller's own. Delivery is at-most-once.
/// </para>
/// <para>
/// The caller signs in as on every other endpoint: a cookie, or a bearer token in the <c>Authorization</c> header,
/// which the generated events client sends because it reads the stream with <c>fetch</c>. A stream lasts no longer
/// than the credential that opened it: it ends when the authentication's expiry passes (a token's <c>exp</c>, a
/// cookie ticket's end), and the client connects again with the credential it holds then. It also ends when a
/// <see cref="ISignInCheck"/> says that the caller's sign-in no longer holds, and is answered 401 from then on.
/// </para>
/// </remarks>
public static class ClientEventEndpointsExtensions {
    private const string ConnectedEventType = ClientEventControlEvents.Connected;
    private const string KeepAliveEventType = ClientEventControlEvents.KeepAlive;

    // How long a stream whose sign-in ended may take to write what it is writing.
    private static readonly TimeSpan EndTimeout = TimeSpan.FromSeconds(5);

    // The ordered-streams endpoint (Elarion.AspNetCore/Streams/StreamEndpointRouteBuilderExtensions)
    // mirrors this keep-alive wire contract (event name + interval) and the WaitForNextAsync pattern —
    // deliberately duplicated, no shared home below ASP.NET. Change one → change the other.
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);

    // The shortest a stream lasts, however close its credential is to its expiry: a token the authentication handler
    // still accepts within its clock skew, already past its expiry, would otherwise end each stream it opens at once.
    private static readonly TimeSpan MinimumStreamLifetime = TimeSpan.FromMinutes(1);

    // The longest a stream's timer runs: a cancellation timer takes no more than about 49 days. A stream whose
    // credential lasts longer ends after this and is opened again.
    private static readonly TimeSpan MaximumStreamLifetime = TimeSpan.FromDays(30);

    /// <summary>
    /// Maps the SSE endpoint at <paramref name="pattern"/> (requires <c>AddElarionClientEvents</c>).
    /// </summary>
    /// <param name="endpoints">The endpoint route builder to map onto.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The endpoint builder, so the host can apply conventions (e.g. <c>.RequireAuthorization()</c>).</returns>
    public static IEndpointConventionBuilder MapElarionClientEvents(
        this IEndpointRouteBuilder endpoints, [StringSyntax("Route")] string pattern = "/events") {
        ArgumentNullException.ThrowIfNull(endpoints);
        // The AOT-safe RequestDelegate overload: a typed method group here would route through the
        // reflection-based RequestDelegateFactory, which is broken under Native AOT for framework-owned
        // call sites (ADR-0071). The shape MethodInfo keeps ApiExplorer describing the endpoint (the
        // `subscriptions` query parameter) exactly as the typed signature did.
        return endpoints.MapGet(pattern, (RequestDelegate)HandleRequestAsync)
            .WithMetadata(((Func<HttpContext, string?, CancellationToken, Task<IResult>>)ApiShape).Method,
                endpoints.ServiceProvider.GetService<BuildIdentity>() ?? BuildIdentity.Of(endpoints.ServiceProvider));
    }

    private static async Task HandleRequestAsync(HttpContext context) {
        // A page that only listens hears of a deployment when its stream connects again (spec 0162). UseElarion() writes it
        // too, for the refusals of the middleware before this endpoint.
        if (context.GetEndpoint()?.Metadata.GetMetadata<BuildIdentity>() is { } build)
            context.Response.Headers[BuildIdentity.HttpHeader] = build.Value;

        // Replicates the optional [FromQuery]-style binding the typed signature had: absent → null,
        // repeated values → comma-joined.
        var subscriptions = context.Request.Query["subscriptions"] is { Count: > 0 } values
            ? values.ToString()
            : null;
        var result = await HandleAsync(context, subscriptions, context.RequestAborted);
        await result.ExecuteAsync(context);
    }

    /// <summary>
    /// OpenAPI shape for the client-events endpoint — never invoked; ApiExplorer reads parameters from
    /// this signature.
    /// </summary>
    private static Task<IResult> ApiShape(
        HttpContext context, string? subscriptions, CancellationToken cancellationToken) {
        throw new NotSupportedException("OpenAPI metadata shape only; requests execute through the RequestDelegate.");
    }

    private static async Task<IResult> HandleAsync(
        HttpContext context, string? subscriptions, CancellationToken cancellationToken) {
        var services = context.RequestServices;
        // Pre-checked here (the resolver checks too) so an unauthenticated caller with a malformed
        // subscriptions parameter still gets 401, not 400 — response precedence is part of the contract.
        var currentUser = services.GetService<ICurrentUser>();
        if (currentUser is null || !currentUser.IsAuthenticated) return Results.Unauthorized();

        // Bodyless 400s: response bodies would go through the host's HTTP JSON options, which this endpoint
        // must not require (the repo default runs with reflection-based serialization off).
        if (string.IsNullOrEmpty(subscriptions)) return Results.BadRequest();

        ClientEventSubscriptionRequest[]? requests;
        try {
            requests = JsonSerializer.Deserialize(
                subscriptions, ClientEventEndpointJsonContext.Default.ClientEventSubscriptionRequestArray);
        }
        catch (JsonException) {
            return Results.BadRequest();
        }

        if (requests is null) return Results.BadRequest();

        // The subscribe pipeline (catalog lookup, fail-closed authorization, scope expansion) is the shared
        // transport-neutral resolver, so this endpoint and connection adapters can never drift apart.
        var resolver = services.GetRequiredService<ClientEventSubscriptionResolver>();
        var resolution = await resolver.ResolveAsync(requests, cancellationToken);
        switch (resolution.Status) {
            case ClientEventSubscriptionStatus.Unauthenticated:
                return Results.Unauthorized();
            case ClientEventSubscriptionStatus.InvalidRequest:
                return Results.BadRequest();
            case ClientEventSubscriptionStatus.NotFound:
                return Results.NotFound();
        }

        // The stream lasts no longer than the caller's sign-in (spec 0141): refused when it has ended already, so that a page
        // does not open its stream over and over with a cookie the host still accepts.
        var signInEnded = CancellationToken.None;
        if (services.GetService<IOpenSignIns>() is { } signIns) {
            var signIn = await signIns.OpenAsync(context.User, "client events", cancellationToken);
            if (signIn is null) return Results.Unauthorized();
            context.Response.RegisterForDispose(signIn);
            signInEnded = signIn.Ended;
            AbortWhenItStandsStill(context, signInEnded);
        }

        var source = services.GetRequiredService<IClientEventSubscriptionSource>();
        var time = services.GetService<TimeProvider>() ?? TimeProvider.System;
        return TypedResults.ServerSentEvents(
            StreamAsync(source.Subscribe(resolution.Subscriptions), StreamLifetime(context, time), time,
                signInEnded, context.RequestAborted));
    }

    /// <summary>
    /// How long the stream may last: until the expiry of the authentication that signed the caller in, no shorter than
    /// <see cref="MinimumStreamLifetime"/> and no longer than <see cref="MaximumStreamLifetime"/>; unbounded when the
    /// authentication names no expiry (or the caller was signed in some other way).
    /// </summary>
    private static TimeSpan? StreamLifetime(HttpContext context, TimeProvider time) {
        if (context.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult?.Properties?.ExpiresUtc is not
            { } expires) return null;

        var remaining = expires - time.GetUtcNow();
        if (remaining < MinimumStreamLifetime) return MinimumStreamLifetime;
        return remaining > MaximumStreamLifetime ? MaximumStreamLifetime : remaining;
    }

    // The stream ends by itself with the sign-in, unless a write waits for a client that does not read.
    private static void AbortWhenItStandsStill(HttpContext context, CancellationToken signInEnded) {
        var patience = new CancellationTokenSource();
        // Disposed in the reverse order when the response is over, each after a callback that runs: nothing aborts the request
        // that uses this context next.
        context.Response.RegisterForDispose(patience);
        context.Response.RegisterForDispose(patience.Token.Register(context.Abort));
        context.Response.RegisterForDispose(signInEnded.Register(() => patience.CancelAfter(EndTimeout)));
    }

    /// <summary>
    /// Adapts the subscription's channel to the SSE item stream: payloads are already canonical JSON, so
    /// items are <see cref="SseItem{T}"/> of <see cref="string"/> (written as-is, never re-serialized).
    /// Owns the handle for the connection's lifetime, which ends when the client goes, <paramref name="lifetime"/>
    /// passes or <paramref name="signInEnded"/> says that the caller's sign-in no longer holds.
    /// </summary>
    private static async IAsyncEnumerable<SseItem<string>> StreamAsync(
        ClientEventSubscriptionHandle handle, TimeSpan? lifetime, TimeProvider time, CancellationToken signInEnded,
        [EnumeratorCancellation] CancellationToken requestAborted) {
        using var subscription = handle;
        using var expiry = lifetime is { } remaining ? new CancellationTokenSource(remaining, time) : null;
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(
            requestAborted, signInEnded, expiry?.Token ?? CancellationToken.None);
        var ct = ended.Token;
        yield return new SseItem<string>(string.Empty, ConnectedEventType);

        var reader = subscription.Events;
        Task<bool>? pendingRead = null;
        while (!ct.IsCancellationRequested) {
            StreamSignal signal;
            (signal, pendingRead) = await WaitForNextAsync(reader, pendingRead, ct);
            if (signal == StreamSignal.Completed) yield break;
            if (signal == StreamSignal.KeepAlive) {
                yield return new SseItem<string>(string.Empty, KeepAliveEventType);
                continue;
            }

            while (!ct.IsCancellationRequested && reader.TryRead(out var envelope))
                yield return new SseItem<string>(envelope.Payload, envelope.Topic) {
                    EventId = envelope.Id.ToString()
                };
        }
    }

    // yield is illegal inside try/catch, so the waiting (and its cancellation handling) lives here. The
    // pending read is threaded through because a keep-alive tick must not abandon it: a second concurrent
    // WaitToReadAsync on a single-reader channel is invalid.
    private static async Task<(StreamSignal Signal, Task<bool>? PendingRead)> WaitForNextAsync(
        ChannelReader<ClientEventEnvelope> reader, Task<bool>? pendingRead, CancellationToken ct) {
        try {
            pendingRead ??= reader.WaitToReadAsync(ct).AsTask();
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var winner = await Task.WhenAny(pendingRead, Task.Delay(KeepAliveInterval, delayCts.Token));
            if (winner != pendingRead) return (StreamSignal.KeepAlive, pendingRead);
            delayCts.Cancel();
            return (await pendingRead ? StreamSignal.Event : StreamSignal.Completed, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // The client disconnected, the credential expired or the sign-in ended: the normal end of an SSE stream, not an
            // error.
            return (StreamSignal.Completed, null);
        }
    }

    private enum StreamSignal {
        Event,
        KeepAlive,
        Completed
    }
}
