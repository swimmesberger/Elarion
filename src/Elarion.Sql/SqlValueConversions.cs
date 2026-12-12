using System.ComponentModel;
using System.Data.Common;
using System.Runtime.CompilerServices;

namespace Elarion.Sql;

/// <summary>
/// The conversions an interpolated statement applies to a value before it binds it (spec 0017), so that
/// <c>WHERE id = {orderId}</c> binds the <see cref="Guid"/> a converter makes of a typed id and
/// <c>WHERE status = {OrderStatus.Shipped}</c> binds the enum as its column stores it, and the read that turns a
/// column back into the value (spec 0048), as a record's mapper reads it. The generator registers them,
/// once per assembly, from the records of the assembly, its <see cref="SqlConverterAttribute">[SqlConverter]</see>
/// declarations and its enums that declare <see cref="SqlEnumAttribute">[SqlEnum]</see>, when the assembly is loaded;
/// application code does not call this class.
/// </summary>
/// <remarks>
/// <para>
/// Every <see cref="DateTimeOffset"/> binds as its UTC instant, on every provider: PostgreSQL's <c>timestamptz</c>
/// accepts no other offset, and SQLite compares the text it stores, which orders correctly only when every value
/// has the same offset.
/// </para>
/// <para>
/// An enum that nothing registered is refused when the statement is built, on every provider: PostgreSQL binds no
/// enum, and SQLite would bind its number against a column that may hold its name and match nothing.
/// </para>
/// <para>
/// Two assemblies that register the same type must register the same conversion; the one loaded last wins.
/// </para>
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class SqlValueConversions {
    private static readonly Lock Gate = new();
    private static Dictionary<Type, Func<object, object?>> _boxed = [];

    /// <summary>Registers how a value of the reference type <typeparamref name="T"/> binds and reads. Called by generated code.</summary>
    /// <param name="toProvider">The value the provider binds for a non-null value.</param>
    /// <param name="toProviderArray">The array the provider binds for an array of values (<see cref="SqlArray"/>).</param>
    /// <param name="read">The value of a non-NULL column, read as a record's mapper reads a column of the type.</param>
    public static void Register<T>(Func<T, object?> toProvider, Func<T[], Array> toProviderArray,
        Func<DbDataReader, int, T> read) where T : class {
        RegisterCore(toProvider, toProviderArray, read);
    }

    /// <summary>
    /// Registers how a value of the value type <typeparamref name="T"/> binds and reads, its nullable form reading
    /// alike. Called by generated code.
    /// </summary>
    /// <param name="toProvider">The value the provider binds for a non-null value.</param>
    /// <param name="toProviderArray">The array the provider binds for an array of values (<see cref="SqlArray"/>).</param>
    /// <param name="read">The value of a non-NULL column, read as a record's mapper reads a column of the type.</param>
    public static void RegisterValue<T>(Func<T, object?> toProvider, Func<T[], Array> toProviderArray,
        Func<DbDataReader, int, T> read) where T : struct {
        RegisterCore(toProvider, toProviderArray, read);
        SqlValueConversion<T?>.Read = (reader, ordinal) => read(reader, ordinal);
    }

    private static void RegisterCore<T>(Func<T, object?> toProvider, Func<T[], Array> toProviderArray,
        Func<DbDataReader, int, T> read) where T : notnull {
        ArgumentNullException.ThrowIfNull(toProvider);
        ArgumentNullException.ThrowIfNull(toProviderArray);
        ArgumentNullException.ThrowIfNull(read);
        SqlValueConversion<T>.ToProvider = toProvider;
        SqlValueConversion<T>.ToProviderArray = toProviderArray;
        SqlValueConversion<T>.Read = read;
        lock (Gate) {
            var boxed = new Dictionary<Type, Func<object, object?>>(_boxed) {
                [typeof(T)] = value => toProvider((T)value)
            };
            Volatile.Write(ref _boxed, boxed);
        }
    }

    /// <summary>
    /// The value <paramref name="value"/> binds as, as an interpolated statement binds it: a registered conversion's
    /// result, a <see cref="DateTimeOffset"/> as its UTC instant, any other value as it is. Called by generated code.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <exception cref="NotSupportedException">An enum has no SQL storage.</exception>
    // The static type is known: a registered type takes one static field read, a primitive none beyond the type
    // tests the JIT folds away.
    public static object? ToProvider<T>(T value) {
        if (SqlValueConversion<T>.ToProvider is { } convert) return value is null ? null : convert(value);

        if (value is null) return null;

        if (typeof(T) == typeof(DateTimeOffset)) return Unsafe.As<T, DateTimeOffset>(ref value).ToUniversalTime();

        // A non-nullable value type: its runtime type is its static type, so nothing else can be registered for it.
        if (typeof(T).IsValueType && default(T) is not null) {
            if (typeof(T).IsEnum) throw UnregisteredEnum(typeof(T));

            return value;
        }

        return ToProviderBoxed(value);
    }

    // The static type is object, an interface, a Nullable<T> or a collection's element: the runtime type decides.
    internal static object? ToProviderBoxed(object? value) {
        switch (value) {
            case null or string or int or long or Guid or bool or decimal or double or short or byte or float
                or DateTime or DateOnly or TimeOnly or TimeSpan or byte[]:
                return value;
            case DateTimeOffset instant:
                return instant.ToUniversalTime();
        }

        var boxed = Volatile.Read(ref _boxed);
        if (boxed.Count > 0 && boxed.TryGetValue(value.GetType(), out var convert)) return convert(value);

        if (value is Enum) throw UnregisteredEnum(value.GetType());

        return value;
    }

    internal static Array ToProviderArray<T>(T[] values) {
        if (SqlValueConversion<T>.ToProviderArray is { } convert) return convert(values);

        if (typeof(T) == typeof(DateTimeOffset)) {
            var instants = Unsafe.As<DateTimeOffset[]>(values);
            var utc = new DateTimeOffset[instants.Length];
            for (var i = 0; i < instants.Length; i++) utc[i] = instants[i].ToUniversalTime();

            return utc;
        }

        if (typeof(T).IsEnum) throw UnregisteredEnum(typeof(T));

        return values;
    }

    internal static NotSupportedException UnregisteredEnum(Type type) {
        return new NotSupportedException(
            $"The enum '{type.FullName}' has no SQL storage: no [SqlRecord] of a loaded assembly maps it, it declares no "
            + "[SqlEnum], and no assembly declares a converter for it. Declare [SqlEnum(SqlEnumStorage.Text)] or "
            + "[SqlEnum(SqlEnumStorage.Number)] on the enum, or bind the value as its column stores it.");
    }
}

// One slot per type: the interpolation handler reads it through its static type argument, with no lookup.
internal static class SqlValueConversion<T> {
    internal static Func<T, object?>? ToProvider;

    internal static Func<T[], Array>? ToProviderArray;

    internal static Func<DbDataReader, int, T>? Read;
}
