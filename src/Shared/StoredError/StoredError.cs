using System.Text.Json;
using System.Text.Json.Serialization;
using Elarion.Abstractions;

namespace Elarion.StoredErrorJson;

/// <summary>
/// An error as a store keeps it, compiled into each package that stores one: its kind, code and message as JSON, read back
/// as an <see cref="AppError"/> without its data, which may be of a type only the handler's module knows.
/// </summary>
internal sealed record StoredError {
    private const int MaxMessageLength = 4_000;

    public string? Kind { get; init; }

    public string? Code { get; init; }

    public string? Message { get; init; }

    public static string Write(AppError error) {
        ArgumentNullException.ThrowIfNull(error);
        var message = error.Message.Length <= MaxMessageLength ? error.Message : error.Message[..MaxMessageLength];
        return JsonSerializer.Serialize(
            new StoredError { Kind = error.Kind.ToString(), Code = error.Code, Message = message },
            StoredErrorJsonContext.Default.StoredError);
    }

    public static AppError? Read(string? text) {
        if (string.IsNullOrEmpty(text)) return null;

        try {
            var stored = JsonSerializer.Deserialize(text, StoredErrorJsonContext.Default.StoredError);
            if (stored is null) return null;

            var kind = Enum.TryParse<ErrorKind>(stored.Kind, out var parsed) ? parsed : ErrorKind.Internal;
            return AppError.Create(kind, stored.Message ?? "", stored.Code);
        }
        catch (JsonException) {
            return AppError.Internal(text);
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(StoredError))]
internal sealed partial class StoredErrorJsonContext : JsonSerializerContext;
