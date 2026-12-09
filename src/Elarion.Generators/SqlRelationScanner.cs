namespace Elarion.Generators;

/// <summary>
/// Finds the schema-qualified relations a piece of SQL text reads and writes (ADR-0171), lexically and anchored on
/// keywords: the name after <c>FROM</c>, <c>JOIN</c>, <c>USING</c> and <c>REFERENCES</c> is read, the name after
/// <c>INSERT INTO</c>, <c>UPDATE</c>, <c>DELETE FROM</c>, <c>MERGE INTO</c> and <c>TRUNCATE</c> is written. It is no
/// parser: it skips comments and string literals, folds unquoted identifiers to lower case as PostgreSQL does, keeps
/// quoted identifiers as written, and reports only names with a schema (<c>schema.name</c>).
/// </summary>
/// <remarks>
/// What it cannot see: a name the code composes at run time, a name without a schema that relies on the
/// <c>search_path</c>, and a relation named after a keyword it does not anchor on. A <c>FROM</c> inside the parentheses
/// of a function call (<c>EXTRACT(year FROM t.at)</c>, <c>TRIM(BOTH FROM t.name)</c>) names no relation and is skipped;
/// a <c>FROM</c> inside parentheses that open a query (<c>(SELECT … FROM …)</c>) is read.
/// </remarks>
internal static class SqlRelationScanner {
    /// <summary>One relation the text names, with the span of its name in the text.</summary>
    internal readonly record struct Use(string Relation, bool IsWrite, int Start, int Length);

    private enum Kind {
        Word,
        Quoted,
        Dot,
        Comma,
        Open,
        Close,
        Other
    }

    private readonly record struct Token(Kind Kind, string Text, int Start, int Length);

    /// <summary>The relations <paramref name="text"/> names after a reading or writing keyword, in text order.</summary>
    public static List<Use> Scan(string text) {
        var uses = new List<Use>();
        if (text.IndexOf('.') < 0)
            return uses;

        var tokens = Tokenize(text);
        // Whether each open parenthesis opens a query (a subquery, a CTE's body) or something else, a function's
        // arguments or a column list, whose FROM names no relation.
        var parentheses = new Stack<bool>();
        for (var i = 0; i < tokens.Count; i++) {
            var token = tokens[i];
            if (token.Kind == Kind.Open) {
                parentheses.Push(i + 1 < tokens.Count &&
                                 (tokens[i + 1].Kind == Kind.Open ||
                                  (tokens[i + 1].Kind == Kind.Word && QueryStarts.Contains(tokens[i + 1].Text))));
                continue;
            }

            if (token.Kind == Kind.Close) {
                if (parentheses.Count > 0)
                    parentheses.Pop();
                continue;
            }

            if (token.Kind != Kind.Word)
                continue;

            switch (token.Text) {
                case "from":
                    // "IS DISTINCT FROM x" compares and "EXTRACT(year FROM t.at)" takes a field: neither names a relation.
                    if (PreviousWord(tokens, i) == "distinct" || (parentheses.Count > 0 && !parentheses.Peek()))
                        break;
                    ReadList(tokens, i + 1, PreviousWord(tokens, i) == "delete", uses);
                    break;
                case "join":
                case "references":
                    ReadOne(tokens, i + 1, false, uses);
                    break;
                case "using":
                    ReadList(tokens, i + 1, false, uses);
                    break;
                case "into":
                    if (PreviousWord(tokens, i) is "insert" or "merge")
                        ReadOne(tokens, i + 1, true, uses);
                    break;
                case "update":
                    // "FOR UPDATE", "FOR NO KEY UPDATE" and "DO UPDATE" lock or resolve a conflict; they write no
                    // other relation.
                    if (PreviousWord(tokens, i) is not ("for" or "key" or "do"))
                        ReadOne(tokens, i + 1, true, uses);
                    break;
                case "truncate":
                    ReadList(tokens, i + 1, true, uses);
                    break;
            }
        }

        return uses;
    }

