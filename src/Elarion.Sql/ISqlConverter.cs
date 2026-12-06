namespace Elarion.Sql;

/// <summary>
/// A converter between a type the application owns and a column type the provider binds (spec 0017): a strongly
/// typed id over a <see cref="Guid"/>, a value object over a <see cref="string"/>. The generated mapper calls the two
/// static methods; nothing is registered as a service and nothing is resolved by reflection.
/// </summary>
/// <typeparam name="TValue">The application's type.</typeparam>
/// <typeparam name="TProvider">The column type: one of the supported scalar column types (a primitive,
/// <see cref="Guid"/>, a date or time type, <c>byte[]</c>).</typeparam>
/// <remarks>
/// <para>
/// Declare a converter once for the assembly, <c>[assembly: SqlConverter(typeof(OrderIdConverter))]</c>, so that every
/// record of the assembly maps the type and an interpolated statement binds it; or on one property,
/// <c>[SqlConverter(typeof(…))]</c>, which applies to that record's mapper and statements only. A type may be its own
/// converter: one that implements <c>ISqlConverter&lt;TSelf, TProvider&gt;</c> for itself needs no declaration.
/// </para>
/// <para>
/// Neither method receives <see langword="null"/>: the generated code handles a null value of a nullable property
/// before it calls them.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public readonly record struct OrderId(Guid Value) : ISqlConverter&lt;OrderId, Guid&gt; {
///     public static Guid ToProvider(OrderId value) => value.Value;
///     public static OrderId FromProvider(Guid value) => new(value);
/// }
/// </code>
/// </example>
public interface ISqlConverter<TValue, TProvider> {
    /// <summary>The value the provider binds for <paramref name="value"/>.</summary>
    static abstract TProvider ToProvider(TValue value);

    /// <summary>The application's value for the column value <paramref name="value"/>.</summary>
    static abstract TValue FromProvider(TProvider value);
}
