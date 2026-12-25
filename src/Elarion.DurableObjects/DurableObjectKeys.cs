using System.Globalization;

namespace Elarion.DurableObjects;

/// <summary>
/// The text of an object's key in its row and in its alarm's message (spec 0074, FR-005): a string as it is, a
/// <see cref="Guid"/> in its <c>D</c> format, an integral value in invariant digits.
/// </summary>
internal static class DurableObjectKeys {
    /// <summary>The stored text of <paramref name="key"/>.</summary>
    /// <exception cref="NotSupportedException">The key type is not a string, a <see cref="Guid"/> or an integral type.</exception>
    public static string Format<TKey>(TKey key) where TKey : notnull {
        return key switch {
            string text => text,
            Guid guid => guid.ToString("D"),
            long value => value.ToString(CultureInfo.InvariantCulture),
            int value => value.ToString(CultureInfo.InvariantCulture),
            short value => value.ToString(CultureInfo.InvariantCulture),
            byte value => value.ToString(CultureInfo.InvariantCulture),
            sbyte value => value.ToString(CultureInfo.InvariantCulture),
            ulong value => value.ToString(CultureInfo.InvariantCulture),
            uint value => value.ToString(CultureInfo.InvariantCulture),
            ushort value => value.ToString(CultureInfo.InvariantCulture),
            _ => throw Unsupported(typeof(TKey))
        };
    }

    /// <summary>The key stored as <paramref name="text"/>.</summary>
    /// <exception cref="FormatException">The text is no key of <typeparamref name="TKey"/>.</exception>
    public static TKey Parse<TKey>(string text) where TKey : notnull {
        var invariant = CultureInfo.InvariantCulture;
        object key = typeof(TKey) switch {
            var t when t == typeof(string) => text,
            var t when t == typeof(Guid) => Guid.ParseExact(text, "D"),
            var t when t == typeof(long) => long.Parse(text, NumberStyles.Integer, invariant),
            var t when t == typeof(int) => int.Parse(text, NumberStyles.Integer, invariant),
            var t when t == typeof(short) => short.Parse(text, NumberStyles.Integer, invariant),
            var t when t == typeof(byte) => byte.Parse(text, NumberStyles.Integer, invariant),
            var t when t == typeof(sbyte) => sbyte.Parse(text, NumberStyles.Integer, invariant),
            var t when t == typeof(ulong) => ulong.Parse(text, NumberStyles.Integer, invariant),
            var t when t == typeof(uint) => uint.Parse(text, NumberStyles.Integer, invariant),
            var t when t == typeof(ushort) => ushort.Parse(text, NumberStyles.Integer, invariant),
            _ => throw Unsupported(typeof(TKey))
        };
        return (TKey)key;
    }

    /// <summary>
    /// <paramref name="key"/>, given to <c>IDurableObjects.Get</c> as a string, a <see cref="Guid"/> or a <see cref="long"/>,
    /// as the key type the class declares; <see langword="false"/> when the two do not match.
    /// </summary>
    /// <exception cref="OverflowException">An integral key does not fit the declared type.</exception>
    public static bool TryConvert<TKey>(object key, out TKey converted) where TKey : notnull {
        if (key is TKey same) {
            converted = same;
            return true;
        }

        if (key is long value) {
            object? narrowed = typeof(TKey) switch {
                var t when t == typeof(int) => checked((int)value),
                var t when t == typeof(short) => checked((short)value),
                var t when t == typeof(byte) => checked((byte)value),
                var t when t == typeof(sbyte) => checked((sbyte)value),
                var t when t == typeof(ulong) => checked((ulong)value),
                var t when t == typeof(uint) => checked((uint)value),
                var t when t == typeof(ushort) => checked((ushort)value),
                _ => null
            };
            if (narrowed is not null) {
                converted = (TKey)narrowed;
                return true;
            }
        }

        converted = default!;
        return false;
    }

    private static NotSupportedException Unsupported(Type type) {
        return new NotSupportedException(
            $"A durable object's key is a string, a Guid or an integral value, not '{type.FullName}' (spec 0074, FR-005).");
    }
}
