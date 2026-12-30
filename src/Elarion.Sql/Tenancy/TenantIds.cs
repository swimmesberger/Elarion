using System.Text.RegularExpressions;

namespace Elarion.Sql.Tenancy;

/// <summary>The rule for a tenant's id, which names its database or its file (ADR-0160).</summary>
public static partial class TenantIds {
    /// <summary>The longest id.</summary>
    public const int MaxLength = 40;

    /// <summary>
    /// Whether <paramref name="tenantId"/> is a valid tenant id: lowercase ASCII letters, digits, <c>-</c> and <c>_</c>,
    /// starting with a letter or a digit, at most <see cref="MaxLength"/> characters. It becomes part of a database name
    /// or a file name, so nothing else is accepted; and it stays in the catalog after erasure, so it should not be
    /// personal data.
    /// </summary>
    public static bool IsValid(string? tenantId) {
        return tenantId is not null && Pattern().IsMatch(tenantId);
    }

    /// <summary>Throws when <paramref name="tenantId"/> is not a valid tenant id.</summary>
    /// <exception cref="ArgumentException">The id is not valid.</exception>
    public static void Validate(string tenantId) {
        if (!IsValid(tenantId))
            throw new ArgumentException(
                $"'{tenantId}' is not a valid tenant id: use lowercase letters, digits, '-' and '_', starting with a " +
                $"letter or a digit, at most {MaxLength} characters.", nameof(tenantId));
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,39}$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
