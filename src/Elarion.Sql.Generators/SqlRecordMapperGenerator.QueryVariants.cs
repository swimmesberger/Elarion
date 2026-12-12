using System.Collections.Immutable;
using System.Text;
using Elarion.Generators;
using Microsoft.CodeAnalysis;

namespace Elarion.Sql.Generators;

/// <summary>
/// Optional filters in declared queries (spec 0044): a parenthesised group <c>(@p IS NULL OR condition)</c>, <c>p</c> a
/// nullable parameter, is folded into one query variant per combination of such parameters being null or not. Because
/// <c>@p IS NULL</c> is never unknown, the group equals <c>(TRUE)</c> where <c>p</c> is null and <c>(condition)</c>
/// where it is not, wherever it stands, so each variant means what the declared SQL means. Only that exact shape is
/// folded; anything else stays as written.
/// </summary>
public sealed partial class SqlRecordMapperGenerator {
    // Five parameters give 32 variants: each a prepared statement on PostgreSQL and a description in the snapshot.
    private const int MaxFoldedParameters = 5;

    private static readonly DiagnosticDescriptor QueryVariantLimit = new(
        "ELSQL072",
        "A declared query has more optional filters than are folded",
        "The declared query '{0}' has optional filters over {1} parameters; at most {2} are folded, so it runs as one text, which the database plans for no call in particular. Write it as an interpolated statement, or suppress ELSQL072 to keep one text.",
        "Elarion.Sql",
        DiagnosticSeverity.Warning,
        true);

    private static readonly DiagnosticDescriptor QueryNullTestNotFolded = new(
        "ELSQL073",
        "A null test of a parameter is not an optional filter",
        "'@{0} IS NULL' in the declared query '{1}' is not folded: an optional filter is a parenthesised group that begins with '@{0} IS NULL OR'",
        "Elarion.Sql",
        DiagnosticSeverity.Info,
        true);

    /// <summary>One query variant: its mask (bit i set when the i-th guarded parameter is not null) and its texts.</summary>
    private sealed record QueryVariantModel(
        int Mask,
        string NamedText,
        string PositionalText,
        string CatalogText,
        EquatableArray<string> Placeholders);

    private enum SqlTokenKind {
        Word,
        Placeholder,
        Open,
        Close,
        Comma,
        Other
    }

    /// <summary>A code token of a declared query's SQL: strings, quoted names, dollar quotes and comments are not code.</summary>
    private readonly record struct SqlToken(SqlTokenKind Kind, int Start, int End, string Text);

    /// <summary>An optional filter: its group's parentheses and where its condition starts.</summary>
    private readonly record struct OptionalFilter(int Open, int Close, int Condition, string Parameter);

    /// <summary>
    /// The code tokens of <paramref name="sql"/>, by the lexing rules of <see cref="LexDeclaredQuery"/>: what lies in a
    /// string, an escape string, a quoted name, a dollar-quoted string or a comment is no token, except that a quoted
    /// name is one <see cref="SqlTokenKind.Other"/> token.
    /// </summary>
    private static List<SqlToken> TokenizeSql(string sql) {
        var tokens = new List<SqlToken>();
        var i = 0;
        while (i < sql.Length) {
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';
            if (char.IsWhiteSpace(c)) {
                i++;
            }
            else if (c == '\'') {
                i = SkipQuotedSql(sql, i, '\'', i > 0 && sql[i - 1] is 'E' or 'e' && (i == 1 || !IsSqlNamePart(sql[i - 2])));
            }
            else if (c == '"') {
                var end = SkipQuotedSql(sql, i, '"', false);
                tokens.Add(new SqlToken(SqlTokenKind.Other, i, end, sql.Substring(i, end - i)));
                i = end;
            }
            else if (c == '-' && next == '-') {
                var end = sql.IndexOf('\n', i);
                i = end < 0 ? sql.Length : end;
            }
            else if (c == '/' && next == '*') {
                i = SkipSqlBlockComment(sql, i);
            }
            else if (c == '$' && SqlDollarTagEnd(sql, i) is var tagEnd and > 0) {
                var tag = sql.Substring(i, tagEnd - i + 1);
                var close = sql.IndexOf(tag, tagEnd + 1, StringComparison.Ordinal);
                i = close < 0 ? sql.Length : close + tag.Length;
            }
            else if (c == '@' && (char.IsLetter(next) || next == '_') && (i == 0 || !IsSqlNamePart(sql[i - 1]))) {
                var end = i + 1;
                while (end < sql.Length && IsSqlNamePart(sql[end])) end++;
                tokens.Add(new SqlToken(SqlTokenKind.Placeholder, i, end, sql.Substring(i + 1, end - i - 1)));
                i = end;
            }
            else if (char.IsLetter(c) || c == '_') {
                var end = i + 1;
                while (end < sql.Length && IsSqlNamePart(sql[end])) end++;
                tokens.Add(new SqlToken(SqlTokenKind.Word, i, end, sql.Substring(i, end - i)));
                i = end;
            }
            else {
                var kind = c switch {
                    '(' => SqlTokenKind.Open,
                    ')' => SqlTokenKind.Close,
                    ',' => SqlTokenKind.Comma,
                    _ => SqlTokenKind.Other
                };
                tokens.Add(new SqlToken(kind, i, i + 1, c.ToString()));
                i++;
            }
        }

        return tokens;
    }

