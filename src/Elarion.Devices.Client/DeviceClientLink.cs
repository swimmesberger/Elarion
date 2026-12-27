using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using Elarion.DeviceProtocol;

namespace Elarion.Devices.Client;

/// <summary>One open link: requests that wait for their answers, and what the server says and asks by itself.</summary>
internal sealed class DeviceClientLink(WebSocket socket, TimeProvider time, Action<string, JsonElement> told,
    Action<DeviceClientLink, JsonElement, string, JsonElement> asked) : IDisposable {
    // A server that takes longer has lost the link without either side knowing.
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _asked = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private volatile bool _ended;
    private long _lastId;

    /// <summary>Whether nothing comes over it any more.</summary>
    public bool HasEnded => _ended;

    /// <summary>Sends a request and waits for its answer.</summary>
    public async Task<JsonElement> CallAsync(Func<long, byte[]> write, CancellationToken cancellationToken) {
        var id = Interlocked.Increment(ref _lastId);
        var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _asked[id] = answer;
        try {
            if (_ended) throw Lost();
            await SendAsync(write(id), cancellationToken).ConfigureAwait(false);
            return await answer.Task.WaitAsync(AnswerTimeout, time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException ex) {
            socket.Abort();
            throw Lost(ex);
        }
        finally {
            _asked.TryRemove(id, out _);
        }
    }

    /// <summary>Sends a message that has no answer, such as the answer to a call.</summary>
    public async Task SendAsync(byte[] message, CancellationToken cancellationToken) {
        await _sending.WaitAsync(cancellationToken).ConfigureAwait(false);
        try {
            await socket.SendAsync(message, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsLost(ex, cancellationToken)) {
            throw Lost(ex);
        }
        finally {
            _sending.Release();
        }
    }

    /// <summary>Reads until the link ends; answers the status it was closed with, null for one that was lost.</summary>
    public async Task<int?> ReadAsync(CancellationToken cancellationToken) {
        var buffer = new byte[4096];
        using var message = new MemoryStream();
        try {
            while (true) {
                var received = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (received.MessageType == WebSocketMessageType.Close) {
                    if (socket.State == WebSocketState.CloseReceived)
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cancellationToken)
                            .ConfigureAwait(false);
                    return (int?)socket.CloseStatus;
                }

                message.Write(buffer, 0, received.Count);
                if (!received.EndOfMessage) continue;
                Take(message.GetBuffer().AsMemory(0, (int)message.Length));
                message.SetLength(0);
            }
        }
        catch (Exception ex) when (IsLost(ex, cancellationToken)) {
            return null;
        }
        finally {
            _ended = true;
            foreach (var answer in _asked.Values) answer.TrySetException(Lost());
        }
    }

    /// <summary>Says goodbye, so that the server need not find out by itself.</summary>
    public async Task CloseAsync() {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try {
            if (socket.State == WebSocketState.Open)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException
                                       or IOException or InvalidOperationException) {
            // It is gone already.
        }
    }

    public void Dispose() {
        socket.Dispose();
    }

    // What cannot be read is ignored: a server that is newer may say more than this client knows (FR-034).
    private void Take(ReadOnlyMemory<byte> json) {
        JsonElement message;
        try {
            using var document = JsonDocument.Parse(json);
            message = document.RootElement.Clone();
        }
        catch (JsonException) {
            return;
        }

        if (message.ValueKind != JsonValueKind.Object) return;
        if (message.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String) {
            var hasParameters = message.TryGetProperty("params", out var parameters);
            if (message.TryGetProperty("id", out var call)) asked(this, call, method.GetString()!, parameters);
            else if (hasParameters) told(method.GetString()!, parameters);
        }
        else if (message.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var number)
                 && _asked.TryGetValue(number, out var answer))
            answer.TrySetResult(message);
    }

    // A socket that was aborted, by a ping without an answer for example, ends what waits for it as cancelled; only the caller's
    // own cancellation is one.
    private static bool IsLost(Exception ex, CancellationToken cancellationToken) {
        return ex is WebSocketException or IOException or ObjectDisposedException or InvalidOperationException
               || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);
    }

    private static DeviceClientException Lost(Exception? cause = null) {
        return new DeviceClientException("The link to the server was lost.", innerException: cause);
    }
}
