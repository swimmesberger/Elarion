using System.Collections.Frozen;
using Elarion.Abstractions;

namespace Elarion.Paging;

/// <summary>
/// The allowed keys of a list's sort, how many of them one sort may combine, and the grammar every requested sort is
/// read by: one key or a comma-separated list of keys, each <c>key</c>, <c>+key</c> (ascending) or <c>-key</c>
/// (descending), matched case-insensitively. The base of the sort maps of both persistence tiers —
/// <see cref="SortMap{T}"/> over an <see cref="IQueryable{T}"/> and the SQL tier's <c>SqlSortMap&lt;T&gt;</c> — so a
/// sort reads, refuses and exports the same on either.
/// </summary>
/// <remarks>
/// A derived map binds each key to what it sorts by; this base owns only the keys. The JSON-RPC schema exports
/// <see cref="Keys"/> and <see cref="MaxLevels"/> of the one static field a handler declares whose type derives from
/// this class (ADR-0100), so a client reads the allowed keys instead of copying them.
/// </remarks>
public abstract class SortKeySet {
    /// <summary>The number of keys a sort may combine unless the builder sets another (<see cref="MaxLevels"/>).</summary>
    public const int DefaultMaxLevels = 3;

    private readonly FrozenDictionary<string, int> _indexes;

    /// <summary>Creates the set over the keys in declaration order, exactly one of them the default.</summary>
    /// <param name="keys">The allowed keys in declaration order; keys are distinct, compared case-insensitively.</param>
    /// <param name="maxLevels">The most keys one sort may combine, at least 1.</param>
    /// <exception cref="ArgumentException">No key, two keys that differ only in case, or not exactly one default.</exception>
    protected SortKeySet(IReadOnlyList<SortKey> keys, int maxLevels) {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLevels, 1);
        if (keys.Count == 0) throw new ArgumentException("A sort needs at least one key.", nameof(keys));

        var indexes = new Dictionary<string, int>(keys.Count, StringComparer.OrdinalIgnoreCase);
        var defaultIndex = -1;
        for (var i = 0; i < keys.Count; i++) {
            if (!indexes.TryAdd(keys[i].Key, i))
                throw new ArgumentException($"The sort key '{keys[i].Key}' is declared twice.", nameof(keys));

            if (!keys[i].IsDefault) continue;

            if (defaultIndex >= 0) throw new ArgumentException("A sort has exactly one default key.", nameof(keys));

            defaultIndex = i;
        }

        if (defaultIndex < 0) throw new ArgumentException("A sort has exactly one default key.", nameof(keys));

