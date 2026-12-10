using System.ComponentModel;
using System.Data.Common;
using System.Text;
using Elarion.Abstractions.Coordination;

namespace Elarion.Sql;

/// <summary>
/// A statement that loads the rows whose key columns hold one of a set of keys (ADR-0157): the rows of a record by
/// their keys, or the children of a set of parents by a foreign key. The generator derives one per keyed record and
/// one per foreign key; application code passes them, never derives one.
/// </summary>
/// <remarks>
/// <para>
/// On PostgreSQL the statement is one text whatever the number of keys, with one array parameter per key column:
/// <c>WHERE id = ANY(@id)</c>, or <c>WHERE (a, b) IN (SELECT * FROM unnest(@a, @b))</c> for a composite key. Elsewhere
/// it expands an <c>IN</c> list with one parameter per key and column: <c>WHERE id IN (@k0_0, @k1_0)</c>, or
/// <c>WHERE (a, b) IN (VALUES (@k0_0, @k0_1), …)</c>. SQLite bounds the parameters of one statement (32,766 by
/// default), and so the number of keys one call can take there.
/// </para>
/// <para>
/// The statement orders the rows by its <c>ORDER BY</c> list: for rows by keys the key columns, so that a row lock
/// takes the rows in ascending key order; for children the child's key, when it has one.
/// </para>
/// </remarks>
/// <typeparam name="TKey">The key struct the statement takes.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class SqlKeysStatement<TKey> where TKey : struct {
    private readonly string _listPrefix;
    private readonly string _listSuffix;
    private readonly int _columns;
    private readonly string?[] _lockedTexts = new string?[4];

    /// <summary>Creates the statement from its texts.</summary>
    /// <param name="arrayCommandText">The text with one array parameter per key column, for PostgreSQL.</param>
    /// <param name="listPrefix">The expanded text up to its list of keys (<c>… WHERE id IN (</c>).</param>
    /// <param name="listSuffix">The expanded text after its list of keys (<c>) ORDER BY id</c>).</param>
    /// <param name="columns">The number of key columns.</param>
    protected SqlKeysStatement(string arrayCommandText, string listPrefix, string listSuffix, int columns) {
        ArgumentNullException.ThrowIfNull(arrayCommandText);
        ArgumentNullException.ThrowIfNull(listPrefix);
        ArgumentNullException.ThrowIfNull(listSuffix);
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 1);
        ArrayCommandText = arrayCommandText;
        _listPrefix = listPrefix;
        _listSuffix = listSuffix;
        _columns = columns;
    }

    /// <summary>The text with one array parameter per key column, sent on PostgreSQL.</summary>
    public string ArrayCommandText { get; }

    /// <summary>Adds one array parameter per key column, named like the column, holding every key's value.</summary>
    public abstract void BindArrays(DbCommand command, ReadOnlySpan<TKey> keys);

    /// <summary>
    /// Adds one array parameter per key column for <paramref name="keys"/>. The generated statement of a one-column key
    /// binds the values the keys were made of as they are, or converts them into one array (ADR-0179); this one binds
    /// the keys' span, without copying keys made of values into a new array.
    /// </summary>
    public virtual void BindArrays(DbCommand command, SqlKeys<TKey> keys) {
        ArgumentNullException.ThrowIfNull(keys);
        keys.BindArrays(command, this);
    }

    /// <summary>
    /// Adds one parameter per key and key column, named by <see cref="ListParameterName"/>, for
    /// <see cref="ListCommandText"/>.
    /// </summary>
    public abstract void BindList(DbCommand command, ReadOnlySpan<TKey> keys);

    /// <summary>The name of the parameter of key column <paramref name="column"/> of key <paramref name="key"/> in the expanded list.</summary>
    public static string ListParameterName(int key, int column) {
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"k{key}_{column}");
    }

    /// <summary>The expanded text for <paramref name="count"/> keys.</summary>
    public string ListCommandText(int count) {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        var builder = new StringBuilder(_listPrefix, _listPrefix.Length + _listSuffix.Length + count * _columns * 10);
        for (var key = 0; key < count; key++) {
            if (key > 0) builder.Append(", ");
            if (_columns > 1) builder.Append('(');
            for (var column = 0; column < _columns; column++) {
                if (column > 0) builder.Append(", ");
                builder.Append('@').Append('k').Append(key).Append('_').Append(column);
            }

            if (_columns > 1) builder.Append(')');
        }

        return builder.Append(_listSuffix).ToString();
    }

    /// <summary>The array text with the row lock clause of <paramref name="mode"/>, composed once per mode.</summary>
    internal string LockedArrayCommandText(RowLockMode mode) {
        var clause = SqlSessionLocking.Clause(mode);
        // Two threads composing the same text at once store equal strings; the race is harmless.
        return _lockedTexts[(int)mode] ??= ArrayCommandText + clause;
    }
}