    /// <summary>
    /// The optional filters of <paramref name="sql"/>: groups whose first code tokens are <c>@p IS NULL OR</c>, with
    /// <c>p</c> in <paramref name="nullable"/>, that hold one item (no comma at their own depth) and a condition after
    /// the <c>OR</c>; and the nullable parameters tested with <c>IS NULL</c> outside such a group (<c>ELSQL073</c>).
    /// </summary>
    private static (List<OptionalFilter> Filters, List<string> NotFolded) FindOptionalFilters(string sql,
        ISet<string> nullable) {
        var tokens = TokenizeSql(sql);

        // The matching close of every open parenthesis; an unbalanced one has none and is never a group.
        var closes = new Dictionary<int, int>();
        var open = new Stack<int>();
        for (var t = 0; t < tokens.Count; t++) {
            if (tokens[t].Kind == SqlTokenKind.Open) open.Push(t);
            else if (tokens[t].Kind == SqlTokenKind.Close && open.Count > 0) closes[open.Pop()] = t;
        }

        var filters = new List<OptionalFilter>();
        var guards = new HashSet<int>();
        foreach (var pair in closes.OrderBy(static pair => pair.Key)) {
            var (first, last) = (pair.Key, pair.Value);
            if (last - first < 6
                || tokens[first + 1] is not { Kind: SqlTokenKind.Placeholder } placeholder
                || !nullable.Contains(placeholder.Text)
                || !IsKeyword(tokens[first + 2], "IS")
                || !IsKeyword(tokens[first + 3], "NULL")
                || !IsKeyword(tokens[first + 4], "OR")
                || HasCommaAtDepthZero(tokens, first, last))
                continue;

            filters.Add(new OptionalFilter(tokens[first].Start, tokens[last].Start, tokens[first + 4].End, placeholder.Text));
            guards.Add(first + 1);
        }

        // A nullable parameter tested for null anywhere else, cast or not, is probably a filter meant to fold.
        var notFolded = new List<string>();
        for (var t = 0; t < tokens.Count; t++) {
            if (tokens[t] is not { Kind: SqlTokenKind.Placeholder } placeholder || !nullable.Contains(placeholder.Text)
                || guards.Contains(t) || notFolded.Contains(placeholder.Text))
                continue;

            var test = t + 1;
            if (test + 2 < tokens.Count && tokens[test].Text == ":" && tokens[test + 1].Text == ":"
                && tokens[test + 2].Kind == SqlTokenKind.Word)
                test += 3;
            if (test + 1 < tokens.Count && IsKeyword(tokens[test], "IS") && IsKeyword(tokens[test + 1], "NULL"))
                notFolded.Add(placeholder.Text);
        }

        return (filters, notFolded);

        static bool IsKeyword(SqlToken token, string keyword) {
            return token.Kind == SqlTokenKind.Word && string.Equals(token.Text, keyword, StringComparison.OrdinalIgnoreCase);
        }

        static bool HasCommaAtDepthZero(List<SqlToken> tokens, int first, int last) {
            var depth = 0;
            for (var t = first + 1; t < last; t++) {
                switch (tokens[t].Kind) {
                    case SqlTokenKind.Open:
                        depth++;
                        break;
                    case SqlTokenKind.Close:
                        depth--;
                        break;
                    case SqlTokenKind.Comma when depth == 0:
                        return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// <paramref name="sql"/> with every optional filter folded for <paramref name="mask"/>: <c>(TRUE)</c> where its
    /// parameter is null, its condition in parentheses where it is not, folded in turn; the rest as written.
    /// </summary>
    private static string FoldOptionalFilters(string sql, List<OptionalFilter> filters, List<string> guards, int mask) {
        var builder = new StringBuilder(sql.Length);
        Fold(0, sql.Length);
        return builder.ToString();

        void Fold(int from, int to) {
            var position = from;
            foreach (var filter in filters) {
                // Filters are in the order they open; one inside a folded group is folded with its condition.
                if (filter.Open < position || filter.Close >= to) continue;

                builder.Append(sql, position, filter.Open - position);
                if ((mask & (1 << guards.IndexOf(filter.Parameter))) == 0) {
                    builder.Append("(TRUE)");
                }
                else {
                    var condition = filter.Condition;
                    while (condition < filter.Close && char.IsWhiteSpace(sql[condition])) condition++;
                    builder.Append('(');
                    Fold(condition, filter.Close);
                    builder.Append(')');
                }

                position = filter.Close + 1;
            }

            builder.Append(sql, position, to - position);
        }
    }

    /// <summary>
    /// The guarded parameters and the variants of a declared query, or none when it has no optional filter, opts out,
    /// or has more than <see cref="MaxFoldedParameters"/> guarded parameters (<c>ELSQL072</c>).
    /// </summary>
    private static (EquatableArray<string> Guards, EquatableArray<QueryVariantModel> Variants) ReadQueryVariants(
        string sql, IReadOnlyList<QueryParameterModel> parameters, bool fold, string label, LocationInfo location,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics) {
        if (!fold) return (EquatableArray<string>.Empty, EquatableArray<QueryVariantModel>.Empty);

        var nullable = new HashSet<string>(parameters
            .Where(static p => p.Role == QueryParameterRole.Value && p.Column is { IsNullable: true })
            .Select(static p => p.Name), StringComparer.Ordinal);
        var (filters, notFolded) = FindOptionalFilters(sql, nullable);
        foreach (var name in notFolded)
            diagnostics.Add(DiagnosticInfo.Create(QueryNullTestNotFolded, location, name, label));
        if (filters.Count == 0) return (EquatableArray<string>.Empty, EquatableArray<QueryVariantModel>.Empty);

        // The bits follow the method's parameters, so a variant's mask does not move when the SQL is reordered.
        var guards = parameters.Select(static p => p.Name)
            .Where(name => filters.Any(filter => filter.Parameter == name)).ToList();
        if (guards.Count > MaxFoldedParameters) {
            diagnostics.Add(DiagnosticInfo.Create(QueryVariantLimit, location, label,
                guards.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                MaxFoldedParameters.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            return (EquatableArray<string>.Empty, EquatableArray<QueryVariantModel>.Empty);
        }

        var variants = ImmutableArray.CreateBuilder<QueryVariantModel>(1 << guards.Count);
        for (var mask = 0; mask < 1 << guards.Count; mask++) {
            var named = FoldOptionalFilters(sql, filters, guards, mask);
            var lexed = LexDeclaredQuery(named);
            variants.Add(new QueryVariantModel(mask, named, lexed.PositionalText, lexed.CatalogText,
                lexed.Placeholders.ToImmutableArray().ToEquatableArray()));
        }

        return (guards.ToImmutableArray().ToEquatableArray(), variants.MoveToImmutable().ToEquatableArray());
    }
}
