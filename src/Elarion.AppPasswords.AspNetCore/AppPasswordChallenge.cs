using System.Buffers;
using System.Text;

namespace Elarion.AppPasswords.AspNetCore;

/// <summary>
/// One challenge of a <c>401</c> answer (RFC 9110 §11.6.1): an authentication scheme with parameters, written as one
/// <c>WWW-Authenticate</c> header. Every value is written as a quoted string, so text from the request cannot end the value or
/// add a parameter.
/// </summary>
/// <example>
/// <code>
/// new AppPasswordChallenge("Bearer") { Parameters = { ["realm"] = "https://example.com/token", ["service"] = "example.com" } }
/// // Bearer realm="https://example.com/token", service="example.com"
/// </code>
/// </example>
public sealed class AppPasswordChallenge {
    // RFC 9110 §5.6.2: the characters of a token, which a scheme, a parameter name and a header name are.
    private static readonly SearchValues<char> TokenCharacters = SearchValues.Create(
        "!#$%&'*+-.^_`|~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz");

    /// <summary>Creates a challenge without parameters.</summary>
    /// <param name="scheme">The authentication scheme, such as <c>Bearer</c> or <c>Basic</c>.</param>
    /// <exception cref="ArgumentException"><paramref name="scheme"/> is no HTTP token.</exception>
    public AppPasswordChallenge(string scheme) {
        if (!IsToken(scheme))
            throw new ArgumentException($"'{scheme}' is not the name of an authentication scheme.", nameof(scheme));
        Scheme = scheme;
    }

    /// <summary>The authentication scheme, such as <c>Bearer</c> or <c>Basic</c>.</summary>
    public string Scheme { get; }

    /// <summary>
    /// The parameters in the order they are written, by name without regard to case. A character outside printable ASCII is
    /// written as <c>?</c>.
    /// </summary>
    public OrderedDictionary<string, string> Parameters { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The value of the header.</summary>
    /// <exception cref="InvalidOperationException">A parameter's name is no HTTP token.</exception>
    public override string ToString() {
        if (Parameters.Count == 0) return Scheme;
        var text = new StringBuilder(Scheme);
        var separator = " ";
        foreach (var (name, value) in Parameters) {
            if (!IsToken(name))
                throw new InvalidOperationException($"'{name}' is not the name of a challenge parameter.");
            text.Append(separator).Append(name).Append("=\"");
            foreach (var c in value ?? "") {
                if (c is '"' or '\\') text.Append('\\');
                // The server refuses a header with other characters, which would answer 500 instead of 401.
                text.Append(c is >= ' ' and <= '~' ? c : '?');
            }

            text.Append('"');
            separator = ", ";
        }

        return text.ToString();
    }

    /// <summary>Whether <paramref name="text"/> is an HTTP token.</summary>
    internal static bool IsToken(string? text) {
        return !string.IsNullOrEmpty(text) && !text.AsSpan().ContainsAnyExcept(TokenCharacters);
    }
}