    /// <summary>
    /// Where <paramref name="text"/> declares <c>SECURITY DEFINER</c>, case-insensitive, outside comments and string
    /// literals (ADR-0181): the start and length of each, from <c>SECURITY</c> through <c>DEFINER</c>.
    /// </summary>
    public static List<(int Start, int Length)> FindSecurityDefiner(string text) {
        var found = new List<(int Start, int Length)>();
        if (text.IndexOf("definer", StringComparison.OrdinalIgnoreCase) < 0)
            return found;

        var tokens = Tokenize(text);
        for (var i = 0; i + 1 < tokens.Count; i++)
            if (tokens[i] is { Kind: Kind.Word, Text: "security" } && tokens[i + 1] is { Kind: Kind.Word, Text: "definer" })
                found.Add((tokens[i].Start, tokens[i + 1].Start + tokens[i + 1].Length - tokens[i].Start));

        return found;
    }

    /// <summary>
    /// Whether a C# string is SQL text: its first word, after whitespace, comments and opening parentheses, is a keyword a
    /// statement or a fragment of one starts with (<c>SELECT</c>, <c>WITH</c>, <c>INSERT</c>, <c>FROM</c>, <c>JOIN</c>,
    /// <c>CREATE</c>, …). Prose such as <c>"Loaded from settings.json"</c> is not, so its <c>from settings.json</c> names
    /// no relation; a <c>.sql</c> file is SQL whatever it starts with. A value the code computes at the start
    /// (<paramref name="hole"/>, an interpolation hole or a concatenated expression) is skipped like a parenthesis.
    /// </summary>
    public static bool StartsLikeSql(string text, char hole) {
        foreach (var token in Tokenize(text)) {
            if (token.Kind == Kind.Open || (token is { Kind: Kind.Other, Length: 1 } && text[token.Start] == hole))
                continue;

            return token.Kind == Kind.Word && SqlStarts.Contains(token.Text);
        }

        return false;
    }

    // The words a parenthesis that opens a query starts with.
    private static readonly HashSet<string> QueryStarts = new(StringComparer.Ordinal) {
        "select", "with", "values", "table", "insert", "update", "delete", "merge"
    };

    // The words SQL text in a C# string starts with: a statement, or a fragment a statement is built from.
    private static readonly HashSet<string> SqlStarts = new(StringComparer.Ordinal) {
        "select", "with", "values", "table", "insert", "update", "delete", "merge", "truncate", "from", "join", "left",
        "right", "inner", "full", "cross", "natural", "where", "union", "intersect", "except", "create", "alter", "drop",
        "copy", "explain", "do", "declare", "set", "lock", "refresh", "grant", "revoke", "begin", "call"
    };

    /// <summary>
    /// Parses one relation name (<c>schema.name</c>, either part quoted or not) into its normalized form, or returns
    /// <see langword="null"/> when <paramref name="text"/> is not exactly such a name.
    /// </summary>
    public static string? ParseRelation(string text) {
        var tokens = Tokenize(text);
        if (tokens.Count != 3 || !IsName(tokens[0]) || tokens[1].Kind != Kind.Dot || !IsName(tokens[2]))
            return null;

        return tokens[0].Text + "." + tokens[2].Text;
    }

    /// <summary>The schema part of a normalized relation name.</summary>
    public static string SchemaOf(string relation) {
        var dot = relation.IndexOf('.');
        return dot < 0 ? relation : relation.Substring(0, dot);
    }

    // A comma-separated list of relations (FROM a.x, b.y; TRUNCATE a.x, b.y), each with an optional alias.
    private static void ReadList(List<Token> tokens, int index, bool isWrite, List<Use> uses) {
        while (true) {
            var next = ReadOne(tokens, index, isWrite, uses);
            if (next < 0)
                return;

            // An alias, with or without AS, then a comma continues the list.
            if (next < tokens.Count && tokens[next] is { Kind: Kind.Word, Text: "as" })
                next++;
            if (next < tokens.Count && IsName(tokens[next]) && tokens[next].Text is not ("where" or "on" or "set"))
                next++;
            if (next >= tokens.Count || tokens[next].Kind != Kind.Comma)
                return;

            index = next + 1;
        }
    }

