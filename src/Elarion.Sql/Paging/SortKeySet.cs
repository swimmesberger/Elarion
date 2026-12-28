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
/// <para>
/// A derived map binds each key to what it sorts by; this base owns only the keys. The JSON-RPC schema exports
/// <see cref="Keys"/>, <see cref="MaxLevels"/> and <see cref="KeyFamilies"/> of the one static field a handler declares
/// whose type derives from this class (ADR-0100), so a client reads the allowed keys instead of copying them.
/// </para>
/// <para>
/// Next to its keys a set may declare <see cref="KeyFamilies"/>: prefixes whose keys are known only at run time
/// (<c>field:built</c> for the family <c>field:</c>, ADR-0122). A requested key that is no declared key and starts with
/// a family's prefix is that family's; the rest of it is the key's name, which a derived map resolves per request
/// through <see cref="ResolveFamilyKey"/>. A name it cannot resolve is an unknown key, so a family nobody bound
/// refuses every key of it.
/// </para>
/// </remarks>
public abstract class SortKeySet {
    /// <summary>The number of keys a sort may combine unless the builder sets another (<see cref="MaxLevels"/>).</summary>
    public const int DefaultMaxLevels = 3;

    private readonly FrozenDictionary<string, int> _indexes;

    /// <summary>Creates the set over the keys in declaration order, exactly one of them the default.</summary>
    /// <param name="keys">The allowed keys in declaration order; keys are distinct, compared case-insensitively.</param>
    /// <param name="maxLevels">The most keys one sort may combine, at least 1.</param>
    /// <exception cref="ArgumentException">No key, two keys that differ only in case, or not exactly one default.</exception>
    protected SortKeySet(IReadOnlyList<SortKey> keys, int maxLevels)
        : this(keys, [], maxLevels) {
    }

    /// <summary>
    /// Creates the set over the keys and the key families in declaration order, exactly one key the default.
    /// </summary>
    /// <param name="keys">The allowed keys in declaration order; keys are distinct, compared case-insensitively.</param>
    /// <param name="keyFamilies">
    /// The key families in declaration order (<see cref="KeyFamilies"/>); empty for a set of declared keys only.
    /// </param>
    /// <param name="maxLevels">The most keys one sort may combine, at least 1.</param>
    /// <exception cref="ArgumentException">
    /// No key, two keys that differ only in case, or not exactly one default; a family's prefix that is blank, contains a
    /// comma or white space, or starts with <c>+</c> or <c>-</c>; a declared key that starts with a family's prefix, or a
    /// prefix that starts with another family's, compared case-insensitively — so a requested key reads one way only.
    /// </exception>
    protected SortKeySet(IReadOnlyList<SortKey> keys, IReadOnlyList<SortKeyFamily> keyFamilies, int maxLevels) {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(keyFamilies);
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

        CheckFamilies(keys, keyFamilies);

        _indexes = indexes.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        Keys = keys;
        KeyFamilies = keyFamilies;
        MaxLevels = maxLevels;
        DefaultIndex = defaultIndex;
    }

    /// <summary>
    /// Creates a set with the keys, key families, level cap and default key of <paramref name="source"/>, sharing them
    /// instead of reading them again: the constructor of a map that binds a family's resolver per request
    /// (<c>WithFamily</c>), which must cost no more than the binding.
    /// </summary>
    /// <param name="source">The set whose keys and families the new one shares.</param>
    protected SortKeySet(SortKeySet source) {
        ArgumentNullException.ThrowIfNull(source);
        _indexes = source._indexes;
        Keys = source.Keys;
        KeyFamilies = source.KeyFamilies;
        MaxLevels = source.MaxLevels;
        DefaultIndex = source.DefaultIndex;
    }

    /// <summary>
    /// The allowed sort keys in declaration order (the default key first when it was declared first), each with the
    /// direction a bare key applies. A client that builds sort parameters reads this — for example to send <c>+key</c>
    /// for ascending on a key whose declared direction is descending — instead of mirroring the declarations by hand.
    /// </summary>
    public IReadOnlyList<SortKey> Keys { get; }

    /// <summary>
    /// The key families in declaration order, each with its prefix and the direction a bare key of it applies; empty
    /// for a set of declared keys only. A key of a family is the prefix and a name known only at run time
    /// (<c>field:built</c>), so a client offers a family's keys from the run-time definitions it already shows.
    /// </summary>
    public IReadOnlyList<SortKeyFamily> KeyFamilies { get; }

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
    /// <remarks>
    /// A key that is no declared key and starts with the prefix of one of <see cref="KeyFamilies"/> is resolved through
    /// <see cref="ResolveFamilyKey"/>, once per key and parse, after the level count and the check for a repeated key; an
    /// empty name or an unresolved one is an unknown key. A set without families never takes that path.
    /// </remarks>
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

