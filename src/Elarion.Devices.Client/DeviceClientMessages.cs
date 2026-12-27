using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Elarion.Abstractions;

namespace Elarion.Devices.Client;

/// <summary>The JSON-RPC envelopes, as far as a client needs them.</summary>
internal static class DeviceClientMessages {
    public static byte[] Write<TParams>(long id, string method, TParams parameters, JsonTypeInfo<TParams> type) {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer)) {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteNumber("id", id);
            writer.WriteString("method", method);
            writer.WritePropertyName("params");
            JsonSerializer.Serialize(writer, parameters, type);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>The answer to a call.</summary>
    public static byte[] WriteResult(JsonElement id, JsonElement? result) {
        return WriteAnswer(id, writer => {
            writer.WritePropertyName("result");
            if (result is { } value) value.WriteTo(writer);
            else writer.WriteNullValue();
        });
    }

    /// <summary>The answer to a call that failed.</summary>
    public static byte[] WriteError(JsonElement id, int code, string message) {
        return WriteAnswer(id, writer => {
            writer.WriteStartObject("error");
            writer.WriteNumber("code", code);
            writer.WriteString("message", message);
            writer.WriteEndObject();
        });
    }

    private static byte[] WriteAnswer(JsonElement id, Action<Utf8JsonWriter> write) {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer)) {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            id.WriteTo(writer);
            write(writer);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    public static Result<TResult> Read<TResult>(JsonElement answer, JsonTypeInfo<TResult> type) {
        if (answer.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object) return ToError(error);
        try {
            return answer.TryGetProperty("result", out var result) && result.Deserialize(type) is { } value
                ? value
                : AppError.Internal("The server answered without a result.");
        }
        catch (JsonException ex) {
            return AppError.Internal($"The server's answer cannot be read: {ex.Message}");
        }
    }

    private static AppError ToError(JsonElement error) {
        var number = error.TryGetProperty("code", out var code) && code.TryGetInt32(out var value) ? value : 0;
        var name = error.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                                                              && data.TryGetProperty("code", out var text)
            ? text.GetString()
            : null;
        var message = error.TryGetProperty("message", out var sentence) ? sentence.GetString() : null;
        return AppError.Create(KindOf(number), message ?? "The server refused the request.", name);
    }

    // The kinds as the server writes them (AppErrorMapper of Elarion.JsonRpc).
    private static ErrorKind KindOf(int code) {
        return code switch {
            -32602 => ErrorKind.Validation,
            -32001 or -32601 => ErrorKind.NotFound,
            -32002 => ErrorKind.Conflict,
            -32003 => ErrorKind.Forbidden,
            -32004 => ErrorKind.BusinessRule,
            -32005 => ErrorKind.Unauthorized,
            -32006 => ErrorKind.DecisionRequired,
            -32007 => ErrorKind.RateLimited,
            _ => ErrorKind.Internal
        };
    }
}
