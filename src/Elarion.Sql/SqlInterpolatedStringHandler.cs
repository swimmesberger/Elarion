using System.Collections;
using System.Runtime.CompilerServices;

namespace Elarion.Sql;

/// <summary>
/// The interpolated string handler behind the <see cref="SqlStatement"/> constructor and the <c>DbConnection</c>
/// query extensions: the compiler routes literal text to <see cref="AppendLiteral"/> and every
/// interpolated hole to an <c>AppendFormatted</c> overload, so values become
/// <see cref="System.Data.Common.DbParameter"/>s at compile time and injection is structurally
/// impossible — there is no string concatenation to get wrong.
/// </summary>
[InterpolatedStringHandler]
public struct SqlInterpolatedStringHandler {
    private readonly List<SqlSegment> _segments;
    private readonly int _literalLength;
    private readonly int _formattedCount;

    /// <summary>Creates the handler. Called by the compiler, not by application code.</summary>
    /// <param name="literalLength">Total length of the literal text, supplied by the compiler.</param>
    /// <param name="formattedCount">Number of interpolated holes, supplied by the compiler.</param>
    public SqlInterpolatedStringHandler(int literalLength, int formattedCount) {
        _segments = new List<SqlSegment>(formattedCount * 2 + 1);
        _literalLength = literalLength;
        _formattedCount = formattedCount;
    }

    /// <summary>Appends literal SQL text verbatim. Called by the compiler for the non-interpolated parts.</summary>
    /// <param name="value">The literal segment, which never carries a bound value.</param>
    public void AppendLiteral(string value) {
        _segments.Add(SqlSegment.OfLiteral(value));
    }

    /// <summary>
    /// Splices a composed fragment; its parameters are renumbered into this statement. A pure-literal
    /// fragment (from <see cref="SqlStatement.Verbatim"/> or a generated <c>Table</c>/<c>Select</c>) inlines as
    /// a literal segment, so it costs no more than raw text — this is the identifier-splice fast path.
    /// </summary>
    public void AppendFormatted(SqlStatement? fragment) {
        fragment?.AddAsSegmentTo(_segments);
    }

    /// <summary>
    /// Splices an optional-filter accumulator: renders <c>WHERE (…) AND (…)</c>, or nothing when no
    /// predicates were added. Its predicates carry their own parameters, so the composed WHERE stays
    /// injection-safe.
    /// </summary>
    public void AppendFormatted(SqlWhere? where) {
        where?.ToSql().AddAsSegmentTo(_segments);
    }

    /// <summary>
    /// Splices a sort order (ADR-0159): renders <c>ORDER BY a ASC, b DESC</c>, or nothing for <see langword="null"/>.
    /// Its columns are column tokens, so the text is the record's own mapping, never a request's.
    /// </summary>
    public void AppendFormatted(SqlOrderBy? orderBy) {
        orderBy?.ToSql().AddAsSegmentTo(_segments);
    }

    /// <summary>
    /// Splices a column token as the column's name (<c>{Order.SqlColumns.CreatedAt}</c> renders <c>created_at</c>),
    /// where a <see cref="string"/> would bind as a parameter.
    /// </summary>
    public void AppendFormatted<TRecord>(SqlColumn<TRecord> column) {
        ArgumentNullException.ThrowIfNull(column);
        _segments.Add(SqlSegment.OfLiteral(column.Text));
    }

    /// <summary>
    /// Binds the wrapped collection as one array-valued parameter (<c>= ANY({SqlArray.Of(ids)})</c>) instead of
    /// expanding it to an <c>IN</c> list.
    /// </summary>
    public void AppendFormatted(SqlArray array) {
        _segments.Add(SqlSegment.OfArray(array.Values));
    }

    /// <summary>
    /// Binds a value as a parameter; collections expand to a parameter list for <c>IN</c>. Wrap a collection in
    /// <see cref="SqlArray.Of{T}(T[])"/> to bind it as one array value instead. A value whose type has a converter or
    /// is an enum binds as its column stores it, and a <see cref="DateTimeOffset"/> as its UTC instant (spec 0017).
    /// </summary>
    public void AppendFormatted<T>(T value) {
        switch (value) {
            case SqlStatement fragment:
                fragment.AddAsSegmentTo(_segments);
                break;
            case SqlWhere where:
                where.ToSql().AddAsSegmentTo(_segments);
                break;
            case SqlOrderBy orderBy:
                orderBy.ToSql().AddAsSegmentTo(_segments);
                break;
            case ISqlColumnText column:
                _segments.Add(SqlSegment.OfLiteral(column.Text));
                break;
            // Reached when the static type hides the wrapper (object, a generic T); the typed overload above
            // handles the direct case.
            case SqlArray array:
                _segments.Add(SqlSegment.OfArray(array.Values));
                break;
            // string and byte[] are IEnumerable but always scalar values.
            case IEnumerable items and not (string or byte[]):
                _segments.Add(SqlSegment.OfExpansion(items));
                break;
            default:
                // A typed id, an enum or an instant binds as its column stores it (spec 0017).
                _segments.Add(SqlSegment.OfValue(SqlValueConversions.ToProvider(value)));
                break;
        }
    }

    // Captured state read by the SqlStatement constructor.
    internal readonly List<SqlSegment> Segments => _segments;

    // Capacity hints: literal text plus ~4 chars per "@pN" placeholder; one value per hole.
    internal readonly int TextCapacityHint => _literalLength + _formattedCount * 4;

    internal readonly int ValueCountHint => _formattedCount;
}
