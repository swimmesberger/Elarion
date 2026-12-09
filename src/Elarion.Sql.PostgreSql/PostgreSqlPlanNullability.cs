using System.Text.Json;
using System.Text.RegularExpressions;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// The nullability of each output column of a query, read from its <c>EXPLAIN (VERBOSE, FORMAT JSON)</c> plan
/// (ADR-0178, ADR-0183): <see langword="false"/> only when the plan proves the column never holds <c>NULL</c>,
/// <see langword="true"/> when it proves the column can, and <see langword="null"/> when it proves neither. <c>db
/// snapshot</c> derives a view's columns from the plan of <c>SELECT * FROM</c> the view, in which the planner has
/// expanded every view the definition reads.
/// </summary>
/// <remarks>
/// <para>
/// Each node's output is followed down to where it is computed. An output a node computes itself is evaluated there;
/// one it passes up from an input is written as the input writes it, <c>alias.column</c> for a column, the input's
/// expression in parentheses for anything else, and has the input's nullability, or can be NULL when the input is the
/// nullable side of the node's outer join (ADR-0176). A relation scan answers for its relation's column as the relation
/// declares it, which the caller answers (a materialized view's column by its own derivation).
/// </para>
/// <para>
/// An <c>Append</c> or <c>Merge Append</c> (a <c>UNION ALL</c>, a <c>UNION</c> under its <c>Unique</c> or
/// <c>Aggregate</c>, partitions, inheritance) has no output of its own: its parent names the first member's, and a
/// column is non-null when it is in every member, can be NULL when it can in one, and is not known otherwise; under a
/// <c>SetOp</c> (<c>INTERSECT</c>, <c>EXCEPT</c>), whose rows come from one side, only non-null is kept. A
/// <c>Subquery Scan</c> names its subquery's columns, which the plan does not list: the caller hands their names per
/// alias, and a column is read off the subquery's output at its position; an alias the caller does not know, or knows
/// with two different column lists, is not known. A CTE, a function, <c>VALUES</c>, a custom scan (TimescaleDB's) and
/// every column under <c>GROUPING SETS</c>, which nulls its grouping columns, are not known.
/// </para>
/// <para>
/// An expression is known for a few forms only: a literal (<c>NULL</c> can be NULL, any other cannot),
/// <c>count(…)</c>, <c>row_number()</c>, <c>rank()</c>, <c>dense_rank()</c>, <c>percent_rank()</c> and
/// <c>cume_dist()</c> computed by an aggregate or window node, <c>COALESCE</c> with an argument that cannot be NULL, and
/// a cast of a known column or literal. Anything else is not known.
/// </para>
/// </remarks>
internal sealed partial class PostgreSqlPlanNullability {
    private static readonly string[] AggregateForms = ["count", "row_number", "rank", "dense_rank", "percent_rank", "cume_dist"];

    private readonly Node _root;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<IReadOnlyList<string>>> _subqueries;
    private Func<string, string, string, bool?> _declared = (_, _, _) => null;

    private PostgreSqlPlanNullability(JsonElement root,
        IReadOnlyDictionary<string, IReadOnlyList<IReadOnlyList<string>>>? subqueries) {
        _root = Node.Read(root);
        _subqueries = subqueries ?? new Dictionary<string, IReadOnlyList<IReadOnlyList<string>>>();
    }

    /// <summary>The relations the plan scans whose columns its output may read as they are.</summary>
    public IReadOnlyList<(string Schema, string Relation)> Relations =>
        [.. _root.Descendants().Where(n => n.IsRelationScan).Select(n => (n.Schema!, n.Relation!)).Distinct()];

    /// <summary>
    /// Reads a plan; <see langword="null"/> when the text is not one. <paramref name="subqueries"/> names the columns of
    /// each subquery the plan may scan, by its alias as the plan writes it; a plan whose subqueries are not all named
    /// leaves their columns unknown.
    /// </summary>
    public static PostgreSqlPlanNullability? Parse(string planJson,
        IReadOnlyDictionary<string, IReadOnlyList<IReadOnlyList<string>>>? subqueries = null) {
        using var document = JsonDocument.Parse(planJson);
        return document.RootElement.ValueKind == JsonValueKind.Array && document.RootElement.GetArrayLength() > 0
               && document.RootElement[0].TryGetProperty("Plan", out var root)
            ? new PostgreSqlPlanNullability(root, subqueries)
            : null;
    }