    // Reads one relation name at index, after the modifiers a relation may carry; returns the index after the name, or
    // -1 when no name follows. A name without a schema is skipped: it names a relation of the search_path.
    private static int ReadOne(List<Token> tokens, int index, bool isWrite, List<Use> uses) {
        while (index < tokens.Count && tokens[index] is { Kind: Kind.Word, Text: "only" or "lateral" or "table" })
            index++;

        if (index >= tokens.Count || !IsName(tokens[index]))
            return -1;

        var end = index + 1;
        var parts = new List<Token> { tokens[index] };
        while (end + 1 < tokens.Count && tokens[end].Kind == Kind.Dot && IsName(tokens[end + 1])) {
            parts.Add(tokens[end + 1]);
            end += 2;
        }

        if (parts.Count >= 2) {
            // A three-part name is database.schema.name: the last two parts are the relation.
            var schema = parts[parts.Count - 2];
            var name = parts[parts.Count - 1];
            uses.Add(new Use(schema.Text + "." + name.Text, isWrite, schema.Start, name.Start + name.Length - schema.Start));
        }

        return end;
    }

    private static bool IsName(Token token) {
        return token.Kind is Kind.Word or Kind.Quoted;
    }

    private static string? PreviousWord(List<Token> tokens, int index) {
        return index > 0 && tokens[index - 1].Kind == Kind.Word ? tokens[index - 1].Text : null;
    }

    private static List<Token> Tokenize(string text) {
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length) {
            var c = text[i];
            if (char.IsWhiteSpace(c)) {
                i++;
                continue;
            }

            // -- line comment
            if (c == '-' && i + 1 < text.Length && text[i + 1] == '-') {
                while (i < text.Length && text[i] != '\n')
                    i++;
                continue;
            }

            // /* block comment */, nested as PostgreSQL nests them
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*') {
                var depth = 0;
                while (i < text.Length) {
                    if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '*') {
                        depth++;
                        i += 2;
                    }
                    else if (text[i] == '*' && i + 1 < text.Length && text[i + 1] == '/') {
                        i += 2;
                        if (--depth == 0)
                            break;
                    }
                    else {
                        i++;
                    }
                }

                continue;
            }

            // 'string literal', '' escaping a quote
            if (c == '\'') {
                i++;
                while (i < text.Length) {
                    if (text[i] == '\'') {
                        if (i + 1 < text.Length && text[i + 1] == '\'') {
                            i += 2;
                            continue;
                        }

                        i++;
                        break;
                    }

                    i++;
                }

                tokens.Add(new Token(Kind.Other, string.Empty, i, 0));
                continue;
            }

            // "quoted identifier", "" escaping a quote; kept as written
            if (c == '"') {
                var start = i;
                var value = new System.Text.StringBuilder();
                i++;
                while (i < text.Length) {
                    if (text[i] == '"') {
                        if (i + 1 < text.Length && text[i + 1] == '"') {
                            value.Append('"');
                            i += 2;
                            continue;
                        }

                        i++;
                        break;
                    }

                    value.Append(text[i]);
                    i++;
                }

                tokens.Add(new Token(Kind.Quoted, value.ToString(), start, i - start));
                continue;
            }

            // $tag$ … $tag$: the body of a function or DO block is SQL too, so the delimiters are skipped and the body is
            // scanned; $1 is a parameter.
            if (c == '$') {
                var end = i + 1;
                while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_'))
                    end++;
                i = end < text.Length && text[end] == '$' ? end + 1 : end;
                tokens.Add(new Token(Kind.Other, string.Empty, i, 0));
                continue;
            }

            if (char.IsLetter(c) || c == '_') {
                var start = i;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_' || text[i] == '$'))
                    i++;
                tokens.Add(new Token(Kind.Word, text.Substring(start, i - start).ToLowerInvariant(), start, i - start));
                continue;
            }

            var kind = c switch {
                '.' => Kind.Dot,
                ',' => Kind.Comma,
                '(' => Kind.Open,
                ')' => Kind.Close,
                _ => Kind.Other
            };
            tokens.Add(new Token(kind, string.Empty, i, 1));
            i++;
        }

        return tokens;
    }
}
