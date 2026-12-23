using System.Collections;
using System.Data.Common;
using System.Globalization;
using System.Text;

namespace Elarion.Sql;

/// <summary>
/// An immutable, composable SQL statement with typed, injection-safe parameters — the C#-native
/// equivalent of jOOQ's plain-SQL templating tier (ADR-0058). Interpolated values become
/// <c>@p0, @p1, …</c> parameters at compile time via <see cref="SqlInterpolatedStringHandler"/>;
/// literal text passes through untouched, so full SQL stays full SQL.
/// </summary>
/// <remarks>
/// Interpolation rules:
/// <list type="bullet">
/// <item>A scalar value binds as one parameter (never concatenated).</item>
/// <item>A collection (except <see cref="string"/> and <see cref="T:byte[]"/>) expands to a
/// parenthesized parameter list for <c>IN</c>; an empty collection throws at build time (no SQL
/// spelling keeps both <c>IN</c> and <c>NOT IN</c> correct for the empty set — guard the query).</item>
/// <item>A <see cref="SqlArray"/> (<c>{SqlArray.Of(ids)}</c>) binds the whole collection as <b>one</b>
/// array-valued parameter, for SQL that expects an array value such as <c>= ANY(…)</c>; it needs a provider
/// with array parameters (PostgreSQL) and fails at bind time on any other.</item>
/// <item>A nested <see cref="SqlStatement"/> value splices as a fragment — a reusable <c>WHERE</c> piece is
/// just a value; parameters are renumbered on composition. A pure-literal fragment (from
/// <see cref="Verbatim"/> or a generated <c>Table</c>/<c>Select</c>) inlines with no recursion.</item>
/// <item>Trusted identifiers (table/column names, a validated sort column) splice via
/// <see cref="Verbatim"/> — <c>{SqlStatement.Verbatim(orderByColumn)}</c> — never a raw <see cref="string"/>.</item>
/// </list>
/// There is deliberately no <see cref="string"/> conversion: a plain string interpolated into a query
/// binds as a parameter, never as SQL text, so injection is structurally impossible.
/// </remarks>
/// <example>
/// <code>
/// SqlStatement where = new($"WHERE status = {status} AND id IN {ids}");
/// var orders = await connection.QueryAsync&lt;Order&gt;($"{Order.Select} {where}", ct);
/// </code>
/// </example>
public sealed class SqlStatement {
    private readonly List<SqlSegment> _segments;
    private readonly int _textCapacityHint;
    private readonly int _valueCountHint;
    private List<object?>? _parameterValues;
    private string? _positionalText;
    private string? _text;

    /// <summary>Builds a statement from an interpolated string; interpolated values become parameters.</summary>
    /// <remarks>
    /// There is deliberately no <c>SqlStatement(string)</c> constructor: a plain string would bypass
    /// parameterization. Trusted verbatim text goes through <see cref="Verbatim"/>.
    /// </remarks>
    public SqlStatement(SqlInterpolatedStringHandler sql)
        : this(sql.Segments, sql.TextCapacityHint, sql.ValueCountHint) {
    }

    internal SqlStatement(List<SqlSegment> segments, int textCapacityHint, int valueCountHint) {
        _segments = segments;
        _textCapacityHint = textCapacityHint;
        _valueCountHint = valueCountHint;
    }

    /// <summary>
    /// Wraps trusted text verbatim — parameterless SQL, or a dynamic identifier spliced into an
    /// interpolation (<c>{SqlStatement.Verbatim(orderByColumn)}</c>). Never pass user input: verbatim text is
    /// spliced into the command exactly, so it is an injection vector if it carries untrusted data.
    /// </summary>
    public static SqlStatement Verbatim(string trustedSql) {
        return new SqlStatement([SqlSegment.OfLiteral(trustedSql)], trustedSql.Length, 0);
    }

    /// <summary>The empty statement — renders to <c>""</c> with no parameters. Composes as a no-op.</summary>
    public static readonly SqlStatement Empty = new([], 0, 0);

    /// <summary>Concatenates two statements; the right side's parameters are renumbered after the left's.</summary>
    public static SqlStatement operator +(SqlStatement left, SqlStatement right) {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var segments = new List<SqlSegment>(2);
        left.AddAsSegmentTo(segments);
        right.AddAsSegmentTo(segments);
        return new SqlStatement(segments, left._textCapacityHint + right._textCapacityHint,
            left._valueCountHint + right._valueCountHint);
    }

    /// <summary>The SQL text with <c>@p0, @p1, …</c> parameter placeholders.</summary>
    public string Text {
        get {
            Materialize();
            return _text!;
        }
    }

    /// <summary>The parameter values, positionally matching the <c>@pN</c> placeholders.</summary>
    public IReadOnlyList<object?> ParameterValues {
        get {
            Materialize();
            return _parameterValues!;
        }
    }

