using System.Text.Json.Serialization.Metadata;

namespace Elarion.Abstractions.Serialization;

/// <summary>
/// The runtime half of the one requiredness rule (ADR-0082): a nullable member is optional on the wire. System.Text.Json
/// with <c>RespectRequiredConstructorParameters</c> treats every constructor parameter without a default as required,
/// nullable or not, and honors the C# <c>required</c> modifier and <c>[JsonRequired]</c> the same way — while the
/// exported schema derives requiredness from nullability alone. This modifier makes the serializer agree with the
/// schema: an omitted nullable member binds <see langword="null"/> instead of failing with a missing-property error.
/// Non-nullable members keep the serializer's behavior (a constructor parameter default, or an initializer, is the
/// only way to make them optional), which is exactly what the schema exports. A member marked
/// <see cref="PresenceRequiredAttribute"/>, or a member of a type so marked, keeps the serializer's requiredness too
/// (ADR-0129), and the schema exports it as required.
/// </summary>
/// <remarks>
/// It is applied as a type-info modifier wrapped around every resolver of the canonical chain, so it works for
/// source-generated contexts too. The marker is read from the type's and the member's custom attributes, once per type
/// and options instance; attribute metadata survives trimming with the member it is declared on.
/// </remarks>
internal static class WireRequiredness {
    public static void Apply(JsonTypeInfo typeInfo) {
        if (typeInfo.Kind != JsonTypeInfoKind.Object) return;

        var typeMarked = typeInfo.Type.IsDefined(typeof(PresenceRequiredAttribute), inherit: false);
        foreach (var property in typeInfo.Properties)
            if (property.IsRequired && property.IsSetNullable && !typeMarked && !IsMarked(property))
                property.IsRequired = false;
    }

    /// <summary>
    /// Whether <paramref name="property"/> itself carries <see cref="PresenceRequiredAttribute"/>: on the property or
    /// field, or on the constructor parameter it binds to (a positional record's parameter without a
    /// <c>property:</c> target).
    /// </summary>
    internal static bool IsMarked(JsonPropertyInfo property) {
        return property.AttributeProvider?.IsDefined(typeof(PresenceRequiredAttribute), inherit: false) == true
               || property.AssociatedParameter?.AttributeProvider?.IsDefined(typeof(PresenceRequiredAttribute), false)
               == true;
    }
}
