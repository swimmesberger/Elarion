using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Elarion.Abstractions.Protection;

/// <summary>
/// The value of a protected column: the payload an <see cref="IColumnProtector"/> made of a plaintext, encrypted at rest
/// (spec 0056, ADR-0206). An EF Core entity or a SQL record declares a secret as a <see cref="ProtectedValue"/> property;
/// both tiers store it as a text column and never encrypt or decrypt it. The application makes one with
/// <see cref="IColumnProtector.Protect"/> and reads its plaintext with <see cref="IColumnProtector.Unprotect"/>, where it
/// needs it.
/// </summary>
/// <remarks>
/// <para>
/// No member answers a plaintext, and <see cref="ToString"/> answers a placeholder, so logging or serializing an entity
/// never writes a secret. Two values are equal when their payloads are, which is what EF Core's change tracking compares.
/// </para>
/// <para>
/// It is a storage type, for entities and SQL records; never put it in a request, a response or an event.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class Upstream {
///     public required Guid Id { get; init; }
///     public ProtectedValue? Secret { get; set; }
/// }
///
/// upstream.Secret = protector.Protect($"gateway.upstreams.secret/{upstream.Id}", request.ApiKey);
/// var apiKey = protector.Unprotect($"gateway.upstreams.secret/{upstream.Id}", upstream.Secret).Plaintext;
/// </code>
/// </example>
public sealed class ProtectedValue : IEquatable<ProtectedValue> {
    /// <summary>The character between the scheme and the payload in <see cref="Stored"/>.</summary>
    public const char SchemeSeparator = ':';

    /// <summary>What <see cref="ToString"/> answers.</summary>
    public const string Placeholder = "[protected]";

    private ProtectedValue(string stored, int separator) {
        Stored = stored;
        Scheme = stored[..separator];
    }

    /// <summary>
    /// The text the column stores: the protection scheme, <see cref="SchemeSeparator"/> and the URL-safe base64 payload
    /// (<c>aspnet-dp.v1:CfDJ8…</c>). Not a secret, but not meant for display either.
    /// </summary>
    [JsonIgnore]
    public string Stored { get; }

    /// <summary>The protection scheme that wrote the payload (<c>aspnet-dp.v1</c>), so a protector can tell its own.</summary>
    [JsonIgnore]
    public string Scheme { get; }

    /// <summary>
    /// Wraps a stored text read from a protected column. Called by the tiers' mapping code and by a migration step that
    /// moves payloads; an application makes a value with <see cref="IColumnProtector.Protect"/>.
    /// </summary>
    /// <param name="stored">The column's text.</param>
    /// <returns>The value.</returns>
    /// <exception cref="ArgumentException">
    /// The text is not of the stored form <c>scheme:payload</c> — for example a plaintext that was never protected. The
    /// message does not contain the text.
    /// </exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static ProtectedValue FromStored(string stored) {
        ArgumentNullException.ThrowIfNull(stored);
        var separator = SeparatorOf(stored);
        if (separator < 0)
            throw new ArgumentException(
                "The text is not a protected value: a protected column holds 'scheme:payload', never a plaintext. "
                + "Protect a plaintext with IColumnProtector.Protect.", nameof(stored));

        return new ProtectedValue(stored, separator);
    }

    /// <summary>Whether <paramref name="stored"/> is of the stored form <c>scheme:payload</c>.</summary>
    /// <param name="stored">A column's text.</param>
    /// <returns><see langword="true"/> when <see cref="FromStored"/> accepts it.</returns>
    public static bool IsStoredForm(string? stored) {
        return stored is not null && SeparatorOf(stored) >= 0;
    }

    // The scheme is lowercase letters, digits, '.' and '-', starting with a letter or digit; the payload is URL-safe
    // base64 without padding. A plaintext rarely has both shapes at once, so wrapping one by mistake fails here.
    private static int SeparatorOf(string stored) {
        var separator = stored.IndexOf(SchemeSeparator);
        if (separator <= 0 || separator == stored.Length - 1)
            return -1;

        if (!IsSchemeStart(stored[0]))
            return -1;

        for (var i = 1; i < separator; i++)
            if (!IsSchemeStart(stored[i]) && stored[i] is not ('.' or '-'))
                return -1;

        for (var i = separator + 1; i < stored.Length; i++)
            if (!char.IsAsciiLetterOrDigit(stored[i]) && stored[i] is not ('-' or '_'))
                return -1;

        return separator;
    }

    private static bool IsSchemeStart(char c) {
        return char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c);
    }

    /// <inheritdoc />
    public bool Equals(ProtectedValue? other) {
        return other is not null && string.Equals(Stored, other.Stored, StringComparison.Ordinal);
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) {
        return obj is ProtectedValue other && Equals(other);
    }

    /// <inheritdoc />
    public override int GetHashCode() {
        return StringComparer.Ordinal.GetHashCode(Stored);
    }

    /// <summary>Answers <see cref="Placeholder"/>, never the payload.</summary>
    public override string ToString() {
        return Placeholder;
    }

    /// <summary>Whether two values hold the same payload.</summary>
    public static bool operator ==(ProtectedValue? left, ProtectedValue? right) {
        return left is null ? right is null : left.Equals(right);
    }

    /// <summary>Whether two values hold different payloads.</summary>
    public static bool operator !=(ProtectedValue? left, ProtectedValue? right) {
        return !(left == right);
    }
}
