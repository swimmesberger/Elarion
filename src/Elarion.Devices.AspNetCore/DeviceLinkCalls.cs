using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Results;
using Elarion.Abstractions.Serialization;
using Elarion.Connections;

namespace Elarion.Devices.AspNetCore;

/// <summary>
/// The client calls of one device link (spec 0133, FR-022 to FR-024): JSON-RPC requests of the server, one after the other,
/// because a device has memory for one.
/// </summary>
internal sealed class DeviceLinkCalls(IElarionJsonSerialization json, Func<string, CancellationToken, ValueTask> send) {
    /// <summary>How many calls wait while one is out.</summary>
    internal const int MaxWaiting = 10;

    private const int MethodNotFound = -32601;

    private readonly ConnectionPendingRequests<long, JsonElement> _out = new();
    // Whoever waits for it goes in the order in which it came. The answer to the first hello has it first.
    private readonly SemaphoreSlim _turn = new(0, 1);
    private long _lastId;
    private int _count;
    private volatile bool _open;
    private bool _begun;

    /// <summary>
    /// The device's hello is about to be answered: calls are taken from now on, and wait for <see cref="Begin"/>. Whoever hears of the
    /// answer may ask at once.
    /// </summary>
    public void Open() {
        _open = true;
    }

    /// <summary>The hello was answered, or could not be: the calls that wait go on. A device may say hello again.</summary>
    public void Begin() {
        if (_begun) return;

        _begun = true;
        _turn.Release();
    }

    /// <summary>The link ended.</summary>
    public void End(ClientConnection connection) {
        _open = false;
        _out.FailAll(new ClientConnectionClosedException($"The link of device '{connection.PrincipalId}' ended."));
    }

    /// <summary>
    /// Takes a message that is an answer, also one nobody waits for any more; false when it is something else.
    /// </summary>
    public bool TryTake(JsonElement message) {
        if (message.TryGetProperty("method", out _) || !message.TryGetProperty("id", out var id)
            || !(message.TryGetProperty("result", out _) || message.TryGetProperty("error", out _))) return false;

        if (id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var number)) _out.TryComplete(number, message.Clone());
        return true;
    }

    /// <summary>Asks the device.</summary>
    public async ValueTask<TResponse> CallAsync<TRequest, TResponse>(string name, TRequest request, ClientInvokeOptions? options,
        CancellationToken cancellationToken) {
        if (!_open) throw new ClientCallException(ClientCallFailureReason.NotReady);

        var started = Stopwatch.GetTimestamp();
        if (Interlocked.Increment(ref _count) > MaxWaiting + 1) {
            Interlocked.Decrement(ref _count);
            throw new ClientCallException(ClientCallFailureReason.Busy);
        }

        Task<JsonElement> asked;
        var hasTurn = false;
        try {
            hasTurn = await _turn.WaitAsync(options?.Timeout ?? Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            if (!hasTurn) throw new ClientCallException(ClientCallFailureReason.Busy);
            if (options?.BeforeSend is { } beforeSend) await beforeSend(cancellationToken).ConfigureAwait(false);
            var left = options?.Timeout - Stopwatch.GetElapsedTime(started);
            if (left <= TimeSpan.Zero) throw new ClientCallException(ClientCallFailureReason.Busy);

            var id = ++_lastId;
            var message = Write(id, name, request);
            cancellationToken.ThrowIfCancellationRequested();
            // From here on the device may act: the turn ends with its answer or its time, also when the caller has gone.
            asked = _out.SendAndWaitAsync(id, token => send(message, token), left, CancellationToken.None);
        }
        catch {
            Leave(hasTurn);
            throw;
        }

        _ = asked.ContinueWith(static (ended, calls) => {
            _ = ended.Exception;
            ((DeviceLinkCalls)calls!).Leave(true);
        }, this, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return Read<TResponse>(await asked.WaitAsync(cancellationToken).ConfigureAwait(false));
    }

    private void Leave(bool hasTurn) {
        Interlocked.Decrement(ref _count);
        if (hasTurn) _turn.Release();
    }

    private string Write<TRequest>(long id, string name, TRequest request) {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer)) {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteNumber("id", id);
            writer.WriteString("method", name);
            writer.WritePropertyName("params");
            JsonSerializer.Serialize(writer, request, json.GetTypeInfo(typeof(TRequest)));
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private TResponse Read<TResponse>(JsonElement answer) {
        if (answer.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null) {
            var isObject = error.ValueKind == JsonValueKind.Object;
            var isUnknown = isObject && error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number
                            && code.TryGetInt32(out var number) && number == MethodNotFound;
            var text = isObject && error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
                ? message.GetString()
                : null;
            throw new ClientCallException(isUnknown ? ClientCallFailureReason.Unknown : ClientCallFailureReason.Failed, text);
        }

        if (typeof(TResponse) == typeof(Unit)) return (TResponse)(object)Unit.Value;

        return answer.TryGetProperty("result", out var result)
               && result.Deserialize(json.GetTypeInfo(typeof(TResponse))) is TResponse value
            ? value
            : throw new JsonException("The device answered without a result.");
    }
}
