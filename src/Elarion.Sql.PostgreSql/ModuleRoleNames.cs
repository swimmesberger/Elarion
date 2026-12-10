using System.Security.Cryptography;
using System.Text;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// The names of the database roles of an application that enforces module boundaries (ADR-0172). Roles are global to a
/// PostgreSQL cluster, so each name starts with the application's prefix (its login by default): two applications on one
/// server, each with its own login, never share a role. A module's role is <c>{prefix}_{schema}</c>; the application's
/// role is <c>{prefix}$app</c>, whose <c>$</c> no module schema (a plain identifier) can contain, so the two never
/// collide. A name longer than PostgreSQL's 63 bytes keeps its first bytes and ends in <c>_</c> and eight hex digits of
/// the SHA-256 of the whole name, so it stays unique and stable.
/// </summary>
internal static class ModuleRoleNames {
    /// <summary>The longest name PostgreSQL keeps (NAMEDATALEN - 1 bytes); a longer one is truncated silently.</summary>
    internal const int MaxNameBytes = 63;

    private const int HashHexDigits = 8;

    /// <summary>The role of the module whose stream keeps its history in <paramref name="schema"/>.</summary>
    public static string Module(string prefix, string schema) {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        return Fit(prefix + "_" + schema);
    }

    /// <summary>The application's role: the owner of the application's stream and of the framework's stores.</summary>
    public static string Application(string prefix) {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        return Fit(prefix + "$app");
    }

    /// <summary>A role name as a quoted SQL identifier.</summary>
    public static string Quote(string name) {
        return '"' + name.Replace("\"", "\"\"", StringComparison.Ordinal) + '"';
    }

    /// <summary>
    /// <paramref name="name"/> when it fits in <see cref="MaxNameBytes"/> UTF-8 bytes; otherwise its longest prefix of
    /// whole characters that leaves room for <c>_</c> and the hash, then <c>_</c> and the hash.
    /// </summary>
    internal static string Fit(string name) {
        if (Encoding.UTF8.GetByteCount(name) <= MaxNameBytes) return name;

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..HashHexDigits];
        var budget = MaxNameBytes - 1 - HashHexDigits;
        var kept = new StringBuilder();
        var bytes = 0;
        foreach (var rune in name.EnumerateRunes()) {
            var length = rune.Utf8SequenceLength;
            if (bytes + length > budget) break;

            kept.Append(rune.ToString());
            bytes += length;
        }

        return kept.Append('_').Append(hash).ToString();
    }
}