    /// <summary>Sets <see cref="Text"/> as the command text and adds one parameter per value.</summary>
    /// <exception cref="NotSupportedException">The statement binds a <see cref="SqlArray"/> and
    /// <paramref name="command"/>'s provider has no array parameters.</exception>
    public void ApplyTo(DbCommand command) {
        Materialize();
        var values = _parameterValues!;
        // An array value other than byte[] can only come from a SqlArray (or from expanding a collection OF
        // arrays), and binds as an array parameter either way. A type test per value finds it without widening
        // every statement by a flag field, and the provider check runs before the command is touched.
        foreach (var value in values) {
            if (value is not Array || value is byte[]) continue;

            SqlProviderDetection.ThrowIfArrayParametersUnsupported(command);
            break;
        }

        command.CommandText = _text!;
        var prefixed = SqlParameterPrefix.Applies(command);
        for (var i = 0; i < values.Count; i++) {
            var parameter = command.CreateParameter();
            parameter.ParameterName = prefixed ? PrefixedParameterName(i) : ParameterName(i);
            parameter.Value = values[i] ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }
    }

    /// <summary>Creates a command on <paramref name="connection"/> with this statement applied.</summary>
    public DbCommand CreateCommand(DbConnection connection) {
        var command = connection.CreateCommand();
        ApplyTo(command);
        SqlCommandListeners.Notify(command);
        return command;
    }

    /// <summary>
    /// Creates the command the tier runs as it is, nothing appended: on PostgreSQL with positional parameters
    /// (<c>$1</c>, <c>$2</c>) bound in their order, which Npgsql sends without parsing the text (ADR-0193). The
    /// statement numbers its own parameters, so this needs neither the text cache nor the lexer of
    /// <see cref="SqlPositionalParameters"/>. Listeners still see the named text.
    /// </summary>
    internal DbCommand CreateCommandToRun(DbConnection connection) {
        var command = connection.CreateCommand();
        if (!SqlPositionalParameters.IsNpgsql(command)) {
            ApplyTo(command);
            SqlCommandListeners.Notify(command);
            return command;
        }

        if (SqlCommandListeners.Any) {
            ApplyTo(command);
            SqlCommandListeners.Notify(command);
            command.CommandText = PositionalText;
            foreach (DbParameter parameter in command.Parameters) parameter.ParameterName = "";
            return command;
        }

        var text = PositionalText;
        var values = _parameterValues!;
        foreach (var value in values) {
            if (value is not Array || value is byte[]) continue;

            SqlProviderDetection.ThrowIfArrayParametersUnsupported(command);
            break;
        }

        command.CommandText = text;
        for (var i = 0; i < values.Count; i++) {
            var parameter = command.CreateParameter();
            parameter.Value = values[i] ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }

        return command;
    }

    /// <summary>
    /// Adds the statement to <paramref name="batch"/>, a batch of Npgsql's, in the form
    /// <see cref="CreateCommandToRun"/> gives a command: positional parameters, and listeners see the named text.
    /// </summary>
    internal DbBatchCommand AddToRun(DbBatch batch, DbConnection connection) {
        var command = batch.CreateBatchCommand();
        if (SqlCommandListeners.Any) {
            // A listener is told of a command: the statement is bound on one, and its parameters move over. A
            // parameter belongs to one collection at a time.
            using var scratch = CreateCommandToRun(connection);
            var parameters = new DbParameter[scratch.Parameters.Count];
            scratch.Parameters.CopyTo(parameters, 0);
            scratch.Parameters.Clear();
            command.CommandText = scratch.CommandText;
            foreach (var parameter in parameters) command.Parameters.Add(parameter);
        }
        else {
            command.CommandText = PositionalText;
            foreach (var value in _parameterValues!) {
                var parameter = command.CreateParameter();
                parameter.Value = value ?? DBNull.Value;
                command.Parameters.Add(parameter);
            }
        }

        batch.BatchCommands.Add(command);
        return command;
    }

    // The text with $1, $2 … in place of @p0, @p1 …; rendered on first use, beside the named text.
    internal string PositionalText {
        get {
            var text = _positionalText;
            if (text is not null) return text;

            if (TryGetLiteral(out var literal)) {
                _parameterValues ??= NoValues;
                Volatile.Write(ref _positionalText, literal);
                return literal;
            }

            var builder = new StringBuilder(_textCapacityHint);
            var values = new List<object?>(_valueCountHint);
            AppendTo(builder, values, positional: true);
            _parameterValues ??= values;
            Volatile.Write(ref _positionalText, text = builder.ToString());
            return text;
        }
    }

    /// <summary>
    /// Returns the parameterized statement <see cref="Text"/> — placeholders, never the bound values, so a
    /// logged or debugger-inspected statement cannot leak them.
    /// </summary>
    public override string ToString() {
        return Text;
    }

