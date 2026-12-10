using System.ComponentModel;

namespace Elarion.Abstractions.Serialization;

/// <summary>
/// Which properties of the types a JSON metadata source describes are declared with an initializer that states a value
/// (<c>= 50</c>, <c>= Kind.First</c>, <c>= false</c>, <c>= []</c>), a fact System.Text.Json's metadata does not carry.
/// Elarion's generated JSON metadata implements it (ADR-0149, ADR-0184); the schema export reads it from a type's
/// <c>JsonTypeInfo.OriginatingResolver</c>, so a request member with an initializer is optional to send even when the
/// initializer equals the CLR default.
/// </summary>
/// <remarks>
/// Written by the generator from source; an application does not implement it. Metadata without it (a hand-written
/// <c>JsonSerializerContext</c>, the reflection resolver) is probed on a constructed instance instead.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IJsonMemberInitializers {
    /// <summary>
    /// Whether <paramref name="property"/> of <paramref name="type"/> is declared with an initializer that states a value;
    /// <c>= null</c> and <c>= default</c> state none.
    /// </summary>
    /// <param name="type">The described type.</param>
    /// <param name="property">The CLR name of the property.</param>
    /// <returns><see langword="true"/> when the declaration has such an initializer.</returns>
    bool HasInitializer(Type type, string property);
}
