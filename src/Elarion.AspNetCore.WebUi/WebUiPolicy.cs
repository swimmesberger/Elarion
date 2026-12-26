using System.Buffers;

namespace Elarion.AspNetCore.WebUi;

/// <summary>Writes the directives of <see cref="ElarionWebUiOptions.ContentSecurityPolicy"/> as one header.</summary>
internal static class WebUiPolicy {
    private static readonly SearchValues<char> Name =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-");

    /// <summary>The header's value; <see langword="null"/> when no directive is left.</summary>
    /// <exception cref="ArgumentException">
    /// A directive would end early or start another one, which would weaken the policy without a word.
    /// </exception>
    public static string? HeaderOf(IDictionary<string, string> directives) {
        if (directives.Count == 0) return null;

        foreach (var (name, value) in directives) {
            if (name.Length == 0 || name.AsSpan().ContainsAnyExcept(Name))
                throw new ArgumentException($"'{name}' is no name of a content security policy directive.", nameof(directives));

            if (value is null || value.AsSpan().ContainsAnyExceptInRange(' ', '~') || value.AsSpan().ContainsAny(';', ','))
                throw new ArgumentException(
                    $"The content security policy directive '{name}' holds a character that ends it: separate its sources with "
                    + "spaces, and write a semicolon or a comma of an address as %3B or %2C.", nameof(directives));
        }

        return string.Join("; ", directives.Select(static directive => $"{directive.Key} {directive.Value}".TrimEnd()));
    }
}
