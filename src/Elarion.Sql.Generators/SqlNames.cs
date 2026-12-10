using System.Text;

namespace Elarion.Sql.Generators;

/// <summary>
/// The names of tables, schemas and columns in the SQL the generator writes (ADR-0185). A name in <c>[SqlRecord]</c>,
/// <c>[SqlColumn]</c> and <c>[SqlArchive]</c>, and a name in the schema snapshot, is the identifier's real spelling:
/// <c>WorkspaceMembers</c> is the table PostgreSQL calls <c>"WorkspaceMembers"</c>. The SQL text names it bare when
/// PostgreSQL would fold the bare name to itself and it is no reserved word, else double-quoted, so that a schema in
/// lower-case snake_case gets the same text as before and any other name keeps its spelling. SQLite takes the same
/// quotes.
/// </summary>
internal static class SqlNames {
    // PostgreSQL's reserved key words and those it reserves for functions and types (Appendix C): neither may name a
    // column bare. The non-reserved key words (name, type, value, …) stay bare.
    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal) {
        "all", "analyse", "analyze", "and", "any", "array", "as", "asc", "asymmetric", "authorization", "binary", "both",
        "case", "cast", "check", "collate", "collation", "column", "concurrently", "constraint", "create", "cross",
        "current_catalog", "current_date", "current_role", "current_schema", "current_time", "current_timestamp",
        "current_user", "default", "deferrable", "desc", "distinct", "do", "else", "end", "except", "false", "fetch", "for",
        "foreign", "freeze", "from", "full", "grant", "group", "having", "ilike", "in", "initially", "inner", "intersect",
        "into", "is", "isnull", "join", "lateral", "leading", "left", "like", "limit", "localtime", "localtimestamp",
        "natural", "not", "notnull", "null", "offset", "on", "only", "or", "order", "outer", "overlaps", "placing",
        "primary", "references", "returning", "right", "select", "session_user", "similar", "some", "symmetric",
        "system_user", "table", "tablesample", "then", "to", "trailing", "true", "union", "unique", "user", "using",
        "variadic", "verbose", "when", "where", "window", "with"
    };

    /// <summary>
    /// Whether SQL can name <paramref name="name"/> bare: a lower-case identifier (<c>[a-z_][a-z0-9_$]*</c>) that
    /// PostgreSQL folds to itself, and no reserved word.
    /// </summary>
    public static bool IsBare(string name) {
        if (name.Length == 0 || !(name[0] is >= 'a' and <= 'z' or '_')) return false;

        foreach (var c in name)
            if (!(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '$'))
                return false;

        return !Reserved.Contains(name);
    }

    /// <summary>The identifier as SQL text: bare when it can be, else in double quotes with each quote doubled.</summary>
    public static string Quote(string name) {
        return IsBare(name) ? name : "\"" + name.Replace("\"", "\"\"") + "\"";
    }

    /// <summary>
    /// The real spelling of one identifier as an attribute gives it: the name as written, or the name inside the double
    /// quotes of one written quoted (<c>"\"Role\""</c> and <c>"Role"</c> are the same column).
    /// </summary>
    public static string Unquote(string written) {
        var text = written.Trim();
        return text.Length >= 2 && text[0] == '"' && text[text.Length - 1] == '"'
            ? text.Substring(1, text.Length - 2).Replace("\"\"", "\"")
            : text;
    }

    /// <summary>
    /// The real spelling of each part of a relation name as an attribute gives it: a dot outside double quotes separates
    /// the schema from the name, and each part is taken as written, quoted or not (<c>billing.Invoices</c>,
    /// <c>"Billing"."Invoices"</c>).
    /// </summary>
    public static List<string> Parts(string written) {
        var parts = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < written.Length; i++) {
            var c = written[i];
            if (c == '"') {
                if (quoted && i + 1 < written.Length && written[i + 1] == '"') {
                    current.Append('"');
                    i++;
                    continue;
                }

                quoted = !quoted;
                continue;
            }

            if (c == '.' && !quoted) {
                parts.Add(current.ToString().Trim());
                current.Clear();
                continue;
            }

            current.Append(c);
        }

        parts.Add(current.ToString().Trim());
        return parts;
    }

    /// <summary>A relation name as an attribute gives it, as SQL text: each part quoted when it needs to be.</summary>
    public static string Relation(string written) {
        return string.Join(".", Parts(written).Select(Quote));
    }

    /// <summary>A schema and a name in their real spelling, as SQL text.</summary>
    public static string Relation(string? schema, string name) {
        return schema is null ? Quote(name) : Quote(schema) + "." + Quote(name);
    }

    /// <summary>
    /// The name of the parameter that binds a column's value: the column's real spelling with every character that is not
    /// a letter, a digit or an underscore written as an underscore, so that it is a parameter name on every provider.
    /// <c>SqlParameterNames</c> in <c>Elarion.Sql</c> applies the same rule at run time.
    /// </summary>
    public static string Parameter(string name) {
        var plain = true;
        foreach (var c in name)
            if (!(char.IsLetterOrDigit(c) || c == '_')) {
                plain = false;
                break;
            }

        if (plain) return name;

        var builder = new StringBuilder(name.Length);
        foreach (var c in name) builder.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
        return builder.ToString();
    }

    /// <summary>
    /// The one of <paramref name="candidates"/> whose name is <paramref name="name"/>: the exact spelling, else the only one
    /// that differs from it in case alone; <see langword="default"/> for none, or for several that differ in case alone.
    /// </summary>
    public static T? Find<T>(IEnumerable<T> candidates, Func<T, string> nameOf, string name) where T : class {
        T? folded = null;
        var foldedCount = 0;
        foreach (var candidate in candidates) {
            var candidateName = nameOf(candidate);
            if (string.Equals(candidateName, name, StringComparison.Ordinal)) return candidate;

            if (!string.Equals(candidateName, name, StringComparison.OrdinalIgnoreCase)) continue;

            folded = candidate;
            foldedCount++;
        }

        return foldedCount == 1 ? folded : null;
    }
}