    /// <summary>
    /// The nullability of the first <paramref name="count"/> output columns; <paramref name="declared"/> answers for the
    /// column of a scanned relation (schema, relation, column) read as it is.
    /// </summary>
    public bool?[] Columns(int count, Func<string, string, string, bool?> declared) {
        _declared = declared;
        var columns = new bool?[count];
        for (var i = 0; i < count; i++)
            columns[i] = Column(_root, i);

        return columns;
    }

    /// <summary>The nullability of a node's output column at <paramref name="position"/>.</summary>
    private bool? Column(Node node, int position) {
        if (node.Output is { } output)
            return position < output.Count && output[position] is { } expression ? Evaluate(node, expression.Trim()) : null;

        // An append projects nothing: its column is its members' column at the same position. Another node that writes
        // no output passes its one input's up.
        if (node.IsAppend) return Combine(node.Members.Select(member => Column(member, position)));

        return node.PassThrough is { } input ? Column(input, position) : null;
    }

    private bool? Evaluate(Node node, string expression) {
        if (ColumnReference().Match(expression) is { Success: true } reference) {
            var alias = Unquote(reference.Groups["alias"].Value);
            var column = Unquote(reference.Groups["column"].Value);
            if (node.Alias == alias) {
                if (node.IsRelationScan) return _declared(node.Schema!, node.Relation!, column);

                return node.Type == "Subquery Scan" ? SubqueryColumn(node, alias, column) : null;
            }

            return FromInputs(node, expression);
        }

        if (NullLiteral().IsMatch(expression)) return true;
        if (Literal().IsMatch(expression)) return false;
        if (node.Type is "Aggregate" or "WindowAgg" && AggregateForms.Any(name => IsNonNullCall(expression, name))) return false;

        if (expression.StartsWith("COALESCE(", StringComparison.Ordinal)
            && Close(expression, "COALESCE".Length) == expression.Length - 1) {
            var arguments = Arguments(expression.Substring("COALESCE(".Length, expression.Length - "COALESCE(".Length - 1));
            var values = arguments.Select(argument => Evaluate(node, argument)).ToList();
            return values.Contains(false) ? false : values.Count == 1 ? values[0] : null;
        }

        if (expression.StartsWith('(') && Close(expression, 0) is var close and > 0) {
            // A cast keeps its argument's nullability: (alias.column)::integer.
            if (CastSuffix().IsMatch(expression.Substring(close + 1)))
                return Evaluate(node, expression.Substring(1, close - 1).Trim());

            // An expression an input computed, which the node passes up in parentheses, (count(*)), and its parent in the
            // same parentheses again; or a cast of an input's column the node computes, which it writes in parentheses
            // too: (("*SELECT* 1".amount)::numeric) over an append whose members' types differ.
            if (close == expression.Length - 1) {
                var inner = expression.Substring(1, close - 1).Trim();
                if (FromInputs(node, inner, expression) is var (found, value) && found) return value;

                return CastOfColumn(inner) is { } column ? Evaluate(node, column) : null;
            }
        }

        return null;
    }

    // The column a cast of a column reference casts, (alias.column)::type; null for anything else.
    private static string? CastOfColumn(string expression) {
        if (!expression.StartsWith('(') || Close(expression, 0) is not (var close and > 0)
            || !CastSuffix().IsMatch(expression.Substring(close + 1)))
            return null;

        var column = expression.Substring(1, close - 1).Trim();
        return ColumnReference().IsMatch(column) ? column : null;
    }

    private bool? FromInputs(Node node, string expression) {
        return FromInputs(node, expression, null).Value;
    }

    /// <summary>
    /// The nullability of what the node's inputs output as <paramref name="expression"/> (or as
    /// <paramref name="written"/>): the input's, or can be NULL when the input is the nullable side of the node's outer
    /// join; not known when no input outputs it, or two disagree. <c>Found</c> says whether an input outputs it.
    /// </summary>
    private (bool Found, bool? Value) FromInputs(Node node, string expression, string? written) {
        // A custom scan's inputs are its own business; GROUPING SETS null the grouping columns they pass up.
        if (node.Type == "Custom Scan" || node.GroupingSets) return (true, null);

        var found = false;
        bool? result = null;
        foreach (var input in node.Inputs) {
            var outputs = input.Outputs;
            for (var position = 0; position < outputs.Count; position++) {
                var output = outputs[position]?.Trim();
                if (output != expression && (written is null || output != written)) continue;

                var value = node.IsNullableSide(input) ? true : Column(input, position);
                if (node.Type == "SetOp" && value == true) value = null;
                if (found && result != value) return (true, null);

                found = true;
                result = value;
            }
        }

        return (found, result);
    }

