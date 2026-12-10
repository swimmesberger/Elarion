namespace Elarion.Abstractions.Serialization;

/// <summary>
/// Announces a <c>JsonSerializerContext</c> of this assembly whose metadata modules share:
/// <c>[assembly: SharedJsonContext(typeof(FormattingJsonContext))]</c> (ADR-0180).
/// </summary>
/// <remarks>
/// <para>
/// A module whose contract types reach a type the context covers leaves that type out of its generated JSON metadata
/// and contributes the context's <c>Default</c> instance through its registration instead, once however many modules
/// contribute it. The context covers the types listed here and the types its <c>[JsonSerializable]</c> attributes list,
/// when they are declared in this assembly or are arrays, collections or nullables of such types.
/// </para>
/// <para>
/// Elarion's generator writes this attribute for the metadata it generates under <see cref="SharedJsonMetadataAttribute"/>.
/// Write it by hand for a source-generated context of a shared library, which needs no Elarion generator: the context
/// must be <see langword="public"/>, with a public static <c>Default</c> instance, as System.Text.Json's generator writes
/// it (<c>ELRPC030</c> refuses one that is not).
/// </para>
/// </remarks>
/// <param name="context">The context, a <c>JsonSerializerContext</c> with a public static <c>Default</c>.</param>
/// <param name="types">Types the context covers beyond the ones its <c>[JsonSerializable]</c> attributes list.</param>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class SharedJsonContextAttribute(Type context, params Type[] types) : Attribute {
    /// <summary>The context modules contribute.</summary>
    public Type Context { get; } = context;

    /// <summary>The types the context covers beyond the ones its <c>[JsonSerializable]</c> attributes list.</summary>
    public IReadOnlyList<Type> Types { get; } = types;
}
