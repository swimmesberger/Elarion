using System.ComponentModel;
using System.Globalization;

namespace Elarion.Scheduling;

/// <summary>
/// Reads the durations of <c>[Schedule(Every = …)]</c> and <c>[NodeTimer]</c>: invariant <see cref="TimeSpan"/> text
/// (<c>"00:05:00"</c>), or a number with <c>ms</c>, <c>s</c>, <c>m</c>, <c>h</c> or <c>d</c> (<c>"5m"</c>, <c>"1.5s"</c>).
/// The generators read the same format at build time. For the framework's packages, whose configuration has durations too.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class Durations {
    /// <summary>Reads <paramref name="value"/>, whatever its sign; the caller decides which values it accepts.</summary>
    /// <exception cref="FormatException">The text is neither a time span nor a number with a unit.</exception>
    /// <exception cref="OverflowException">The duration is longer than a <see cref="TimeSpan"/> holds.</exception>
    public static TimeSpan Parse(string value) {
        // Invariant, so the server's culture does not change what a configured value means.
        if (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var parsed))
            return parsed;

        string numberText;
        Func<double, TimeSpan>? factory;
        if (value.EndsWith("ms", StringComparison.OrdinalIgnoreCase)) {
            numberText = value[..^2];
            factory = TimeSpan.FromMilliseconds;
        }
        else {
            numberText = value.Length > 0 ? value[..^1] : value;
            factory = value.Length > 0
                ? value[^1] switch {
                    'd' or 'D' => TimeSpan.FromDays,
                    'h' or 'H' => TimeSpan.FromHours,
                    'm' or 'M' => TimeSpan.FromMinutes,
                    's' or 'S' => TimeSpan.FromSeconds,
                    _ => null
                }
                : null;
        }

        if (factory is null ||
            numberText.Length == 0 ||
            !double.TryParse(numberText, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var amount))
            throw new FormatException(
                $"Duration '{value}' is invalid. Use invariant TimeSpan text or a number with the suffix ms, s, m, h, or d.");

        return factory(amount);
    }
}
