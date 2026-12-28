using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Validation;

namespace Elarion.Fields;

/// <summary>
/// Describes a value from its type for a form (<see cref="ValueField"/>). The names, the choices of an enum and whether a
/// record is written as an object come from the canonical JSON options, so the field asks for what a call takes.
/// </summary>
/// <remarks>
/// It reads the metadata System.Text.Json generated for the type, also the validation attributes and the descriptions of a
/// record's members, which native AOT keeps for the types a <c>JsonSerializerContext</c> names. So it scans no type, and
/// works in an application published with native AOT.
/// </remarks>
public static class ValueFields {
    /// <summary>Describes the values of <paramref name="type"/>.</summary>
    /// <param name="type">The type; the canonical JSON options must know it.</param>
    /// <param name="serialization">The canonical JSON options.</param>
    /// <param name="limits">The validation attributes of the declaration that holds the value; those of a record's members are read from the record.</param>
    /// <param name="isNullable">Whether the declaration takes <c>null</c>; a nullable value type does by itself.</param>
    /// <exception cref="NotSupportedException">The JSON options have no metadata for the type.</exception>
    public static ValueField Describe(
        Type type, IElarionJsonSerialization serialization, IReadOnlyList<ValidationAttribute>? limits = null, bool isNullable = true) {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(serialization);

        var field = Limit(new ValueField { Kind = ValueFieldKind.Json }, type, limits ?? [], isNullable, serialization);
        if (field.Kind is not ValueFieldKind.Json) return field;

        var info = serialization.GetTypeInfo(Nullable.GetUnderlyingType(type) ?? type);
        return info.Kind == JsonTypeInfoKind.Object
            ? field with { Kind = ValueFieldKind.Record, Members = [.. Members(info, serialization)] }
            : field;
    }

    private static IEnumerable<ValueFieldMember> Members(JsonTypeInfo info, IElarionJsonSerialization serialization) {
        foreach (var property in info.Properties) {
            // A member nothing can write, such as one computed from the others, is no part of the form.
            if (property.Set is null && property.AssociatedParameter is null || property.IsExtensionData) continue;

            var parameter = property.AssociatedParameter;
            var attributes = Attributes(property.AttributeProvider).Concat(Attributes(parameter?.AttributeProvider)).ToArray();
            var isNullable = property.IsSetNullable && parameter is not { IsNullable: false };
            // What the reader refuses to leave out: a required member, or a constructor parameter without a default.
            var mustBeGiven = property.IsRequired || parameter is { IsMemberInitializer: false, HasDefaultValue: false };
            yield return Limit(
                new ValueFieldMember {
                    Kind = ValueFieldKind.Json,
                    Name = property.Name,
                    Description = attributes.OfType<DescriptionAttribute>().FirstOrDefault()?.Description
                },
                property.PropertyType, [.. attributes.OfType<ValidationAttribute>()], isNullable || !mustBeGiven, serialization);
        }
    }

    private static IEnumerable<object> Attributes(ICustomAttributeProvider? provider) {
        return provider?.GetCustomAttributes(true) ?? [];
    }

    // The kind by the type, narrowed by the declaration's attributes. Json where the type is no single value.
    private static T Limit<T>(
        T shape, Type declared, IReadOnlyList<ValidationAttribute> limits, bool isNullable, IElarionJsonSerialization serialization)
        where T : ValueShape {
        var type = Nullable.GetUnderlyingType(declared) ?? declared;
        shape = shape with {
            Kind = KindOf(type),
            IsRequired = !isNullable && Nullable.GetUnderlyingType(declared) is null,
            Choices = type.IsEnum && !type.IsDefined(typeof(FlagsAttribute), false) ? EnumChoices(type, serialization) : null
        };
        if (shape.Choices is not null) shape = shape with { Kind = ValueFieldKind.Choice };

        foreach (var limit in limits)
            shape = limit switch {
                RequiredAttribute { AllowEmptyStrings: false } when type == typeof(string) =>
                    shape with { IsRequired = true, MinLength = Math.Max(shape.MinLength ?? 0, 1) },
                RequiredAttribute => shape with { IsRequired = true },
                RangeAttribute range => shape with {
                    Minimum = Text(range.Minimum), Maximum = Text(range.Maximum),
                    MinimumIsExclusive = range.MinimumIsExclusive, MaximumIsExclusive = range.MaximumIsExclusive
                },
                MaxDecimalPlacesAttribute { Places: var places } => shape with { MaxDecimalPlaces = places },
                StringLengthAttribute length => shape with {
                    MinLength = length.MinimumLength > 0 ? length.MinimumLength : shape.MinLength, MaxLength = length.MaximumLength
                },
                LengthAttribute length => shape with { MinLength = length.MinimumLength, MaxLength = length.MaximumLength },
                MinLengthAttribute length => shape with { MinLength = length.Length },
                MaxLengthAttribute { Length: >= 0 } length => shape with { MaxLength = length.Length },
                RegularExpressionAttribute expression => shape with { Pattern = expression.Pattern },
                AllowedValuesAttribute allowed => shape with {
                    Kind = ValueFieldKind.Choice,
                    Choices = [.. allowed.Values.OfType<object>().Select(value => Choice(value, type, serialization)).OfType<ValueChoice>()]
                },
                _ => shape
            };

        return shape;
    }

    private static ValueFieldKind KindOf(Type type) {
        if (type.IsEnum) return ValueFieldKind.Json;

        return Type.GetTypeCode(type) switch {
            TypeCode.String or TypeCode.Char => ValueFieldKind.Text,
            TypeCode.Boolean => ValueFieldKind.Boolean,
            TypeCode.SByte or TypeCode.Byte or TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32
                or TypeCode.Int64 or TypeCode.UInt64 => ValueFieldKind.Integer,
            TypeCode.Single or TypeCode.Double or TypeCode.Decimal => ValueFieldKind.Decimal,
            TypeCode.DateTime => ValueFieldKind.DateTime,
            _ when type == typeof(DateTimeOffset) => ValueFieldKind.DateTime,
            _ when type == typeof(DateOnly) => ValueFieldKind.Date,
            _ when type == typeof(TimeOnly) => ValueFieldKind.Time,
            _ when type == typeof(TimeSpan) => ValueFieldKind.Duration,
            _ when type == typeof(Guid) || type == typeof(Uri) => ValueFieldKind.Text,
            _ => ValueFieldKind.Json
        };
    }

    // Each member as the JSON options write it: its name, a name of its own, or its number.
    private static ValueChoice[] EnumChoices(Type type, IElarionJsonSerialization serialization) {
        var values = Enum.GetValuesAsUnderlyingType(type);
        var choices = new List<ValueChoice>(values.Length);
        foreach (var value in values) {
            var member = Enum.ToObject(type, value);
            // Two members may share a value.
            if (Choice(member, type, serialization) is { } choice && choices.All(known => known.Name != choice.Name)) choices.Add(choice);
        }

        return [.. choices];
    }

    private static ValueChoice? Choice(object value, Type type, IElarionJsonSerialization serialization) {
        // [AllowedValues(1, 2)] on a decimal holds ints: the value is written as what it is compared with, a number either way.
        var info = serialization.GetTypeInfo(value.GetType() == type ? type : value.GetType());
        return new ValueChoice {
            Value = JsonSerializer.SerializeToElement(value, info), Name = Text(value)
        };
    }

    // A bound of a range is the attribute's text until its first check, and a value of the type from then on.
    private static string Text(object value) {
        return value switch {
            string text => text,
            DateOnly or TimeOnly or DateTime or DateTimeOffset => ((IFormattable)value).ToString("O", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };
    }
}
