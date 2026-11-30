using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;

namespace Elarion.Abstractions.Validation;

/// <summary>
/// A <see cref="RangeAttribute"/> whose bounds are <see cref="decimal"/> members of a class, named instead of copied.
/// C# admits no <see cref="decimal"/> attribute argument, so the BCL attribute takes a decimal bound only as text
/// (<c>[Range(typeof(decimal), "1", "999.9")]</c>) or as a <see cref="double"/>, which cannot hold every decimal: both
/// copy the bound beside the decimal constant the rest of the code reads. This attribute reads the constant itself.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="MinimumMember"/> and <see cref="MaximumMember"/> name static members of <see cref="DeclaringType"/> of
/// type <see cref="decimal"/>: a <c>const decimal</c>, a <c>static readonly decimal</c> field or a static
/// <see cref="decimal"/> property, public or not. Pass them with <c>nameof</c>, so a rename keeps them in step. A name
/// that is no such member fails when the attribute is created: on the first validation, and when the schema is exported
/// at build time.
/// </para>
/// <para>
/// Being a <see cref="RangeAttribute"/>, it behaves as one everywhere: the validation decorator enforces it, a
/// <see langword="null"/> value passes (put it on a nullable member to make the value optional), its
/// <see cref="ValidationAttribute.ErrorMessage"/> is the message, <see cref="RangeAttribute.MinimumIsExclusive"/> and
/// <see cref="RangeAttribute.MaximumIsExclusive"/> apply, and the schema exporters write <c>minimum</c>/<c>maximum</c>
/// (or the exclusive keywords) from the exact decimal, which the generated Zod client checks (ADR-0128). Bounds and
/// values are compared as decimals, in the invariant culture.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public static class CylinderLength {
///     public const decimal MinMm = 1m;
///     public const decimal MaxMm = 999.9m;
/// }
///
/// public sealed record UpdateCylinder(
///     [property: DecimalRange(typeof(CylinderLength), nameof(CylinderLength.MinMm), nameof(CylinderLength.MaxMm),
///         ErrorMessage = "The length must be between 1 and 999.9 mm.")]
///     [property: MaxDecimalPlaces(1)]
///     decimal? LengthMm) : ICommand;
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter, AllowMultiple = false)]
public sealed class DecimalRangeAttribute : RangeAttribute {
    private const DynamicallyAccessedMemberTypes BoundMembers =
        DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields
        | DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.NonPublicProperties;

    private readonly decimal _minimum;
    private readonly decimal _maximum;

    /// <summary>Bounds a decimal member by two decimal members of <paramref name="declaringType"/>.</summary>
    /// <param name="declaringType">The type that declares the bounds.</param>
    /// <param name="minimum">The name of the static decimal member holding the lower bound.</param>
    /// <param name="maximum">The name of the static decimal member holding the upper bound.</param>
    /// <exception cref="InvalidOperationException">A name is no static <see cref="decimal"/> member of the type.</exception>
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The base constructor needs the type's TypeConverter only to parse the bounds and convert the "
                        + "value; IsValid is overridden to compare decimals directly, and decimal's converter is "
                        + "intrinsic in any case.")]
    public DecimalRangeAttribute(
        [DynamicallyAccessedMembers(BoundMembers)] Type declaringType, string minimum, string maximum)
        : base(typeof(decimal), Bound(declaringType, minimum), Bound(declaringType, maximum)) {
        // Still the rendered text here: the base converts its bounds to decimals only once it formats a message.
        _minimum = decimal.Parse((string)Minimum, CultureInfo.InvariantCulture);
        _maximum = decimal.Parse((string)Maximum, CultureInfo.InvariantCulture);
        DeclaringType = declaringType;
        MinimumMember = minimum;
        MaximumMember = maximum;
        // The bounds are rendered in the invariant culture; the value is a decimal already, so its conversion is too.
        ParseLimitsInInvariantCulture = true;
        ConvertValueInInvariantCulture = true;
    }

    /// <summary>The type that declares the bounds.</summary>
    public Type DeclaringType { get; }

    /// <summary>The name of the member holding the lower bound.</summary>
    public string MinimumMember { get; }

    /// <summary>The name of the member holding the upper bound.</summary>
    public string MaximumMember { get; }

    /// <inheritdoc />
    /// <remarks>
    /// Compares as decimals, without the base attribute's <see cref="System.ComponentModel.TypeConverter"/>: a
    /// <see langword="null"/> value passes, a number of another numeric type is converted to <see cref="decimal"/>, and
    /// any other value fails.
    /// </remarks>
    public override bool IsValid(object? value) {
        if (value is null) return true;

        decimal number;
        try {
            number = value switch {
                decimal exact => exact,
                double or float or byte or sbyte or short or ushort or int or uint or long or ulong =>
                    Convert.ToDecimal(value, CultureInfo.InvariantCulture),
                _ => throw new FormatException()
            };
        }
        catch (Exception ex) when (ex is FormatException or OverflowException) {
            return false;
        }

        return (MinimumIsExclusive ? number > _minimum : number >= _minimum)
               && (MaximumIsExclusive ? number < _maximum : number <= _maximum);
    }

    private static string Bound([DynamicallyAccessedMembers(BoundMembers)] Type declaringType, string name) {
        ArgumentNullException.ThrowIfNull(declaringType);
        ArgumentException.ThrowIfNullOrEmpty(name);

        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        // A const decimal is no metadata literal: the compiler emits a static readonly field with [DecimalConstant],
        // which GetValue reads like any other static field.
        var value = declaringType.GetField(name, flags) is { FieldType: var fieldType } field && fieldType == typeof(decimal)
            ? field.GetValue(null)
            : declaringType.GetProperty(name, flags) is { PropertyType: var propertyType, CanRead: true } property
              && propertyType == typeof(decimal)
                ? property.GetValue(null)
                : null;

        return value is decimal bound
            ? bound.ToString(CultureInfo.InvariantCulture)
            : throw new InvalidOperationException(
                $"[DecimalRange] names '{name}', which is no static decimal field or property of '{declaringType}'.");
    }
}
