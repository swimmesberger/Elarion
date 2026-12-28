using System.Text;
using System.Text.Json;

namespace Elarion.Abstractions.Contracts;

/// <summary>
/// A stored payload this build cannot read (ADR-0315). Its message says which type and which member it was, and its stack where
/// the read failed, but neither has anything of the payload, so it may be logged, stored and shown.
/// </summary>
/// <remarks>
/// The exception a read threw is not the <see cref="Exception.InnerException"/>: the message of one may quote a value, and the
/// path of a <see cref="JsonException"/> has the keys of dictionaries.
/// </remarks>
public sealed class UnreadablePayloadException : Exception {
    private readonly string? _stack;

    /// <summary>Creates one with a text of its own.</summary>
    /// <param name="message">Why the payload cannot be read, without anything of it.</param>
    public UnreadablePayloadException(string message) : base(message) {
    }

    private UnreadablePayloadException(string message, Exception cause) : base(message) {
        _stack = StackOf(cause);
    }

    /// <summary>Where the read failed, with the type of what was thrown there.</summary>
    public override string? StackTrace => _stack ?? base.StackTrace;

    /// <summary>What <paramref name="cause"/> says of a payload without anything of it.</summary>
    /// <param name="cause">What reading the payload threw. One of this type is answered as it is.</param>
    /// <param name="type">The type it was read as, or <see langword="null"/> when that is not known.</param>
    /// <param name="options">The options it was read with, whose metadata says which names of a path are members.</param>
    public static UnreadablePayloadException Of(Exception cause, Type? type, JsonSerializerOptions? options) {
        ArgumentNullException.ThrowIfNull(cause);
        return cause as UnreadablePayloadException
               ?? new UnreadablePayloadException(UnreadableValue.Describe(cause, type, options), cause);
    }

    /// <summary>
    /// Reads <paramref name="json"/> as <paramref name="type"/> and answers why that fails, or <see langword="null"/> when it does
    /// not: what an <see cref="IStoredContracts"/> says of a row as <see cref="StoredContractRows.Error"/>.
    /// </summary>
    /// <param name="json">The stored payload.</param>
    /// <param name="type">The type this build reads it as.</param>
    /// <param name="options">The options it is read with, usually those of <c>IElarionJsonSerialization</c>.</param>
    public static UnreadablePayloadException? Check(string json, Type type, JsonSerializerOptions options) {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(options);
        try {
            JsonSerializer.Deserialize(json, options.GetTypeInfo(type));
            return null;
        }
        catch (Exception ex) {
            // Whatever it throws: a constructor of the type may refuse a value with an exception of its own.
            return Of(ex, type, options);
        }
    }

    private static string StackOf(Exception cause) {
        var text = new StringBuilder();
        for (var at = cause; at is not null; at = at.InnerException)
            text.Append(text.Length == 0 ? "" : "\n").Append("   ").Append(at.GetType().FullName).Append(':')
                .Append(at.StackTrace is { Length: > 0 } stack ? $"\n{stack}" : "");

        return text.ToString();
    }
}
