using System.ComponentModel.DataAnnotations;
using System.Globalization;

namespace Elarion.Abstractions.Validation;

/// <summary>
/// Refuses a number with more than <see cref="Places"/> decimal places — the scale of a <c>numeric(p, s)</c> column,
/// which a database would otherwise round silently on write. Trailing zeros do not count: <c>1.50</c> has one decimal
/// place.
/// </summary>
/// <remarks>
/// <para>
/// A <see langword="null"/> value passes (put it on a nullable member to make the value optional). It applies to
/// <see cref="decimal"/>, <see cref="double"/>, <see cref="float"/> and the integer types, which always pass; a value of
/// any other type fails. <see cref="ValidationAttribute.ErrorMessage"/> replaces the default message, whose
/// placeholders are the member's display name (<c>{0}</c>) and <see cref="Places"/> (<c>{1}</c>).
/// </para>
/// <para>
/// The schema exporters write it as <c>multipleOf: 10^-Places</c> (<c>0.1</c> for one place), which the generated Zod
/// client checks with <c>.multipleOf</c>, so the client refuses the same values (ADR-0128). A
/// <see cref="RegularExpressionAttribute"/> cannot express it: it reads the value in the current culture and counts
/// trailing zeros.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [property: MaxDecimalPlaces(2, ErrorMessage = "At most two decimal places.")] decimal? Amount
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter, AllowMultiple = false)]
public sealed class MaxDecimalPlacesAttribute : ValidationAttribute {
    /// <summary>The largest scale a decimal can carry.</summary>
    private const int MaxScale = 28;

    /// <summary>Allows at most <paramref name="places"/> decimal places.</summary>
    /// <param name="places">The decimal places a value may have, 0 to 28.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="places"/> is outside 0 to 28.</exception>
    public MaxDecimalPlacesAttribute(int places)
        : base("The field {0} must have at most {1} decimal places.") {
        ArgumentOutOfRangeException.ThrowIfNegative(places);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(places, MaxScale);
        Places = places;
    }

    /// <summary>The decimal places a value may have.</summary>
    public int Places { get; }

    /// <summary>The step a value must be a multiple of: <c>10^-Places</c> (<c>0.01</c> for two places).</summary>
    public decimal Step => new(1, 0, 0, false, (byte)Places);

    /// <inheritdoc />
    public override bool IsValid(object? value) {
        return value switch {
            null => true,
            decimal number => Fits(number),
            double number => Fits(number),
            float number => Fits(number),
            byte or sbyte or short or ushort or int or uint or long or ulong => true,
            _ => false
        };
    }

    /// <inheritdoc />
    public override string FormatErrorMessage(string name) {
        return string.Format(CultureInfo.CurrentCulture, ErrorMessageString, name, Places);
    }

    // Beyond 1e28 a double has no fractional part, and casting it to decimal would overflow.
    private bool Fits(double number) {
        return double.IsFinite(number) && (Math.Abs(number) >= 1e28 || Fits((decimal)number));
    }

    private bool Fits(decimal number) {
        return decimal.Round(number, Places, MidpointRounding.ToZero) == number;
    }
}
