using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Serialization;
using Elarion.Streams;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary>
/// Maps an ordered stream (ADR-0052) as a Server-Sent-Events endpoint: each element's canonical JSON is
/// one SSE event whose <c>id:</c> is the <see cref="StreamItem{T}.Position"/>, so the browser's automatic
/// <c>Last-Event-ID</c> reconnect header resumes exactly where the connection dropped (the hub replays
/// from its ring; a gap that outran the ring shows as a sequence jump, never a silent hole). The rest of
/// the path is one TCP connection — ordered end-to-end with zero extra infrastructure. On several nodes the
/// endpoint serves the hub of the node that answers, and a browser that reconnects at another node or after a restart
/// is greeted there as a new subscriber: the position names the hub it is from. Let each node read the source, or
/// append the values to a journal, when every node has to serve the same stream (ADR-0309).
/// </summary>
public static class StreamEndpointRouteBuilderExtensions {
    // Mirrors ClientEventControlEvents.KeepAlive + the client-events endpoint's interval
    // (Elarion.ClientEvents.AspNetCore/ClientEventEndpointsExtensions) — one keep-alive wire contract
    // across both SSE surfaces. Deliberately duplicated: the packages share no home below ASP.NET
    // (referencing Elarion.AspNetCore would drag the operation wire into the client-events transport).
    // Change one → change the other.
    private const string KeepAliveEventType = "elarion.keepAlive";
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Maps a GET SSE endpoint over an ordered stream. The subscribe delegate receives the resume point —
    /// the reconnect's <c>Last-Event-ID</c> header, or an explicit <c>?after=</c> query — and returns the
    /// subscription, typically an actor stream method
    /// (<c>actors.Get&lt;IStockQuote&gt;(symbol).Watch(resumeAfter)</c>); <see langword="null"/> → 404. A resume point
    /// that is no <see cref="StreamPosition"/> counts as none.
    /// Authorization is the host's job: check inside the delegate or chain <c>.RequireAuthorization()</c>. The stream breaks
    /// off when the caller's sign-in ends, and is refused with a 401 when it has ended already.
    /// </summary>
    /// <typeparam name="T">The element type; must be in a registered JSON source-gen context.</typeparam>
    /// <param name="endpoints">The endpoint route builder.</param>
    /// <param name="pattern">The route pattern (route values are read from the <see cref="HttpContext"/>).</param>
    /// <param name="subscribe">Creates the subscription for one connection, or <see langword="null"/> for 404.</param>
    public static IEndpointConventionBuilder MapElarionStream<T>(
        this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern,
        Func<HttpContext, StreamPosition?, IAsyncEnumerable<StreamItem<T>>?> subscribe) {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(subscribe);

        // The AOT-safe RequestDelegate overload: a typed lambda here would route through the reflection-based
        // RequestDelegateFactory, which is broken under Native AOT for framework-owned call sites (ADR-0071).
        return endpoints.MapGet(pattern,
            (RequestDelegate)(context => StreamAsync(context, subscribe)));
    }

