using System.Data.Common;

namespace Elarion.Sql;

/// <summary>
/// Reads one column as a value of a type, as a record's mapper reads a column of that type (spec 0048): a registered
/// conversion (a converter, an enum's storage), any other type by the provider's typed read. A value the provider
/// cannot read as the type fails; it is never <see langword="default"/>. <c>QueryValueAsync</c> and its siblings and
/// the single values and plain rows of declared queries (spec 0047) all read through it, so they read a column alike.
/// </summary>
internal static class SqlValueReader {
    /// <summary>
    /// The one column of the reader's one row: with <paramref name="orDefault"/>, <see langword="default"/> for no row
    /// or NULL; without it, no row throws and NULL throws unless <typeparamref name="T"/> is a nullable value type.
    /// </summary>
    /// <exception cref="InvalidOperationException">Other than one column, more than one row, or no row or NULL refused.</exception>
    public static async Task<T?> ReadOneAsync<T>(DbDataReader reader, bool orDefault, CancellationToken cancellationToken) {
        EnsureOneColumn(reader);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
            if (orDefault) return default;

            throw new InvalidOperationException(
                "The query returned no row but a single value was expected; answer a nullable type, or read with "
                + "QueryValueOrDefaultAsync, when the row may be missing.");
        }

        var value = orDefault ? ReadOrDefault<T>(reader, 0) : ReadRequired<T>(reader, 0);
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The query returned more than one row but a single value was expected.");

        return value;
    }

    /// <summary>The one column of every row; NULL is <see langword="default"/> when <paramref name="nullable"/>.</summary>
    /// <exception cref="InvalidOperationException">Other than one column, or NULL refused.</exception>
    public static async Task<List<T>> ReadAllAsync<T>(DbDataReader reader, bool nullable, CancellationToken cancellationToken) {
        EnsureOneColumn(reader);
        var values = new List<T>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            values.Add(ReadColumn<T>(reader, 0, nullable));

        return values;
    }

    /// <summary>
    /// A column: NULL is <see langword="default"/> when <paramref name="nullable"/>, and otherwise as
    /// <see cref="ReadRequired{T}"/> reads it.
    /// </summary>
    public static T ReadColumn<T>(DbDataReader reader, int ordinal, bool nullable) {
        return nullable ? ReadOrDefault<T>(reader, ordinal)! : ReadRequired<T>(reader, ordinal);
    }

    /// <summary>
    /// Fails unless <typeparamref name="T"/> can be read as a value, before the statement runs, so a query that returns
    /// no row or NULL refuses it too.
    /// </summary>
    /// <exception cref="NotSupportedException"><typeparamref name="T"/> is <see cref="object"/>, or an enum without a storage.</exception>
    public static void EnsureReadable<T>() {
        if (SqlValueConversion<T>.Read is not null) return;

        if (typeof(T) == typeof(object))
            throw new NotSupportedException(
                "A value is read as its type, not as object: name the type the column holds (long, string, Guid, …).");

        var type = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        if (type.IsEnum) throw SqlValueConversions.UnregisteredEnum(type);
    }

    /// <summary>Fails unless the result has exactly one column.</summary>
    /// <param name="reader">The reader, before its first row.</param>
    /// <exception cref="InvalidOperationException">The result has another number of columns.</exception>
    public static void EnsureOneColumn(DbDataReader reader) {
        if (reader.FieldCount != 1)
            throw new InvalidOperationException(
                $"The query returned {reader.FieldCount} columns but a single value was expected; select one column.");
    }

    /// <summary>
    /// The column's value, or <see langword="null"/> for NULL when <typeparamref name="T"/> is a nullable value type.
    /// </summary>
    /// <exception cref="InvalidOperationException">The column is NULL and <typeparamref name="T"/> cannot hold it.</exception>
    public static T ReadRequired<T>(DbDataReader reader, int ordinal) {
        if (!reader.IsDBNull(ordinal)) return Read<T>(reader, ordinal);

        // Nullable<V>: the run time cannot see a reference type's annotation, so only a nullable value type holds NULL.
        if (typeof(T).IsValueType && default(T) is null) return default!;

        throw new InvalidOperationException(
            $"The column '{reader.GetName(ordinal)}' is NULL, which '{typeof(T)}' cannot hold; read it as a nullable "
            + "type, or read with QueryValueOrDefaultAsync.");
    }

    /// <summary>The column's value, or <see langword="default"/> for NULL.</summary>
    public static T? ReadOrDefault<T>(DbDataReader reader, int ordinal) {
        return reader.IsDBNull(ordinal) ? default : Read<T>(reader, ordinal);
    }

    /// <summary>The value of a column that is not NULL, of a type <see cref="EnsureReadable{T}"/> accepted.</summary>
    /// <exception cref="InvalidCastException">The provider cannot read the column as <typeparamref name="T"/>.</exception>
    private static T Read<T>(DbDataReader reader, int ordinal) {
        if (SqlValueConversion<T>.Read is { } read) return read(reader, ordinal);

        try {
            return reader.GetFieldValue<T>(ordinal);
        }
        catch (Exception exception) when (exception is InvalidCastException or FormatException or OverflowException) {
            throw new InvalidCastException(
                $"The column '{reader.GetName(ordinal)}' of type '{reader.GetDataTypeName(ordinal)}' cannot be read as "
                + $"'{typeof(T)}'; read it as the type the column holds, or cast it in the SQL.", exception);
        }
    }
}
