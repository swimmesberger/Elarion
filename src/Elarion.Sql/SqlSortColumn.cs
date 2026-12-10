using System.ComponentModel;
using System.Runtime.CompilerServices;
using Elarion.Paging;

namespace Elarion.Sql;

/// <summary>
/// A column of a SQL record that a list may sort by, generated on the record as <c>Order.SortBy.CreatedAt</c>
/// (spec 0031). It is the only thing a <see cref="SqlSortMap{T}"/> accepts, so a sort key from a request is mapped to
/// a column the build knows and is never spliced into a statement as text.
/// </summary>
/// <remarks>
/// The generator writes one for every column of the record that is not nullable, not JSON and not an array, and whose
/// stored value is a number, a Boolean, text, a <see cref="Guid"/> or a date or time: an enum by its number or its
/// name, and a type with a converter by what the converter stores. A nullable column gets none (ADR-0158, kept by
/// ADR-0168): a keyset seek compares the cursor's values with <c>&gt;</c> and <c>&lt;</c>, which never match a
/// <c>NULL</c>, so it would need a disjunction per nullable column and a null marker in the cursor. Select an optional
/// value with <c>coalesce</c> into a record of the list's own, or sort a list that is not paged with a
/// <see cref="SqlOrderBy"/> and <see cref="SqlNullOrder"/>.
/// </remarks>
/// <typeparam name="TRecord">The record the column belongs to.</typeparam>
public abstract class SqlSortColumn<TRecord> {
    private protected SqlSortColumn(string columnName) {
        ColumnName = columnName;
    }

    /// <summary>The column's name, as the record's <c>SELECT</c> reads it.</summary>
    public string ColumnName { get; }

    /// <summary>A name for the type of the stored value, part of a keyset cursor's identity.</summary>
    internal abstract string ValueTypeName { get; }

    /// <summary>Writes the stored value of the column of <paramref name="row"/> into a keyset cursor.</summary>
    internal abstract void Write(TRecord row, CursorWriter writer);

    /// <summary>Reads the stored value back from a keyset cursor, boxed for binding as a parameter.</summary>
    internal abstract bool TryRead(ref CursorReader reader, out object value);

    /// <inheritdoc />
    public override string ToString() {
        return ColumnName;
    }
}

/// <summary>Creates the <see cref="SqlSortColumn{TRecord}"/>s the SQL record generator writes.</summary>
public static class SqlSortColumn {
    /// <summary>
    /// Creates the sortable column <paramref name="columnName"/> of <typeparamref name="TRecord"/>. Generated code calls
    /// this; an application uses the generated <c>Record.SortBy.Column</c> instead.
    /// </summary>
    /// <typeparam name="TRecord">The record the column belongs to.</typeparam>
    /// <typeparam name="TValue">
    /// The type of the value the column stores: <see cref="int"/>, <see cref="long"/>, <see cref="short"/>,
    /// <see cref="byte"/>, <see cref="bool"/>, <see cref="decimal"/>, <see cref="double"/>, <see cref="float"/>,
    /// <see cref="string"/>, <see cref="Guid"/>, <see cref="DateTime"/>, <see cref="DateTimeOffset"/>,
    /// <see cref="DateOnly"/> or <see cref="TimeOnly"/>.
    /// </typeparam>
    /// <param name="columnName">
    /// The column's name, spliced into the paged statement as SQL text: a plain identifier (letters, digits and
    /// underscores, not starting with a digit) or a double-quoted one without a double quote inside.
    /// </param>
    /// <param name="value">Reads the value the column stores from a row, as the record's mapper binds it.</param>
    /// <exception cref="ArgumentException"><paramref name="columnName"/> is not an identifier.</exception>
    /// <exception cref="NotSupportedException"><typeparamref name="TValue"/> is not a supported type.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static SqlSortColumn<TRecord> Of<TRecord, TValue>(string columnName, Func<TRecord, TValue> value)
        where TValue : notnull {
        ArgumentNullException.ThrowIfNull(columnName);
        ArgumentNullException.ThrowIfNull(value);
        if (!IsIdentifier(columnName))
            throw new ArgumentException(
                $"'{columnName}' is not a column name a sort can splice: use a plain or a double-quoted identifier.",
                nameof(columnName));

        return new Typed<TRecord, TValue>(columnName, value);
    }

    // A plain identifier, or a quoted one: the only text a sort ever splices.
    internal static bool IsIdentifier(string name) {
        if (name.Length == 0) return false;

        if (name[0] == '"') return name.Length > 2 && name[^1] == '"' && name.AsSpan(1, name.Length - 2).IndexOf('"') < 0;

        if (!(char.IsAsciiLetter(name[0]) || name[0] == '_')) return false;

        foreach (var c in name)
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
                return false;

        return true;
    }

    private sealed class Typed<TRecord, TValue> : SqlSortColumn<TRecord> where TValue : notnull {
        private readonly Func<TRecord, TValue> _value;

