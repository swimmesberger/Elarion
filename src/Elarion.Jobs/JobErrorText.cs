using System.Text.Json;
using System.Text.Json.Serialization;
using Elarion.Abstractions;

namespace Elarion.Jobs;

/// <summary>
/// The last error of a job as the store keeps it: its kind, code and message as JSON, read back as an
/// <see cref="AppError"/> without its data, which may be of a type only the handler's module knows.
/// </summary>
internal static class JobErrorText {
    private const int MaxMessageLength = 4_000;

    public static string Write(AppError error) {
        ArgumentNullException.ThrowIfNull(error);
        var message = error.Message.Length <= MaxMessageLength ? error.Message : error.Message[..MaxMessageLength];
        return JsonSerializer.Serialize(
            new StoredJobError { Kind = error.Kind.ToString(), Code = error.Code, Message = message },
            JobsJsonContext.Default.StoredJobError);
    }

    /// <summary>The error a handler's exception stands for: internal, naming the exception's type and message.</summary>
    public static AppError OfException(Exception exception) {
        ArgumentNullException.ThrowIfNull(exception);
        return AppError.Internal($"{exception.GetType().FullName}: {exception.Message}", "job.exception");
    }

    public static AppError? Read(string? text) {
        if (string.IsNullOrEmpty(text)) return null;

        try {
            var stored = JsonSerializer.Deserialize(text, JobsJsonContext.Default.StoredJobError);
            if (stored is null) return null;

            var kind = Enum.TryParse<ErrorKind>(stored.Kind, out var parsed) ? parsed : ErrorKind.Internal;
            return AppError.Create(kind, stored.Message ?? "", stored.Code);
        }
        catch (JsonException) {
            return AppError.Internal(text);
        }
    }
}

/// <summary>The stored form of a job's last error.</summary>
internal sealed record StoredJobError {
    public string? Kind { get; init; }

    public string? Code { get; init; }

    public string? Message { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(StoredJobError))]
internal sealed partial class JobsJsonContext : JsonSerializerContext;
