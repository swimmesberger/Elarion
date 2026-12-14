using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Elarion.Abstractions.Idempotency;

/// <summary>
/// How the error of a stored failure keeps its payload (<see cref="AppError.Data"/>) across the store, for the
/// generated idempotency payload policies. The envelope (<see cref="StoredResult"/>) is written with the framework's
/// JSON context, which knows no module's types, so the payload is written here, with the metadata of its own type
/// from the canonical options, and read back as the declared error it was (ADR-0210).
/// </summary>
public static class StoredErrors {
    /// <summary>
    /// The error as the envelope stores it: its payload as already-serialized JSON, written with the metadata of the
    /// payload's own type from <paramref name="options"/>. An error without a payload is returned as it is.
    /// </summary>
    /// <exception cref="NotSupportedException">The payload's type is in no JSON context of the options.</exception>
    public static AppError ForStorage(AppError error, JsonSerializerOptions options) {
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(options);
        return error.Data is { } data and not JsonElement
            ? error with { Data = JsonSerializer.SerializeToElement(data, options.GetTypeInfo(data.GetType())) }
            : error;
    }

    /// <summary>
    /// A stored error whose code is the code of the declared error <typeparamref name="TError"/>, with its payload read
    /// back as that type, so a result with declared errors takes it as the case again. Any other error is returned as
    /// it is, and so is one whose payload no longer reads as <typeparamref name="TError"/> because the type changed
    /// since the failure was stored: the replay then answers the stored error as an <see cref="AppError"/>, which is
    /// what a transport sent the first time.
    /// </summary>
    /// <typeparam name="TError">A declared error of the handler's result.</typeparam>
    public static AppError ReadDeclared<TError>(AppError error, JsonSerializerOptions options)
        where TError : IDeclaredError<TError> {
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(options);
        if (error.Data is not JsonElement stored || error.Code != TError.Code)
            return error;

        try {
            var declared = stored.Deserialize((JsonTypeInfo<TError>)options.GetTypeInfo(typeof(TError)));
            return declared is null ? error : error with { Data = declared };
        }
        catch (JsonException) {
            // A member was added as required, or changed its type. Failing here would fail every retry of the
            // request until the stored result expires.
            return error;
        }
    }
}
