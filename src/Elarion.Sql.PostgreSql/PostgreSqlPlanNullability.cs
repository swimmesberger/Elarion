using System.Text.Json;
using System.Text.RegularExpressions;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// The nullability of each output column of a query, read from its <c>EXPLAIN (VERBOSE, FORMAT JSON)</c> plan
/// (ADR-0178): <see langword="false"/> only when the plan proves the column never holds <c>NULL</c>,
/// <see langword="true"/> when it proves the column can, and <see langword="null"/> when it proves neither. <c>db
/// snapshot</c> derives a view's columns from the plan of <c>SELECT * FROM</c> the view, in which the planner has
/// expanded every view the definition reads.
/// </summary>
/// <remarks>
/// <para>
/// A root output written <c>alias.column</c> reads a table's column as it is when the alias is a relation scan: it can be
/// NULL when the scan is on the nullable side of an outer join (ADR-0176), and otherwise as the relation declares it,
/// which the caller answers (a materialized view's column by its own derivation). An alias that is no relation scan (a
/// subquery the planner kept, a CTE, a function, <c>VALUES</c>), that names two scans, or whose scan is a member of an
/// append (<c>UNION</c>, inheritance, partitions, a custom scan), where the output names the first member's column for
/// every member's, is not known; nor is any column under <c>GROUPING SETS</c>, which nulls its grouping columns.
/// </para>
/// <para>
/// An expression the root computes is known for a few forms only: a literal (<c>NULL</c> can be NULL, any other cannot),
/// <c>count(…)</c>, <c>row_number()</c>, <c>rank()</c>, <c>dense_rank()</c>, <c>percent_rank()</c> and
/// <c>cume_dist()</c> computed by an aggregate or window node at the root, <c>COALESCE</c> with an argument that cannot
/// be NULL, and a cast of a known column or literal. Anything else, an expression computed below the root (written in
/// parentheses) among it, is not known.
/// </para>
/// </remarks>
internal sealed partial class PostgreSqlPlanNullability {
    private static readonly string[] AggregateForms = ["count", "row_number", "rank", "dense_rank", "percent_rank", "cume_dist"];

    private readonly Dictionary<string, Scan?> _aliases = new(StringComparer.Ordinal);
    private readonly List<string?>? _output;
    private readonly string? _rootType;
    private bool _groupingSets;