    // A pure-literal statement (Verbatim, a generated Table/Select, or an interpolation with no holes) —
    // when spliced as a fragment it inlines as a literal segment, so it costs no more than raw text.
    internal bool TryGetLiteral(out string literal) {
        if (_segments.Count == 1 && _segments[0].Kind == SqlSegmentKind.Literal) {
            literal = _segments[0].Literal!;
            return true;
        }

        if (_segments.Count == 0) {
            literal = "";
            return true;
        }

        literal = "";
        return false;
    }

    // Appends this statement to a segment list, inlining a pure literal to avoid a fragment walk.
    internal void AddAsSegmentTo(List<SqlSegment> segments) {
        if (TryGetLiteral(out var literal))
            segments.Add(SqlSegment.OfLiteral(literal));
        else
            segments.Add(SqlSegment.OfFragment(this));
    }

    private static readonly List<object?> NoValues = [];

    /// <summary>
    /// Forces materialization so build-time validation (such as the empty IN-list guard) throws before the
    /// caller does any connection work — a statement that cannot build must fail without touching the
    /// database, even when the connection itself could not open.
    /// </summary>
    internal void EnsureBuilt() {
        Materialize();
    }

    private void Materialize() {
        if (_text is not null) return;

        // Fast path: a pure literal (Verbatim, or an interpolation with no holes) IS its text.
        if (TryGetLiteral(out var literal)) {
            _parameterValues = NoValues;
            Volatile.Write(ref _text, literal);
            return;
        }

        var builder = new StringBuilder(_textCapacityHint);
        var values = new List<object?>(_valueCountHint);
        AppendTo(builder, values);
        _parameterValues = values;
        // Written last: readers gate on _text, so both fields are visible once it is.
        Volatile.Write(ref _text, builder.ToString());
    }

    internal void AppendTo(StringBuilder builder, List<object?> values, bool positional = false) {
        foreach (var segment in _segments)
            switch (segment.Kind) {
                case SqlSegmentKind.Literal:
                    builder.Append(segment.Literal);
                    break;
                case SqlSegmentKind.Value:
                    AppendParameter(builder, values, segment.Value, positional);
                    break;
                case SqlSegmentKind.Expansion:
                    AppendExpansion(builder, values, (IEnumerable)segment.Value!, positional);
                    break;
                case SqlSegmentKind.Array:
                    // default(SqlArray) is the only way to get here without values; binding it as NULL would
                    // silently match nothing, so it fails with the other build-time guards.
                    AppendParameter(builder, values, segment.Value ?? throw new InvalidOperationException(
                        "default(SqlArray) carries no values — create the array parameter with SqlArray.Of(…)."), positional);
                    break;
                case SqlSegmentKind.Fragment:
                    ((SqlStatement)segment.Value!).AppendTo(builder, values, positional);
                    break;
            }
    }

    private static void AppendParameter(StringBuilder builder, List<object?> values, object? value, bool positional) {
        if (positional) builder.Append(Placeholder(values.Count));
        else builder.Append('@').Append(ParameterName(values.Count));
        values.Add(value);
    }

    private static void AppendExpansion(StringBuilder builder, List<object?> values, IEnumerable items, bool positional) {
        var first = true;
        foreach (var item in items) {
            builder.Append(first ? "(" : ", ");
            first = false;
            AppendParameter(builder, values, SqlValueConversions.ToProviderBoxed(item), positional);
        }

        if (first)
            // No expansion is both type-correct and semantics-preserving for an empty set: "(NULL)"
            // silently flips NOT IN to match nothing, and an untyped never-matching subquery fails
            // PostgreSQL's type inference. Fail loud instead of returning silently wrong rows.
            throw new InvalidOperationException(
                "An empty collection cannot be expanded into a SQL IN list — guard the query before "
                + "building it (an empty IN matches nothing; an empty NOT IN matches everything).");

        builder.Append(')');
    }

    // "p0".."p31" and "@p0".."@p31" precomputed: parameter names are on every execution's hot path.
    private static readonly string[] CachedNames = [.. Enumerable.Range(0, 32).Select(i => "p" + i)];
    private static readonly string[] CachedPrefixedNames = [.. CachedNames.Select(name => "@" + name)];
    private static readonly string[] CachedPlaceholders = [.. Enumerable.Range(1, 32).Select(i => "$" + i)];

    // The positional placeholder of the parameter at index: $1 for the first.
    private static string Placeholder(int index) {
        return index < CachedPlaceholders.Length
            ? CachedPlaceholders[index]
            : "$" + (index + 1).ToString(CultureInfo.InvariantCulture);
    }

    internal static string ParameterName(int index) {
        return index < CachedNames.Length ? CachedNames[index] : "p" + index.ToString(CultureInfo.InvariantCulture);
    }

    // The name with its "@", for a command whose provider binds it without a second lookup (SqlParameterPrefix).
    private static string PrefixedParameterName(int index) {
        return index < CachedPrefixedNames.Length
            ? CachedPrefixedNames[index]
            : "@p" + index.ToString(CultureInfo.InvariantCulture);
    }
}
