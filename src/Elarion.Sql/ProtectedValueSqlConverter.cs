using System.ComponentModel;
using Elarion.Abstractions.Protection;

namespace Elarion.Sql;

/// <summary>
/// Stores a <see cref="ProtectedValue"/> as its payload's text (spec 0056, ADR-0206). The SQL generator maps every
/// <see cref="ProtectedValue"/> property of a SQL record through it, as if the assembly declared it with
/// <c>[assembly: SqlConverter]</c>; application code does not name it.
/// </summary>
/// <remarks>
/// It moves the payload and nothing else: encrypting is the application's, through <see cref="IColumnProtector"/>, so
/// the static mapper never needs a key ring. A column holding a text that is not a payload fails the read.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ProtectedValueSqlConverter : ISqlConverter<ProtectedValue, string> {
    /// <inheritdoc />
    public static string ToProvider(ProtectedValue value) {
        return value.Stored;
    }

    /// <inheritdoc />
    public static ProtectedValue FromProvider(string value) {
        return ProtectedValue.FromStored(value);
    }
}
