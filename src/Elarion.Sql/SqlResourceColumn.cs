using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Elarion.Sql;

/// <summary>How a column of a resource rule stores its value (ADR-0287).</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public enum SqlResourceValueKind {
    /// <summary>A <see cref="System.Guid"/> (<c>uuid</c>).</summary>
    Guid,

    /// <summary>A <see cref="string"/> (<c>text</c>).</summary>
    String,

    /// <summary>An <see cref="int"/> (<c>integer</c>).</summary>
    Int32,

    /// <summary>A <see cref="long"/> (<c>bigint</c>).</summary>
    Int64
}

/// <summary>
/// A column a <see cref="SqlResourceRule{TRecord}"/> compares with a value of the caller or of the request, and the
/// conversion of that value to what the column stores. Written by the generator.
/// </summary>
/// <typeparam name="TRecord">The record.</typeparam>
/// <param name="column">The column.</param>
/// <param name="kind">What it stores.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlResourceColumn<TRecord>(SqlColumn<TRecord> column, SqlResourceValueKind kind) {
    /// <summary>The column.</summary>
    public SqlColumn<TRecord> Column { get; } = column;

    /// <summary>What it stores.</summary>
    public SqlResourceValueKind Kind { get; } = kind;

    /// <summary>The text of a user id or a claim as the column stores it; false for no text and for no such value.</summary>
    internal bool TryParse(string? text, [NotNullWhen(true)] out object? value) {
        value = null;
        if (string.IsNullOrEmpty(text)) return false;

        value = Kind switch {
            SqlResourceValueKind.String => text,
            SqlResourceValueKind.Guid when Guid.TryParse(text, out var guid) => guid,
            SqlResourceValueKind.Int32
                when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var int32) => int32,
            SqlResourceValueKind.Int64
                when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var int64) => int64,
            _ => null
        };
        return value is not null;
    }

    /// <summary>
    /// A request's resource id as the column stores it: the value itself, a typed id through its converter, or a text;
    /// false for a value that cannot be the column's.
    /// </summary>
    internal bool TryConvert(object id, [NotNullWhen(true)] out object? value) {
        // An enum is no id, and one without a storage would throw below.
        var stored = id is Enum ? null : SqlValueConversions.ToProviderBoxed(id);
        switch (Kind, stored) {
            case (SqlResourceValueKind.Guid, Guid):
            case (SqlResourceValueKind.Int32, int):
            case (SqlResourceValueKind.Int64, long):
                value = stored!;
                return true;
            case (SqlResourceValueKind.Int64, int int32):
                value = (long)int32;
                return true;
            case (_, string text):
                return TryParse(text, out value);
            case (SqlResourceValueKind.String, not null):
                return TryParse(Convert.ToString(stored, CultureInfo.InvariantCulture), out value);
            default:
                value = null;
                return false;
        }
    }
}