        public Typed(string columnName, Func<TRecord, TValue> value)
            : base(columnName) {
            if (!IsSupported) throw new NotSupportedException($"A sort column cannot store a {typeof(TValue).Name}.");

            _value = value;
        }

        // Each comparison is a JIT-time constant for the closed type, so a write is one typed call.
        private static bool IsSupported =>
            typeof(TValue) == typeof(int) || typeof(TValue) == typeof(long) || typeof(TValue) == typeof(short)
            || typeof(TValue) == typeof(byte) || typeof(TValue) == typeof(bool) || typeof(TValue) == typeof(decimal)
            || typeof(TValue) == typeof(double) || typeof(TValue) == typeof(float) || typeof(TValue) == typeof(string)
            || typeof(TValue) == typeof(Guid) || typeof(TValue) == typeof(DateTime)
            || typeof(TValue) == typeof(DateTimeOffset) || typeof(TValue) == typeof(DateOnly)
            || typeof(TValue) == typeof(TimeOnly);

        internal override string ValueTypeName => typeof(TValue).Name;

        internal override void Write(TRecord row, CursorWriter writer) {
            var value = _value(row);
            if (typeof(TValue) == typeof(int)) writer.WriteInt32(Unsafe.As<TValue, int>(ref value));
            else if (typeof(TValue) == typeof(long)) writer.WriteInt64(Unsafe.As<TValue, long>(ref value));
            else if (typeof(TValue) == typeof(short)) writer.WriteInt32(Unsafe.As<TValue, short>(ref value));
            else if (typeof(TValue) == typeof(byte)) writer.WriteInt32(Unsafe.As<TValue, byte>(ref value));
            else if (typeof(TValue) == typeof(bool)) writer.WriteBoolean(Unsafe.As<TValue, bool>(ref value));
            else if (typeof(TValue) == typeof(decimal)) writer.WriteDecimal(Unsafe.As<TValue, decimal>(ref value));
            else if (typeof(TValue) == typeof(double)) writer.WriteDouble(Unsafe.As<TValue, double>(ref value));
            else if (typeof(TValue) == typeof(float)) writer.WriteSingle(Unsafe.As<TValue, float>(ref value));
            else if (typeof(TValue) == typeof(Guid)) writer.WriteGuid(Unsafe.As<TValue, Guid>(ref value));
            else if (typeof(TValue) == typeof(DateTime)) writer.WriteDateTime(Unsafe.As<TValue, DateTime>(ref value));
            else if (typeof(TValue) == typeof(DateTimeOffset))
                writer.WriteDateTimeOffset(Unsafe.As<TValue, DateTimeOffset>(ref value));
            else if (typeof(TValue) == typeof(DateOnly)) writer.WriteDateOnly(Unsafe.As<TValue, DateOnly>(ref value));
            else if (typeof(TValue) == typeof(TimeOnly)) writer.WriteTimeOnly(Unsafe.As<TValue, TimeOnly>(ref value));
            else writer.WriteString((string)(object)value);
        }

        internal override bool TryRead(ref CursorReader reader, out object value) {
            value = null!;
            bool read;
            if (typeof(TValue) == typeof(int)) {
                read = reader.TryReadInt32(out var v);
                value = v;
            }
            else if (typeof(TValue) == typeof(long)) {
                read = reader.TryReadInt64(out var v);
                value = v;
            }
            else if (typeof(TValue) == typeof(short)) {
                read = reader.TryReadInt32(out var v) && v is >= short.MinValue and <= short.MaxValue;
                value = (short)v;
            }
            else if (typeof(TValue) == typeof(byte)) {
                read = reader.TryReadInt32(out var v) && v is >= byte.MinValue and <= byte.MaxValue;
                value = (byte)v;
            }
            else if (typeof(TValue) == typeof(bool)) {
                read = reader.TryReadBoolean(out var v);
                value = v;
            }
            else if (typeof(TValue) == typeof(decimal)) {
                read = reader.TryReadDecimal(out var v);
                value = v;
            }
            else if (typeof(TValue) == typeof(double)) {
                read = reader.TryReadDouble(out var v);
                value = v;
            }
            else if (typeof(TValue) == typeof(float)) {
                read = reader.TryReadSingle(out var v);
                value = v;
            }
            else if (typeof(TValue) == typeof(Guid)) {
                read = reader.TryReadGuid(out var v);
                value = v;
            }
            else if (typeof(TValue) == typeof(DateTime)) {
                read = reader.TryReadDateTime(out var v);
                value = v;
            }
            else if (typeof(TValue) == typeof(DateTimeOffset)) {
                read = reader.TryReadDateTimeOffset(out var v);
                value = v;
            }
            else if (typeof(TValue) == typeof(DateOnly)) {
                read = reader.TryReadDateOnly(out var v);
                value = v;
            }
            else if (typeof(TValue) == typeof(TimeOnly)) {
                read = reader.TryReadTimeOnly(out var v);
                value = v;
            }
            else {
                read = reader.TryReadString(out var v);
                value = v;
            }

            return read;
        }
    }
}