        _indexes = indexes.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        Keys = keys;
        MaxLevels = maxLevels;
        DefaultIndex = defaultIndex;
    }

    /// <summary>
    /// The allowed sort keys in declaration order (the default key first when it was declared first), each with the
    /// direction a bare key applies. A client that builds sort parameters reads this — for example to send <c>+key</c>
    /// for ascending on a key whose declared direction is descending — instead of mirroring the declarations by hand.
    /// </summary>
    public IReadOnlyList<SortKey> Keys { get; }

    /// <summary>The most keys one sort may combine (<c>+city,-name</c> is two); <see cref="DefaultMaxLevels"/> unless set.</summary>
    public int MaxLevels { get; }

    /// <summary>The position in <see cref="Keys"/> of the default key, applied when a sort is blank or refused.</summary>
    protected int DefaultIndex { get; }

    /// <summary>
    /// Checks that <paramref name="sort"/> is allowed (or is blank, meaning the default sort) and answers a refused one
    /// with a validation failure — the strict counterpart of a map's silent fallback, for a handler where a bad sort is
    /// a client bug to report rather than mask. Call it before paging.
    /// </summary>
    /// <param name="sort">
    /// The requested sort: one or more comma-separated keys, each <c>key</c>, <c>+key</c> or <c>-key</c>, or blank for
    /// the default.
    /// </param>
    /// <param name="field">
    /// The wire-named request field the sort came from; the failure's field error is keyed by it, so a client marks
    /// that field.
    /// </param>
    /// <param name="message">
    /// Formats the message of a refusal — the hook for an application that shows its own wording or language. Without
    /// it the message is English and names the allowed keys.
    /// </param>
    /// <returns>
    /// <see langword="null"/> when the sort is allowed; otherwise an <see cref="ErrorKind.Validation"/> error with the
    /// code <see cref="PagingErrorCodes.SortKeyUnknown"/> and a field error. Declare it on the handler with
    /// <c>[ProducesError(PagingErrorCodes.SortKeyUnknown, ErrorKind.Validation)]</c>.
    /// </returns>
    /// <example>
    /// <code>
    /// if (Sort.Validate(request.Sort) is { } badSort) return badSort;
    /// </code>
    /// </example>
    public AppError? Validate(string? sort, string field = "sort", Func<SortRefusal, string>? message = null) {
        ArgumentNullException.ThrowIfNull(field);
        if (ParseLevels(sort, out _) is not { } refusal) return null;

        var text = message is null ? DefaultMessage(refusal) : message(refusal);
        return AppError.Validation(
            text,
            new Dictionary<string, string[]> { [field] = [text] },
            PagingErrorCodes.SortKeyUnknown);
    }

    /// <summary>
    /// Reads <paramref name="sort"/> into its levels: <see langword="null"/> levels for a blank sort (the default), else
    /// one level per key, left to right. Returns the refusal when the sort is not allowed: an unknown or empty key, a key
    /// named twice, or more keys than <see cref="MaxLevels"/>. The level count is checked before any key is looked up,
    /// so a hostile sort of many keys costs one pass over the text.
    /// </summary>
    protected SortRefusal? ParseLevels(string? sort, out SortLevel[]? levels) {
        levels = null;
        if (string.IsNullOrWhiteSpace(sort)) return null;

        var count = sort.AsSpan().Count(',') + 1;
        if (count > MaxLevels) return Refuse(SortRefusalReason.TooManyKeys, null);

        var parsed = new SortLevel[count];
        var lookup = _indexes.GetAlternateLookup<ReadOnlySpan<char>>();
        var remaining = sort.AsSpan();
        for (var i = 0; i < count; i++) {
            var comma = remaining.IndexOf(',');
            var token = (comma < 0 ? remaining : remaining[..comma]).Trim();
            remaining = comma < 0 ? [] : remaining[(comma + 1)..];

            bool? descending = null;
            if (token.Length > 0 && token[0] is '-' or '+') {
                descending = token[0] == '-';
                token = token[1..];
            }

            if (!lookup.TryGetValue(token, out var index)) return Refuse(SortRefusalReason.UnknownKey, token.ToString());

            for (var j = 0; j < i; j++)
                if (parsed[j].Index == index)
                    return Refuse(SortRefusalReason.RepeatedKey, token.ToString());

            parsed[i] = new SortLevel(index, descending);
        }

        levels = parsed;
        return null;
    }

    private SortRefusal Refuse(SortRefusalReason reason, string? key) {
        return new SortRefusal(reason, key, Keys, MaxLevels);
    }

    private static string DefaultMessage(SortRefusal refusal) {
        var allowed = string.Join(", ", refusal.AllowedKeys.Select(static k => k.Key));
        return refusal.Reason switch {
            SortRefusalReason.RepeatedKey => $"Sort key '{refusal.Key}' is repeated. Allowed keys: {allowed}.",
            SortRefusalReason.TooManyKeys => $"A sort combines at most {refusal.MaxLevels} keys. Allowed keys: {allowed}.",
            _ => $"Unknown sort key '{refusal.Key}'. Allowed keys: {allowed}."
        };
    }

    /// <summary>One key of a requested sort: its position in <see cref="Keys"/> and the direction the request asked for.</summary>
    /// <param name="Index">The key's position in <see cref="Keys"/>.</param>
    /// <param name="Descending">
    /// <see langword="true"/> for <c>-key</c>, <see langword="false"/> for <c>+key</c>, <see langword="null"/> for a bare
    /// key, which applies the key's declared direction.
    /// </param>
    protected readonly record struct SortLevel(int Index, bool? Descending);
}

/// <summary>One allowed key of a sort map.</summary>
/// <param name="Key">The key as clients reference it.</param>
/// <param name="Direction">The direction a bare key (no <c>+</c>/<c>-</c> prefix) applies to the primary column.</param>
/// <param name="IsDefault">Whether this is the default sort, applied when no key is requested.</param>
public sealed record SortKey(string Key, SortDirection Direction, bool IsDefault);

/// <summary>Why <see cref="SortKeySet.Validate"/> refused a sort.</summary>
public enum SortRefusalReason {
    /// <summary>A key the map does not allow (or an empty key, as in <c>name,</c>).</summary>
    UnknownKey = 0,

    /// <summary>A key named twice in one sort.</summary>
    RepeatedKey = 1,

    /// <summary>More keys than <see cref="SortKeySet.MaxLevels"/>.</summary>
    TooManyKeys = 2
}

/// <summary>A sort that <see cref="SortKeySet.Validate"/> refused, handed to its message hook.</summary>
/// <param name="Reason">Why the sort was refused.</param>
/// <param name="Key">The key at fault, without its prefix; <see langword="null"/> for <see cref="SortRefusalReason.TooManyKeys"/>.</param>
/// <param name="AllowedKeys">The map's allowed keys (<see cref="SortKeySet.Keys"/>).</param>
/// <param name="MaxLevels">The most keys a sort may combine (<see cref="SortKeySet.MaxLevels"/>).</param>
public sealed record SortRefusal(
    SortRefusalReason Reason,
    string? Key,
    IReadOnlyList<SortKey> AllowedKeys,
    int MaxLevels);

/// <summary>The stable error codes of the paging helpers.</summary>
public static class PagingErrorCodes {
    /// <summary>
    /// A sort that the handler's sort map does not allow (<see cref="SortKeySet.Validate"/>): an unknown or repeated
    /// key, or more keys than the map combines.
    /// </summary>
    public const string SortKeyUnknown = "paging.sort_key_unknown";
}
