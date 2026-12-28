namespace Elarion.Schema.Contracts;

/// <summary>Finds the names a mistyped one may stand for.</summary>
internal static class CloseNames {
    /// <summary>At most three known names, the closest first.</summary>
    public static IReadOnlyList<string> To(string name, IEnumerable<string> known) {
        return [
            .. known.Select(other => (Name: other, Distance: Distance(name.ToLowerInvariant(), other.ToLowerInvariant())))
                .Where(entry => entry.Distance <= Math.Max(2, name.Length / 3)
                                || entry.Name.Contains(name, StringComparison.OrdinalIgnoreCase))
                .OrderBy(static entry => entry.Distance).ThenBy(static entry => entry.Name, StringComparer.Ordinal)
                .Take(3).Select(static entry => entry.Name)
        ];
    }

    // Levenshtein: the letters to add, drop or replace.
    private static int Distance(string one, string other) {
        var previous = Enumerable.Range(0, other.Length + 1).ToArray();
        for (var i = 1; i <= one.Length; i++) {
            var row = new int[other.Length + 1];
            row[0] = i;
            for (var j = 1; j <= other.Length; j++)
                row[j] = Math.Min(Math.Min(row[j - 1], previous[j]) + 1, previous[j - 1] + (one[i - 1] == other[j - 1] ? 0 : 1));
            previous = row;
        }

        return previous[other.Length];
    }
}
