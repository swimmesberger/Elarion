using System.Text;

namespace Elarion.Sql;

/// <summary>
/// What a person typed, as the two parts a searched statement needs: <see cref="Matches"/>, its condition, and
/// <see cref="Position"/>, the number to order by. <see cref="SqlSearchExtensions"/> hands one to the statement it runs.
/// </summary>
/// <remarks>
/// Each typed word is one regular expression over the search column, which <c>elarion_search_text</c> folded: lower case,
/// no accents, one space for whatever is no letter or digit. The function folds the typed word too, so nothing a person
/// types is an operator. How the words are split and what their patterns are is part of the statement and of no stored
/// row (ADR-0319).
/// </remarks>
public sealed class SqlSearch {
    private readonly SqlStatement _column;
    private readonly string[] _words;
    private readonly bool _similar;
    private readonly bool _needsTrigrams;

    /// <param name="column">The folded text that is searched.</param>
    /// <param name="words">The typed words, from <see cref="Words"/>.</param>
    /// <param name="similar">Whether the statement asks for words that resemble the typed ones.</param>
    /// <param name="needsTrigrams">
    /// Whether the search may ask for similar words, so that a database without <c>pg_trgm</c> fails on the first search and
    /// not on the first typing error.
    /// </param>
    internal SqlSearch(SqlStatement column, string[] words, bool similar, bool needsTrigrams) {
        _column = new SqlStatement($"({column})");
        _words = words;
        _similar = similar;
        _needsTrigrams = needsTrigrams;
    }

    /// <summary>
    /// The condition, in parentheses: every typed word is in the search column. True for every row when nothing was typed.
    /// </summary>
    public SqlStatement Matches {
        get {
            // PostgreSQL computes the comparison while it plans, so it costs nothing per row.
            var all = _needsTrigrams
                ? new SqlStatement($"word_similarity('', '') IS NOT NULL")
                : new SqlStatement($"TRUE");
            foreach (var word in _words)
                all = _similar && MayDiffer(word)
                    ? new SqlStatement($"{all} AND {Similar(word)} <% {_column}")
                    : new SqlStatement($"{all} AND {_column} ~ {Pattern(word)}");

            return new SqlStatement($"({all})");
        }
    }

    /// <summary>
    /// Where the first typed word stands in the search column, an <c>int</c>: a hit in the first field the column holds
    /// comes before one in a later field. For similar hits it is the distance of the word from the text. Map it as a column
    /// of the hit (<c>{s.Position} AS position</c>) and order by it, ascending.
    /// </summary>
    public SqlStatement Position {
        get {
            if (_words.Length == 0) return new SqlStatement($"0");
            if (!_similar) return new SqlStatement($"regexp_instr({_column}, {Pattern(_words[0])})");

            // A word that had to match exactly is as near in every hit, so the first one that may differ says more.
            var word = _words.First(MayDiffer);
            return new SqlStatement($"(100 * (1 - word_similarity({Similar(word)}, {_column})))::int");
        }
    }

    /// <summary>
    /// The words of <paramref name="typed"/>: every kind of white space separates them, and so does NUL, which PostgreSQL
    /// refuses in a text. A word without a letter or digit is none.
    /// </summary>
    internal static string[] Words(string? typed) {
        var words = new List<string>();
        var word = new StringBuilder();
        var hasText = false;
        // By rune: a letter outside the basic plane counts, and half a surrogate pair becomes U+FFFD, which can be sent.
        foreach (var rune in (typed ?? "").EnumerateRunes()) {
            if (rune.Value == 0 || Rune.IsWhiteSpace(rune)) {
                End();
                continue;
            }

            word.Append(rune.ToString());
            hasText |= Rune.IsLetterOrDigit(rune);
        }

        End();
        return [.. words];

        void End() {
            if (hasText) words.Add(word.ToString());
            word.Clear();
            hasText = false;
        }
    }

    /// <summary>
    /// Whether a similar word may stand for <paramref name="word"/>: not for a number, whose neighbours are other records,
    /// and not for a word of fewer than four letters.
    /// </summary>
    internal static bool MayDiffer(string word) {
        return word.Count(char.IsLetter) >= 4 && !word.Any(char.IsDigit);
    }

    // The word as a pattern: an "e" after a, o and u is optional, so that ü, ue and u find each other, and one or two
    // characters count at the start of a word only, where the folded text has its space. In a scalar SELECT, which
    // PostgreSQL evaluates once; without it the function runs again for every row.
    private static SqlStatement Pattern(string word) {
        return new SqlStatement(
            $"""
             (SELECT regexp_replace(CASE WHEN length(f) <= 3 THEN f ELSE ltrim(f) END, '([aou])e?', '\1e?', 'g')
                FROM elarion_search_text({word}) AS f)
             """);
    }

    // The threshold holds until the transaction ends. The word depends on it, so it is set before anything is compared.
    private static SqlStatement Similar(string word) {
        return new SqlStatement(
            $"""
             (SELECT CASE WHEN set_config('pg_trgm.word_similarity_threshold', '0.5', true) IS NOT NULL
                          THEN btrim(elarion_search_text({word})) END)
             """);
    }
}