    // Open as long as its caller's sign-in holds (spec 0141). A client that connects again after the end is answered 401.
    private static async Task StreamAsync<T>(
        HttpContext context, Func<HttpContext, StreamPosition?, IAsyncEnumerable<StreamItem<T>>?> subscribe) {
        var signIns = context.RequestServices.GetService<IOpenSignIns>();
        using var signIn = signIns is null
            ? null
            : await signIns.OpenAsync(context.User, "stream of " + typeof(T).Name, context.RequestAborted)
                .ConfigureAwait(false);
        if (signIns is not null && signIn is null) {
            await Results.Unauthorized().ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        // Aborted, so that the client sees a broken stream and not a complete one.
        await using var ending = (signIn?.Ended ?? CancellationToken.None).Register(context.Abort);
        await CreateResult(context, subscribe).ExecuteAsync(context).ConfigureAwait(false);
    }

    private static IResult CreateResult<T>(
        HttpContext context, Func<HttpContext, StreamPosition?, IAsyncEnumerable<StreamItem<T>>?> subscribe) {
        StreamPosition? resumeAfter = StreamPosition.TryParse(ReadResumePoint(context.Request), out var position) ? position : null;
        var stream = subscribe(context, resumeAfter);
        if (stream is null) return Results.NotFound();

        var typeInfo = context.RequestServices.GetRequiredService<IElarionJsonSerialization>().GetTypeInfo<T>();
        return TypedResults.ServerSentEvents(EventsAsync(stream, item => new SseItem<string>(JsonSerializer.Serialize(item.Value, typeInfo)) {
            EventId = item.Position.ToString()
        }, GetTimeProvider(context), context.RequestAborted));
    }

    // EventSource re-sends the last seen id automatically on reconnect; `?after=` is the manual form.
    private static string? ReadResumePoint(HttpRequest request) {
        string? raw = request.Headers["Last-Event-ID"];
        return string.IsNullOrEmpty(raw) ? request.Query["after"] : raw;
    }

    /// <summary>
    /// The entry of a journal the caller names, <see langword="null"/> when it names none. A journal has one numbering on
    /// every node, so the number alone is the position.
    /// </summary>
    /// <returns>Whether it is a number.</returns>
    internal static bool TryReadResumePoint(HttpRequest request, out long? position) {
        var raw = ReadResumePoint(request);
        position = long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
        return position is not null || string.IsNullOrEmpty(raw);
    }

    // An item becomes an event, and an idle stream a keep-alive.
    private static async IAsyncEnumerable<SseItem<string>> EventsAsync<TItem>(
        IAsyncEnumerable<TItem> source,
        Func<TItem, SseItem<string>> write,
        TimeProvider timeProvider,
        [EnumeratorCancellation] CancellationToken ct) {
        using var enumerationCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var enumerator = source.GetAsyncEnumerator(enumerationCts.Token);
        Task<bool>? pendingMove = null;
        try {
            while (true) {
                pendingMove ??= enumerator.MoveNextAsync().AsTask();
                var wait = await WaitForNextAsync(pendingMove, timeProvider, ct).ConfigureAwait(false);
                if (wait == MoveWaitResult.Cancelled)
                    yield break;
                if (wait == MoveWaitResult.KeepAlive) {
                    yield return new SseItem<string>(string.Empty, KeepAliveEventType);
                    continue;
                }

                var hasNext = await pendingMove.ConfigureAwait(false);
                pendingMove = null;
                if (!hasNext)
                    yield break;

                yield return write(enumerator.Current);
            }
        }
        finally {
            // A response-writer failure can dispose this iterator while a keep-alive leaves MoveNext pending.
            // Cancel and settle that exact move before the await-using disposes the enumerator: concurrent
            // MoveNextAsync/DisposeAsync calls are outside the IAsyncEnumerator contract.
            await SettlePendingMoveAsync(pendingMove, enumerationCts).ConfigureAwait(false);
        }
    }

    // yield is illegal inside try/catch, so the waiting lives here. The caller owns the one pending MoveNext
    // across keep-alive ticks: starting a second concurrent move or disposing before that move settles is invalid.
    // The enumerator-shaped twin of ClientEventEndpointsExtensions.WaitForNextAsync (channel-shaped) —
    // fix a bug in one, check the other.
    private static async Task<MoveWaitResult> WaitForNextAsync(
        Task<bool> pendingMove,
        TimeProvider timeProvider,
        CancellationToken ct) {
        if (pendingMove.IsCompleted)
            return ct.IsCancellationRequested ? MoveWaitResult.Cancelled : MoveWaitResult.MoveCompleted;

        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delay = Task.Delay(KeepAliveInterval, timeProvider, delayCts.Token);
        var winner = await Task.WhenAny(pendingMove, delay).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
            return MoveWaitResult.Cancelled;
        if (winner != pendingMove)
            return MoveWaitResult.KeepAlive;

        delayCts.Cancel();
        return MoveWaitResult.MoveCompleted;
    }

    internal static IResult CreateHandlerStreamResult<T>(
        IAsyncEnumerable<T> source,
        JsonTypeInfo<T> typeInfo,
        TimeProvider timeProvider,
        CancellationToken ct) {
        return TypedResults.ServerSentEvents(StreamHandlerEventsAsync(source, typeInfo, timeProvider, ct));
    }

    // SseFormatter writes no comment, so the comment style frames the stream itself: one data: line per line of the
    // item's JSON, a blank line after it, and ": keep-alive" when the stream is idle.
    internal static async Task WriteHandlerStreamWithCommentsAsync<T>(
        HttpContext context,
        IAsyncEnumerable<T> source,
        JsonTypeInfo<T> typeInfo,
        TimeProvider timeProvider,
        CancellationToken ct) {
        var response = context.Response;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache,no-store";
        response.Headers.Pragma = "no-cache";
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        await response.StartAsync(ct).ConfigureAwait(false);

        var frame = new StringBuilder();
        await foreach (var item in StreamHandlerEventsAsync(source, typeInfo, timeProvider, ct).ConfigureAwait(false)) {
            frame.Clear();
            if (item.EventType == KeepAliveEventType)
                frame.Append(": keep-alive\n\n");
            else {
                foreach (var line in item.Data.Split('\n'))
                    frame.Append("data: ").Append(line.TrimEnd('\r')).Append('\n');
                frame.Append('\n');
            }

            await response.WriteAsync(frame.ToString(), ct).ConfigureAwait(false);
            await response.Body.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    internal static IAsyncEnumerable<SseItem<string>> StreamHandlerEventsAsync<T>(
        IAsyncEnumerable<T> source,
        JsonTypeInfo<T> typeInfo,
        TimeProvider timeProvider,
        CancellationToken ct) {
        return EventsAsync(source, item => new SseItem<string>(JsonSerializer.Serialize(item, typeInfo)), timeProvider, ct);
    }

    // An item without a value only moves the browser's position: its handlers ignore the keep-alive, and it keeps the id.
    internal static IResult CreateJournalStreamResult<T>(
        IAsyncEnumerable<JournalItem<T>> source,
        JsonTypeInfo<T> typeInfo,
        TimeProvider timeProvider,
        CancellationToken ct) where T : class {
        return TypedResults.ServerSentEvents(EventsAsync(source, item => {
            var id = item.Number.ToString(CultureInfo.InvariantCulture);
            return item.Value is { } value
                ? new SseItem<string>(JsonSerializer.Serialize(value, typeInfo)) { EventId = id }
                : new SseItem<string>(string.Empty, KeepAliveEventType) { EventId = id };
        }, timeProvider, ct));
    }

    private static async ValueTask SettlePendingMoveAsync(Task<bool>? pendingMove,
        CancellationTokenSource enumerationCts) {
        if (pendingMove is null)
            return;

        try {
            enumerationCts.Cancel();
        }
        catch {
            // A cancellation callback failure must not skip settling the active MoveNext. The terminal response
            // path already owns the primary failure; safety here is serializing cleanup and observing the task.
        }

        try {
            _ = await pendingMove.ConfigureAwait(false);
        }
        catch {
            // The terminal path already owns the primary response/timer/cancellation outcome. Awaiting here is
            // solely to serialize enumerator cleanup and observe the pending task before DisposeAsync.
        }
    }

    private enum MoveWaitResult {
        MoveCompleted,
        KeepAlive,
        Cancelled
    }

    private static TimeProvider GetTimeProvider(HttpContext context) {
        return context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
    }
}