    private PostgreSqlPlanNullability(JsonElement root) {
        _rootType = root.TryGetProperty("Node Type", out var type) ? type.GetString() : null;
        if (root.TryGetProperty("Output", out var output) && output.ValueKind == JsonValueKind.Array)
            _output = [.. output.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null)];
        Walk(root, false, false);
    }

    /// <summary>The relations the plan scans whose columns its output may read as they are.</summary>
    public IReadOnlyList<(string Schema, string Relation)> Relations =>
        [.. _aliases.Values.OfType<Scan>().Select(s => (s.Schema, s.Relation)).Distinct()];

    /// <summary>Reads a plan; <see langword="null"/> when the text is not one.</summary>
    public static PostgreSqlPlanNullability? Parse(string planJson) {
        using var document = JsonDocument.Parse(planJson);
        return document.RootElement.ValueKind == JsonValueKind.Array && document.RootElement.GetArrayLength() > 0
               && document.RootElement[0].TryGetProperty("Plan", out var root)
            ? new PostgreSqlPlanNullability(root)
            : null;
    }

    /// <summary>
    /// The nullability of the first <paramref name="count"/> output columns; <paramref name="declared"/> answers for the
    /// column of a scanned relation (schema, relation, column) read as it is.
    /// </summary>
    public bool?[] Columns(int count, Func<string, string, string, bool?> declared) {
        var columns = new bool?[count];
        if (_output is null) return columns;

        for (var i = 0; i < count && i < _output.Count; i++)
            if (_output[i] is { } expression)
                columns[i] = Evaluate(expression.Trim(), declared);

        return columns;
    }

    private void Walk(JsonElement node, bool nullableSide, bool member) {
        var type = node.TryGetProperty("Node Type", out var t) ? t.GetString() : null;
        if (node.TryGetProperty("Alias", out var aliasElement) && aliasElement.GetString() is { } alias) {
            var scan = !member && type != "Custom Scan"
                                && node.TryGetProperty("Relation Name", out var relation) && relation.GetString() is { } relationName
                                && node.TryGetProperty("Schema", out var schema) && schema.GetString() is { } schemaName
                ? new Scan(schemaName, relationName, nullableSide)
                : null;
            // An alias that names two scans is not known.
            _aliases[alias] = _aliases.ContainsKey(alias) ? null : scan;
        }

        if (node.TryGetProperty("Grouping Sets", out _)) _groupingSets = true;
        if (!node.TryGetProperty("Plans", out var plans)) return;

        var join = node.TryGetProperty("Join Type", out var j) ? j.GetString() : null;
        var appends = type is "Append" or "Merge Append" or "Recursive Union" or "SetOp" or "Custom Scan";
        foreach (var child in plans.EnumerateArray()) {
            var relationship = child.TryGetProperty("Parent Relationship", out var r) ? r.GetString() : null;
            var side = (join, relationship) switch {
                ("Left", "Inner") or ("Right", "Outer") or ("Full", "Inner" or "Outer") => true,
                _ => false
            };
            Walk(child, nullableSide || side,
                member || appends || relationship is "Member" or "InitPlan" or "SubPlan");
        }
    }

    private bool? Evaluate(string expression, Func<string, string, string, bool?> declared) {
        if (ColumnReference().Match(expression) is { Success: true } reference) {
            if (_groupingSets) return null;
            if (!_aliases.TryGetValue(Unquote(reference.Groups["alias"].Value), out var scan) || scan is null) return null;

            return scan.NullableSide ? true : declared(scan.Schema, scan.Relation, Unquote(reference.Groups["column"].Value));
        }

        if (NullLiteral().IsMatch(expression)) return true;
        if (Literal().IsMatch(expression)) return false;
        if (_rootType is "Aggregate" or "WindowAgg" && AggregateForms.Any(name => IsNonNullCall(expression, name))) return false;

        if (expression.StartsWith("COALESCE(", StringComparison.Ordinal)
            && Close(expression, "COALESCE".Length) == expression.Length - 1) {
            var arguments = Arguments(expression.Substring("COALESCE(".Length, expression.Length - "COALESCE(".Length - 1));
            var values = arguments.Select(argument => Evaluate(argument, declared)).ToList();
            return values.Contains(false) ? false : values.Count == 1 ? values[0] : null;
        }

        // A cast keeps its argument's nullability: (alias.column)::integer.
        if (expression.StartsWith('(') && Close(expression, 0) is var close and > 0
                                       && CastSuffix().IsMatch(expression.Substring(close + 1)))
            return Evaluate(expression.Substring(1, close - 1).Trim(), declared);

        return null;
    }

    /// <summary>
    /// Whether <paramref name="expression"/> is one call of <paramref name="name"/>, with an optional <c>FILTER</c> and
    /// window, and nothing after it: <c>count(*)</c>, <c>count(x) FILTER (WHERE …)</c>, <c>row_number() OVER w1</c>.
    /// </summary>
    private static bool IsNonNullCall(string expression, string name) {
        if (!expression.StartsWith(name + "(", StringComparison.Ordinal)) return false;

        var close = Close(expression, name.Length);
        if (close < 0) return false;

        var rest = expression.Substring(close + 1);
        if (rest.StartsWith(" FILTER (", StringComparison.Ordinal)) {
            var filter = Close(rest, " FILTER ".Length);
            if (filter < 0) return false;

            rest = rest.Substring(filter + 1);
        }

        if (rest.Length == 0) return true;
        if (!rest.StartsWith(" OVER ", StringComparison.Ordinal)) return false;

        var window = rest.Substring(" OVER ".Length);
        return WindowName().IsMatch(window) || (window.StartsWith('(') && Close(window, 0) == window.Length - 1);
    }

    /// <summary>The position of the parenthesis that closes the one at <paramref name="open"/>; -1 when there is none.</summary>
    private static int Close(string text, int open) {
        if (open >= text.Length || text[open] != '(') return -1;

        var depth = 0;
        for (var i = open; i < text.Length; i++) {
            var c = text[i];
            if (c is '\'' or '"') {
                i = SkipQuoted(text, i);
                if (i < 0) return -1;

                continue;
            }

            if (c == '(') depth++;
            else if (c == ')' && --depth == 0) return i;
        }

        return -1;
    }

    /// <summary>The arguments of a call, split at the commas outside parentheses and quotes.</summary>
    private static List<string> Arguments(string text) {
        var arguments = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < text.Length; i++) {
            var c = text[i];
            if (c is '\'' or '"') {
                i = SkipQuoted(text, i);
                if (i < 0) return [text];

                continue;
            }

            if (c is '(' or '[') depth++;
            else if (c is ')' or ']') depth--;
            else if (c == ',' && depth == 0) {
                arguments.Add(text.Substring(start, i - start).Trim());
                start = i + 1;
            }
        }

        arguments.Add(text.Substring(start).Trim());
        return arguments;
    }

    // The position of the quote that closes the one at start, a doubled quote inside it skipped; -1 when there is none.
    private static int SkipQuoted(string text, int start) {
        var quote = text[start];
        for (var i = start + 1; i < text.Length; i++) {
            if (text[i] != quote) continue;
            if (i + 1 < text.Length && text[i + 1] == quote) {
                i++;
                continue;
            }

            return i;
        }

        return -1;
    }

    private static string Unquote(string identifier) {
        return identifier.Length > 1 && identifier[0] == '"'
            ? identifier[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal)
            : identifier;
    }

    private sealed record Scan(string Schema, string Relation, bool NullableSide);

    // alias.column, each a plain or a quoted identifier: the plan's output of a column read as it is.
    [GeneratedRegex("""^(?<alias>[A-Za-z_][A-Za-z0-9_$]*|"(?:[^"]|"")+")\.(?<column>[A-Za-z_][A-Za-z0-9_$]*|"(?:[^"]|"")+")$""")]
    private static partial Regex ColumnReference();

    private const string TypeName = """(?:[A-Za-z_][A-Za-z0-9_$ .]*|"(?:[^"]|"")+"(?:\.(?:[A-Za-z_][A-Za-z0-9_$]*|"(?:[^"]|"")+"))?)(?:\(\d+(?:,\s*\d+)?\))?(?:\[\])*""";

    [GeneratedRegex("^NULL(?:::" + TypeName + ")?$")]
    private static partial Regex NullLiteral();

    // A string with an optional cast, a number, or a boolean: never NULL.
    [GeneratedRegex("^(?:E?'(?:[^']|'')*'(?:::" + TypeName + ")?|[-+]?[0-9]+(?:\\.[0-9]+)?(?:[eE][-+]?[0-9]+)?|true|false)$")]
    private static partial Regex Literal();

    [GeneratedRegex("^::" + TypeName + "$")]
    private static partial Regex CastSuffix();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_$]*$")]
    private static partial Regex WindowName();
}
