using System.Collections;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Elarion.Abstractions.Serialization;

/// <summary>
/// Keeps an enum value that is no declared member out of a deserialized object (ADR-0130). System.Text.Json's enum
/// converters, the source-generated string converter included, read any number of the underlying type, a numeric
/// string and a comma list, so <c>99</c> arrives as an undefined value although the exported schema lists the member
/// names only. This modifier checks every enum member of an object once the object is read and fails the read with a
/// <see cref="JsonException"/> that carries the member's wire name under <see cref="MemberKey"/>.
/// </summary>
/// <remarks>
/// <para>
/// Checked are members whose type is an enum, a nullable enum, or an array, a list or a dictionary of them (the
/// dictionary's values and keys). A <c>[Flags]</c> enum admits every combination of its declared members. A defined
/// value stays accepted however it was written: the guarantee is about what a handler receives, not about the
/// spelling.
/// </para>
/// <para>
/// It is a type-info modifier and not a converter because a converter for an enum needs the closed generic type,
/// which cannot be created for a value type without runtime code generation. The check reads the member through the
/// property metadata's getter, so it holds for constructor parameters, setters and source-generated contexts alike.
/// </para>
/// </remarks>
internal static class WireEnums {
    /// <summary>The <see cref="Exception.Data"/> key under which a refused read names the member, by its wire name.</summary>
    internal const string MemberKey = "Elarion.Member";

    private static readonly ConcurrentDictionary<Type, ulong> FlagMasks = new();

    public static void Apply(JsonTypeInfo typeInfo) {
        if (typeInfo.Kind != JsonTypeInfoKind.Object) return;

        List<Check>? checks = null;
        foreach (var property in typeInfo.Properties) {
            if (property.Get is not { } get || EnumTypeOf(property.PropertyType) is not { } enumType) continue;

            (checks ??= []).Add(new Check(property.Name, get, enumType));
        }

        if (checks is null) return;

        var members = checks.ToArray();
        var prior = typeInfo.OnDeserialized;
        typeInfo.OnDeserialized = instance => {
            prior?.Invoke(instance);
            foreach (var member in members)
                if (!IsDeclared(member.Get(instance), member.EnumType))
                    throw new JsonException($"The value of '{member.Name}' is not a declared member of its enum.") {
                        Data = { [MemberKey] = member.Name }
                    };
        };
    }

    // The enum a member carries: its own type, the type under Nullable<>, or the element, key or value type of an
    // array or a generic collection.
    private static Type? EnumTypeOf(Type type) {
        if (type.IsEnum) return type;
        if (Nullable.GetUnderlyingType(type) is { } underlying) return underlying.IsEnum ? underlying : null;
        if (type.IsArray) return type.GetElementType() is { } element ? EnumTypeOf(element) : null;
        if (!type.IsGenericType || type == typeof(string)) return null;

        foreach (var argument in type.GetGenericArguments())
            if (EnumTypeOf(argument) is { } found)
                return found;

        return null;
    }

    private static bool IsDeclared(object? value, Type enumType) {
        switch (value) {
            case null:
                return true;
            case Enum single:
                return single.GetType() != enumType || IsDeclaredValue(single, enumType);
            case IDictionary dictionary:
                return AllDeclared(dictionary.Keys, enumType) && AllDeclared(dictionary.Values, enumType);
            case IEnumerable items:
                return AllDeclared(items, enumType);
            default:
                return true;
        }
    }

    private static bool AllDeclared(IEnumerable items, Type enumType) {
        foreach (var item in items)
            if (!IsDeclared(item, enumType))
                return false;

        return true;
    }

    private static bool IsDeclaredValue(Enum value, Type enumType) {
        if (Enum.IsDefined(enumType, value)) return true;
        if (!enumType.IsDefined(typeof(FlagsAttribute), false)) return false;

        var mask = FlagMasks.GetOrAdd(enumType, static type => {
            ulong all = 0;
            foreach (var declared in Enum.GetValuesAsUnderlyingType(type)) all |= Bits(declared);
            return all;
        });
        return (Bits(value) & ~mask) == 0;
    }

    private static ulong Bits(object value) {
        return Convert.GetTypeCode(value) switch {
            TypeCode.SByte => unchecked((ulong)(sbyte)Convert.ChangeType(value, TypeCode.SByte)),
            TypeCode.Int16 => unchecked((ulong)(short)Convert.ChangeType(value, TypeCode.Int16)),
            TypeCode.Int32 => unchecked((ulong)(int)Convert.ChangeType(value, TypeCode.Int32)),
            TypeCode.Int64 => unchecked((ulong)(long)Convert.ChangeType(value, TypeCode.Int64)),
            _ => Convert.ToUInt64(value)
        };
    }

    private readonly record struct Check(string Name, Func<object, object?> Get, Type EnumType);
}
