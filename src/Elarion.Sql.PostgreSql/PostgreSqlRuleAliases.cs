using System.Text;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// The range table entries of a rewrite rule's node tree (<c>pg_rewrite.ev_action</c>) by alias, each with the names
/// of its columns (<c>:eref {ALIAS :aliasname s :colnames ("person" "total")}</c>): the names a plan's
/// <c>Subquery Scan</c> gives the columns of its subquery, which EXPLAIN does not print (ADR-0183).
/// </summary>
/// <remarks>
/// The tree is PostgreSQL's <c>nodeToString</c> text: a token escapes a space, a parenthesis, a brace, a backslash and a
/// leading quote with a backslash; a string is a token in double quotes; <c>&lt;&gt;</c> is an empty name or list.
/// </remarks>
internal static class PostgreSqlRuleAliases {
    private const string Marker = ":eref {ALIAS :aliasname ";
    private const string Columns = ":colnames ";

    /// <summary>Every <c>:eref</c> of the tree, in order; one it cannot read is left out.</summary>
    public static IEnumerable<(string Alias, IReadOnlyList<string> Columns)> Read(string tree) {
        var at = 0;
        while ((at = tree.IndexOf(Marker, at, StringComparison.Ordinal)) >= 0) {
            at += Marker.Length;
            var alias = Token(tree, ref at);
            if (alias is null || !Skip(tree, ref at, " " + Columns)) continue;

            var columns = List(tree, ref at);
            if (columns is not null) yield return (alias, columns);
        }
    }

    // A bare token, up to an unescaped space, parenthesis or brace; null for <>.
    private static string? Token(string text, ref int at) {
        var token = new StringBuilder();
        while (at < text.Length && text[at] is not (' ' or '(' or ')' or '{' or '}')) {
            if (text[at] == '\\' && at + 1 < text.Length) at++;
            token.Append(text[at++]);
        }

        var value = token.ToString();
        return value is "" or "<>" ? null : value;
    }

    private static List<string>? List(string text, ref int at) {
        if (Skip(text, ref at, "<>")) return [];
        if (!Skip(text, ref at, "(")) return null;

        var list = new List<string>();
        while (at < text.Length) {
            if (text[at] == ' ') {
                at++;
                continue;
            }

            if (text[at] == ')') return list;
            if (text[at] != '"' || String(text, ref at) is not { } value) return null;

            list.Add(value);
        }

        return null;
    }

    // A quoted string: a backslash takes the next character as it is, a quote before a space or ')' ends it.
    private static string? String(string text, ref int at) {
        at++;
        var value = new StringBuilder();
        while (at < text.Length) {
            var c = text[at];
            if (c == '\\' && at + 1 < text.Length) {
                value.Append(text[at + 1]);
                at += 2;
                continue;
            }

            if (c == '"' && (at + 1 == text.Length || text[at + 1] is ' ' or ')')) {
                at++;
                return value.ToString();
            }

            value.Append(c);
            at++;
        }

        return null;
    }

    private static bool Skip(string text, ref int at, string expected) {
        if (string.CompareOrdinal(text, at, expected, 0, expected.Length) != 0) return false;

        at += expected.Length;
        return true;
    }
}