            if (!lookup.TryGetValue(token, out var index)) {
                if (ParseFamilyLevel(token, descending, parsed.AsSpan(0, i), out parsed[i]) is { } refusal)
                    return refusal;

                continue;
            }

            for (var j = 0; j < i; j++)
                if (parsed[j].Index == index)
                    return Refuse(SortRefusalReason.RepeatedKey, token.ToString());

            parsed[i] = new SortLevel(index, descending);
        }

        levels = parsed;
        return null;
    }

    /// <summary>
    /// Resolves the name of a key of the family at <paramref name="family"/> in <see cref="KeyFamilies"/> to what it sorts
    /// by, or answers <see langword="null"/> when the name is unknown. The base knows no name; a map that binds resolvers
    /// per request overrides it. What it answers travels in the level (<see cref="SortLevel.Bound"/>), so the call that
    /// applies the sort does not resolve the name again.
    /// </summary>
    /// <param name="family">The family's position in <see cref="KeyFamilies"/>.</param>
    /// <param name="name">
    /// The rest of the requested key after the prefix, as the request wrote it and never empty. It is request text: look
    /// it up, never splice it into an expression or a statement.
    /// </param>
    protected virtual object? ResolveFamilyKey(int family, string name) {
        return null;
    }

    // A token that is no declared key: a key of the first family whose prefix it starts with, or unknown.
    private SortRefusal? ParseFamilyLevel(
        ReadOnlySpan<char> token, bool? descending, ReadOnlySpan<SortLevel> before, out SortLevel level) {
        level = default;
        var family = -1;
        for (var f = 0; f < KeyFamilies.Count; f++)
            if (token.StartsWith(KeyFamilies[f].Prefix, StringComparison.OrdinalIgnoreCase)) {
                family = f;
                break;
            }

        if (family < 0) return Refuse(SortRefusalReason.UnknownKey, token.ToString());

        var name = token[KeyFamilies[family].Prefix.Length..];
        if (name.IsEmpty) return Refuse(SortRefusalReason.UnknownKey, token.ToString());

        foreach (var earlier in before)
            if (earlier.Index < 0 && earlier.Family == family
                && name.Equals(earlier.Name, StringComparison.OrdinalIgnoreCase))
                return Refuse(SortRefusalReason.RepeatedKey, token.ToString());

        var text = name.ToString();
        if (ResolveFamilyKey(family, text) is not { } bound) return Refuse(SortRefusalReason.UnknownKey, token.ToString());

        level = new SortLevel(-1, descending) { Family = family, Name = text, Bound = bound };
        return null;
    }

    private SortRefusal Refuse(SortRefusalReason reason, string? key) {
        return new SortRefusal(reason, key, Keys, MaxLevels) { KeyFamilies = KeyFamilies };
    }

    private static string DefaultMessage(SortRefusal refusal) {
        var allowed = string.Join(", ", refusal.AllowedKeys.Select(static k => k.Key));
        // A family's keys are open-ended: name each by its prefix, after the declared keys.
        if (refusal.KeyFamilies.Count > 0)
            allowed += ", " + string.Join(", ", refusal.KeyFamilies.Select(static f => f.Prefix + "*"));

        return refusal.Reason switch {
            SortRefusalReason.RepeatedKey => $"Sort key '{refusal.Key}' is repeated. Allowed keys: {allowed}.",
            SortRefusalReason.TooManyKeys => $"A sort combines at most {refusal.MaxLevels} keys. Allowed keys: {allowed}.",
            _ => $"Unknown sort key '{refusal.Key}'. Allowed keys: {allowed}."
        };
    }

    // Keeps a requested key readable one way only: no declared key and no other prefix starts with a prefix.
    private static void CheckFamilies(IReadOnlyList<SortKey> keys, IReadOnlyList<SortKeyFamily> keyFamilies) {
        for (var f = 0; f < keyFamilies.Count; f++) {
            var prefix = keyFamilies[f]?.Prefix
                ?? throw new ArgumentException("A key family is null.", nameof(keyFamilies));
            SortKeyFamily.CheckPrefix(prefix, nameof(keyFamilies));
            foreach (var key in keys)
                if (key.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException(
                        $"The sort key '{key.Key}' starts with the prefix '{prefix}' of a key family, so a requested key "
                        + "would read two ways.", nameof(keyFamilies));

            for (var other = 0; other < keyFamilies.Count; other++)
                if (other != f && keyFamilies[other] is { } second
                    && second.Prefix.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException(
                        $"The prefix '{second.Prefix}' of a key family starts with the prefix '{prefix}' of another, so a "
                        + "requested key would read two ways.", nameof(keyFamilies));
        }
    }

    /// <summary>
    /// One key of a requested sort: its position in <see cref="Keys"/> (or, for a key of a family, the family, the name
    /// and what the name resolved to) and the direction the request asked for.
    /// </summary>
    /// <param name="Index">The key's position in <see cref="Keys"/>; <c>-1</c> for a key of a family.</param>
    /// <param name="Descending">
    /// <see langword="true"/> for <c>-key</c>, <see langword="false"/> for <c>+key</c>, <see langword="null"/> for a bare
    /// key, which applies the key's (or its family's) declared direction.
    /// </param>
    protected readonly record struct SortLevel(int Index, bool? Descending) {
        /// <summary>For a key of a family (<see cref="Index"/> is <c>-1</c>), the family's position in <see cref="KeyFamilies"/>.</summary>
        public int Family { get; init; }

        /// <summary>For a key of a family, the rest of the key after the prefix, as the request wrote it.</summary>
        public string? Name { get; init; }

        /// <summary>For a key of a family, what <see cref="ResolveFamilyKey"/> answered for <see cref="Name"/>.</summary>
        public object? Bound { get; init; }
    }
}

/// <summary>One allowed key of a sort map.</summary>
/// <param name="Key">The key as clients reference it.</param>
/// <param name="Direction">The direction a bare key (no <c>+</c>/<c>-</c> prefix) applies to the primary column.</param>
/// <param name="IsDefault">Whether this is the default sort, applied when no key is requested.</param>
public sealed record SortKey(string Key, SortDirection Direction, bool IsDefault);

/// <summary>
/// A sort key family of a sort map (ADR-0122): a prefix whose keys are known only at run time. A requested key that is
/// no declared key and starts with the prefix belongs to the family, and the rest of it is the key's name, which the
/// handler's resolver turns into what the key sorts by for that request (<c>WithFamily</c> on the map).
/// </summary>
/// <param name="Prefix">
/// The prefix as clients send it (<c>field:</c>), matched case-insensitively: not blank, no comma or white space, not
/// starting with <c>+</c> or <c>-</c>.
/// </param>
/// <param name="Direction">The direction a bare key of the family (no <c>+</c>/<c>-</c> prefix) applies.</param>
public sealed record SortKeyFamily(string Prefix, SortDirection Direction) {
    // FR-003's rules for one prefix; the builders check them when a family is declared, the set again when it is built.
    internal static void CheckPrefix(string? prefix, string paramName) {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix, paramName);
        if (prefix[0] is '+' or '-')
            throw new ArgumentException(
                $"The key family prefix '{prefix}' starts with '{prefix[0]}', which a requested key uses for its direction.",
                paramName);

        foreach (var c in prefix)
            if (c == ',' || char.IsWhiteSpace(c))
                throw new ArgumentException(
                    $"The key family prefix '{prefix}' contains a comma or white space, which separate requested keys.",
                    paramName);
    }
}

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
/// <param name="Key">
/// The key at fault, without its <c>+</c>/<c>-</c> prefix (a key of a family with the family's prefix, as in
/// <c>field:unknown</c>); <see langword="null"/> for <see cref="SortRefusalReason.TooManyKeys"/>.
/// </param>
/// <param name="AllowedKeys">The map's allowed keys (<see cref="SortKeySet.Keys"/>).</param>
/// <param name="MaxLevels">The most keys a sort may combine (<see cref="SortKeySet.MaxLevels"/>).</param>
public sealed record SortRefusal(
    SortRefusalReason Reason,
    string? Key,
    IReadOnlyList<SortKey> AllowedKeys,
    int MaxLevels) {
    /// <summary>
    /// The map's key families (<see cref="SortKeySet.KeyFamilies"/>), whose keys a message names by their prefix; empty
    /// for a map of declared keys only.
    /// </summary>
    public IReadOnlyList<SortKeyFamily> KeyFamilies { get; init; } = [];
}

/// <summary>The stable error codes of the paging helpers.</summary>
public static class PagingErrorCodes {
    /// <summary>
    /// A sort that the handler's sort map does not allow (<see cref="SortKeySet.Validate"/>): an unknown or repeated
    /// key, or more keys than the map combines.
    /// </summary>
    public const string SortKeyUnknown = "paging.sort_key_unknown";
}