    /// <summary>A column of a kept subquery, read off the subquery's output at the position its name has.</summary>
    private bool? SubqueryColumn(Node node, string alias, string column) {
        var subquery = node.Inputs.FirstOrDefault();
        if (subquery is null || ColumnsOf(alias) is not { } columns) return null;

        var position = columns.IndexOf(column);
        return position >= 0 && columns.LastIndexOf(column) == position ? Column(subquery, position) : null;
    }

    /// <summary>
    /// The columns of the subquery an alias names, when the caller named them once, or always alike; an alias the plan
    /// made unique (<c>s_1</c>) is looked up by its own name and by the name it was made from.
    /// </summary>
    private List<string>? ColumnsOf(string alias) {
        var candidates = new List<IReadOnlyList<string>>();
        if (_subqueries.TryGetValue(alias, out var exact)) candidates.AddRange(exact);
        if (UniqueSuffix().Match(alias) is { Success: true } suffix
            && _subqueries.TryGetValue(alias.Substring(0, suffix.Index), out var made))
            candidates.AddRange(made);

        if (candidates.Count == 0) return null;

        var first = candidates[0];
        return candidates.All(c => c.SequenceEqual(first, StringComparer.Ordinal)) ? [.. first] : null;
    }

    private static bool? Combine(IEnumerable<bool?> members) {
        var any = false;
        var allNonNull = true;
        var nullable = false;
        foreach (var member in members) {
            any = true;
            if (member == true) nullable = true;
            if (member != false) allNonNull = false;
        }

        return !any ? null : nullable ? true : allNonNull ? false : null;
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

    /// <summary>A node of the plan, with what the walk needs of it.</summary>
    private sealed class Node {
        public string? Type { get; private init; }

        public string? Alias { get; private init; }

        public string? Schema { get; private init; }

        public string? Relation { get; private init; }

        public string? Join { get; private init; }

        public string? Relationship { get; private init; }

        public List<string?>? Output { get; private init; }

        public bool GroupingSets { get; private init; }

        public List<Node> Children { get; } = [];

        /// <summary>A scan of a relation (a table, a materialized view, a foreign table), whose columns the caller declares.</summary>
        public bool IsRelationScan => Type != "Custom Scan" && Relation is not null && Schema is not null;

        public bool IsAppend => Type is "Append" or "Merge Append";

        /// <summary>The inputs whose output the node's own output may name: not an init plan or a subplan.</summary>
        public IEnumerable<Node> Inputs => Children.Where(c => c.Relationship is not ("InitPlan" or "SubPlan"));

        public IEnumerable<Node> Members => Children.Where(c => c.Relationship == "Member");

        /// <summary>The one input of a node that writes no output of its own and is no append, whose output it passes up.</summary>
        public Node? PassThrough => Output is null && !IsAppend && Inputs.Take(2).Count() == 1 ? Inputs.First() : null;

        /// <summary>The output a parent names: the node's own, an append's first member's, or a pass-through's input's.</summary>
        public IReadOnlyList<string?> Outputs =>
            Output ?? (IsAppend
                ? Members.FirstOrDefault()?.Outputs ?? []
                : PassThrough?.Outputs ?? []);

        public bool IsNullableSide(Node input) {
            return (Join, input.Relationship) switch {
                ("Left", "Inner") or ("Right", "Outer") or ("Full", "Inner" or "Outer") => true,
                _ => false
            };
        }

        public IEnumerable<Node> Descendants() {
            yield return this;
            foreach (var child in Children)
            foreach (var node in child.Descendants())
                yield return node;
        }

        public static Node Read(JsonElement element) {
            var node = new Node {
                Type = Text(element, "Node Type"),
                Alias = Text(element, "Alias"),
                Schema = Text(element, "Schema"),
                Relation = Text(element, "Relation Name"),
                Join = Text(element, "Join Type"),
                Relationship = Text(element, "Parent Relationship"),
                Output = element.TryGetProperty("Output", out var output) && output.ValueKind == JsonValueKind.Array
                    ? [.. output.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null)]
                    : null,
                GroupingSets = element.TryGetProperty("Grouping Sets", out _)
            };
            if (element.TryGetProperty("Plans", out var plans) && plans.ValueKind == JsonValueKind.Array)
                foreach (var child in plans.EnumerateArray())
                    node.Children.Add(Read(child));

            return node;
        }

        private static string? Text(JsonElement element, string name) {
            return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
    }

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

    // The suffix EXPLAIN gives an alias that two range table entries share: s_1, s_2.
    [GeneratedRegex("_[0-9]+$")]
    private static partial Regex UniqueSuffix();
}
