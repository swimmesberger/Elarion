namespace Elarion.Generators;

/// <summary>
/// Finds the relations a piece of SQL text reads and writes (ADR-0171), lexically and anchored on keywords: the name
/// after <c>FROM</c>, <c>JOIN</c>, <c>USING</c> and <c>REFERENCES</c> is read, the name after <c>INSERT INTO</c>,
/// <c>UPDATE</c>, <c>DELETE FROM</c>, <c>MERGE INTO</c> and <c>TRUNCATE</c> is written, <c>COPY name FROM</c> writes
/// and <c>COPY name TO</c> reads, and the table a trigger is created on, dropped from or altered on is written. It is no
/// parser: it skips comments and string literals, folds unquoted identifiers to lower case as PostgreSQL does, keeps
/// quoted identifiers as written, and scans the body of a function or a <c>DO</c> block, dollar-quoted or a string.
/// </summary>
/// <remarks>
/// <para>
/// A schema-qualified name (<c>schema.name</c>) is always reported. A name without a schema is reported only when the
/// caller asks for it (<see cref="Scan(string, bool)"/>), with the <c>search_path</c> a <c>SET search_path</c>,
/// <c>RESET search_path</c> or <c>set_config('search_path', …)</c> earlier in the text left (ADR-0182); the caller
/// resolves it. Such a name must read like a relation of a statement, so that prose does not count: it is no keyword,
/// no common table expression or transition table the text declares, no function call (<c>FROM unnest(…)</c>), and it is
/// followed by what may follow a relation there (<c>UPDATE name SET</c>, <c>INSERT INTO name (</c>, <c>FROM name
/// WHERE</c>, an alias, the end).
/// </para>
/// <para>
/// What it cannot see: a name the code composes at run time, and a relation named after a keyword it does not anchor
/// on. A name next to a value the code computes (<see cref="Hole"/>, a format placeholder <c>{0}</c> or <c>%I</c>), or
/// one with a dot that leads nowhere (<c>billing.</c> before a computed name), is only part of a name and is not
/// reported as a use; the caller that asks for them gets its place as an <see cref="Incomplete"/> instead
/// (<c>ELMOD035</c>). A <c>FROM</c> inside the parentheses of a function call (<c>EXTRACT(year FROM t.at)</c>,
/// <c>TRIM(BOTH FROM t.name)</c>) names no relation and is skipped; a <c>FROM</c> inside parentheses that open a query
/// (<c>(SELECT … FROM …)</c>) is read.
/// </para>
/// </remarks>
internal static class SqlRelationScanner {
    /// <summary>What a value the code computes in a string (an interpolation hole, a concatenated expression) is scanned as.</summary>
    public const char Hole = '\u0001';

    /// <summary>
    /// What a value the code computes is scanned as when the build knows it names a whole relation: the table of a
    /// <c>[SqlRecord]</c> (<c>{Invoice.Table}</c>). Where a relation stands it is the relation the caller says it is at
    /// that place (<see cref="Scan(string, bool, List{Incomplete}, IReadOnlyDictionary{int, KnownRelation})"/>), read or
    /// written as the statement says; without one it names no relation the scan reports. Either way it is no name the code
    /// completes, unless the text goes on with more of a name right after it.
    /// </summary>
    public const char KnownName = '\u0002';

    /// <summary>
    /// One relation the text names, with the span of its name in the text: <paramref name="Schema"/> is
    /// <see langword="null"/> for a name without a schema, whose <see cref="SearchPath"/> is the one the text set before
    /// it.
    /// </summary>
    internal readonly record struct Use(string? Schema, string Name, bool IsWrite, int Start, int Length) {
        /// <summary><c>schema.name</c>, or the name alone when it has no schema.</summary>
        public string Relation => Schema is null ? Name : Schema + "." + Name;

        /// <summary>
        /// For a name without a schema, the schemas of the <c>search_path</c> the text set before it, comma-separated, or
        /// <see langword="null"/> for the connection's own.
        /// </summary>
        public string? SearchPath { get; init; }
    }

    /// <summary>
    /// A name the text holds only a part of, where a relation stands: beside a value the code computes or a format
    /// placeholder, or before a dot that leads nowhere; the code completes it at run time. The span covers what the text
    /// holds of it and the placeholder next to it.
    /// </summary>
    internal readonly record struct Incomplete(int Start, int Length);

    /// <summary>
    /// The relation a <see cref="KnownName"/> stands for, normalized as <see cref="ParseName"/> leaves it:
    /// <paramref name="Schema"/> is <see langword="null"/> for a name without a schema.
    /// </summary>
    internal readonly record struct KnownRelation(string? Schema, string Name);

    private enum Kind {
        Word,
        Quoted,
        Literal,
        Dot,
        Comma,
        Open,
        Close,
        Semicolon,
        // The $tag$ that opens or closes a dollar-quoted body.
        Boundary,
        Other
    }

    // The keyword a name follows, which decides what may come after it.
    private enum Anchor {
        From,
        Join,
        Using,
        Delete,
        References,
        Insert,
        Merge,
        Update,
        Truncate,
        Copy,
        Trigger
    }

    private readonly record struct Token(Kind Kind, string Text, int Start, int Length) {
        public int End => Start + Length;
    }

    /// <summary>The schema-qualified relations <paramref name="text"/> names after a reading or writing keyword, in text order.</summary>
    public static List<Use> Scan(string text) {
        return Scan(text, false);
    }

    /// <summary>
    /// The relations <paramref name="text"/> names after a reading or writing keyword, in text order; with
    /// <paramref name="unqualified"/>, the names without a schema too.
    /// </summary>
    public static List<Use> Scan(string text, bool unqualified) {
        return Scan(text, unqualified, null);
    }

    /// <summary>
    /// The relations <paramref name="text"/> names, as <see cref="Scan(string, bool)"/> finds them, and in
    /// <paramref name="incomplete"/> the place of every name it skips because the text holds only a part of it, in text
    /// order.
    /// </summary>
    public static List<Use> Scan(string text, bool unqualified, List<Incomplete>? incomplete) {
        return Scan(text, unqualified, incomplete, null);
    }

    /// <summary>
    /// The relations <paramref name="text"/> names, as <see cref="Scan(string, bool, List{Incomplete})"/> finds them,
    /// with the relation each <see cref="KnownName"/> stands for, keyed by its place in the text, read as if the name were
    /// written out there.
    /// </summary>
    public static List<Use> Scan(string text, bool unqualified, List<Incomplete>? incomplete,
        IReadOnlyDictionary<int, KnownRelation>? known) {
        var uses = new List<Use>();
        if (!unqualified && incomplete is null && known is not { Count: > 0 } && text.IndexOf('.') < 0)
            return uses;

        new Pass(Tokenize(text, int.MaxValue), unqualified, 0, null, null, uses, incomplete, known).Run();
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

        var tokens = Tokenize(text, int.MaxValue);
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
        foreach (var token in Tokenize(text, 64)) {
            if (token.Kind == Kind.Open || (token is { Kind: Kind.Other, Length: 1 } && text[token.Start] == hole))
                continue;

            return token.Kind == Kind.Word && SqlStarts.Contains(token.Text);
        }

        return false;
    }

    /// <summary>
    /// Parses one relation name (<c>schema.name</c>, either part quoted or not) into its normalized form, or returns
    /// <see langword="null"/> when <paramref name="text"/> is not exactly such a name.
    /// </summary>
    public static string? ParseRelation(string text) {
        var tokens = Tokenize(text, 4);
        if (tokens.Count != 3 || !IsName(tokens[0]) || tokens[1].Kind != Kind.Dot || !IsName(tokens[2]))
            return null;

        return tokens[0].Text + "." + tokens[2].Text;
    }

    /// <summary>
    /// Parses one relation name without a schema (a plain or a quoted identifier) into its normalized form, or returns
    /// <see langword="null"/> when <paramref name="text"/> is not exactly such a name.
    /// </summary>
    public static string? ParseUnqualified(string text) {
        var tokens = Tokenize(text, 2);
        return tokens.Count == 1 && IsName(tokens[0]) ? tokens[0].Text : null;
    }

    /// <summary>
    /// Parses one relation name, with a schema (<c>schema.name</c>) or without one, either part quoted or not, into its
    /// normalized parts, or returns <see langword="null"/> when <paramref name="text"/> is not exactly such a name.
    /// </summary>
    public static KnownRelation? ParseName(string text) {
        var tokens = Tokenize(text, 4);
        if (tokens.Count == 1 && IsName(tokens[0]))
            return new KnownRelation(null, tokens[0].Text);
        if (tokens.Count == 3 && IsName(tokens[0]) && tokens[1].Kind == Kind.Dot && IsName(tokens[2]))
            return new KnownRelation(tokens[0].Text, tokens[2].Text);

        return null;
    }

    /// <summary>The schema part of a normalized relation name.</summary>
    public static string SchemaOf(string relation) {
        var dot = relation.IndexOf('.');
        return dot < 0 ? relation : relation.Substring(0, dot);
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

    // Words that are never a relation without a schema where a name is expected: PostgreSQL's reserved words, the COPY
    // endpoints, the index methods after USING, and the pseudo-relations of a rule or a conflict.
    private static readonly HashSet<string> NotARelation = new(StringComparer.Ordinal) {
        "all", "analyse", "analyze", "and", "any", "array", "as", "asc", "asymmetric", "both", "case", "cast", "check",
        "collate", "column", "constraint", "create", "current_catalog", "current_date", "current_role", "current_time",
        "current_timestamp", "current_user", "default", "deferrable", "desc", "distinct", "do", "else", "end", "except",
        "false", "fetch", "for", "foreign", "from", "grant", "group", "having", "in", "initially", "intersect", "into",
        "lateral", "leading", "limit", "localtime", "localtimestamp", "not", "null", "offset", "on", "only", "or", "order",
        "placing", "primary", "references", "returning", "select", "session_user", "some", "symmetric", "system_user",
        "table", "then", "to", "trailing", "true", "union", "unique", "user", "using", "variadic", "when", "where", "window",
        "with", "set", "values", "stdin", "stdout", "program", "btree", "hash", "gist", "spgist", "gin", "brin", "new",
        "old", "excluded", "cascade", "restrict", "nothing"
    };

    // What may follow a relation after FROM, JOIN or USING (or its alias): the next clause or join.
    private static readonly HashSet<string> AfterFrom = new(StringComparer.Ordinal) {
        "where", "join", "inner", "left", "right", "full", "cross", "natural", "on", "using", "group", "order", "limit",
        "offset", "union", "intersect", "except", "window", "having", "fetch", "returning", "when", "tablesample", "loop",
        "then"
    };

    private sealed class Pass(
        List<Token> tokens,
        bool unqualified,
        int offset,
        string? searchPath,
        HashSet<string>? inheritedLocals,
        List<Use> uses,
        List<Incomplete>? incomplete,
        IReadOnlyDictionary<int, KnownRelation>? known) {
        // Common table expressions and transition tables the text declares: names that are no relation of a schema.
        private readonly HashSet<string> _locals = inheritedLocals is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(inheritedLocals, StringComparer.Ordinal);

        // Whether each open parenthesis opens a query (a subquery, a CTE's body) or something else, a function's
        // arguments or a column list, whose FROM names no relation.
        private readonly Stack<bool> _parentheses = new();
        private string? _searchPath = searchPath;
        private string? _statement;
        private int _statementIndex = -1;
        private bool _revoke;
        private bool _routine;
        private int _copyFrom = -1;

        public void Run() {
            if (unqualified)
                CollectLocals();

            for (var i = 0; i < tokens.Count; i++) {
                var token = tokens[i];
                switch (token.Kind) {
                    case Kind.Open:
                        _parentheses.Push(i + 1 < tokens.Count &&
                                          (tokens[i + 1].Kind == Kind.Open ||
                                           (tokens[i + 1].Kind == Kind.Word && QueryStarts.Contains(tokens[i + 1].Text))));
                        continue;
                    case Kind.Close:
                        if (_parentheses.Count > 0)
                            _parentheses.Pop();
                        continue;
                    case Kind.Semicolon:
                    case Kind.Boundary:
                        _statement = null;
                        _statementIndex = -1;
                        _revoke = false;
                        _routine = false;
                        continue;
                    case Kind.Literal:
                        // The body of a function or a DO block written as a string is SQL too.
                        if ((_routine && PreviousWord(i) == "as") || _statement == "do")
                            ScanBody(token);
                        continue;
                    case Kind.Word:
                        break;
                    default:
                        continue;
                }

                if (_statement is null) {
                    _statement = token.Text;
                    _statementIndex = i;
                }

                Word(i, token.Text);
            }
        }

        private void Word(int i, string word) {
            switch (word) {
                case "revoke":
                    _revoke = true;
                    break;
                case "function":
                case "procedure":
                    _routine = true;
                    break;
                case "from":
                    // "IS DISTINCT FROM x" compares, "EXTRACT(year FROM t.at)" takes a field, "REVOKE … FROM r" names a
                    // role and "COPY t FROM 'file'" a source: none names a relation.
                    if (PreviousWord(i) == "distinct" || (_parentheses.Count > 0 && !_parentheses.Peek()) || _revoke ||
                        i == _copyFrom)
                        break;
                    ReadList(i + 1, PreviousWord(i) == "delete" ? Anchor.Delete : Anchor.From, PreviousWord(i) == "delete");
                    break;
                case "join":
                    ReadOne(i + 1, Anchor.Join, false);
                    break;
                case "references":
                    ReadOne(i + 1, Anchor.References, false);
                    break;
                case "using":
                    ReadList(i + 1, Anchor.Using, false);
                    break;
                case "into":
                    switch (PreviousWord(i)) {
                        case "insert":
                            ReadOne(i + 1, Anchor.Insert, true);
                            break;
                        case "merge":
                            ReadOne(i + 1, Anchor.Merge, true);
                            break;
                    }

                    break;
                case "update":
                    // "FOR UPDATE", "FOR NO KEY UPDATE" and "DO UPDATE" lock or resolve a conflict, "ON UPDATE" is a
                    // foreign key's action, and "BEFORE UPDATE", "OR UPDATE", "INSTEAD OF UPDATE" a trigger's event: none
                    // writes another relation.
                    if (PreviousWord(i) is not ("for" or "key" or "do" or "on" or "before" or "after" or "or" or "of"))
                        ReadOne(i + 1, Anchor.Update, true);
                    break;
                case "truncate":
                    if (PreviousWord(i) is not ("before" or "after" or "or" or "of"))
                        ReadList(i + 1, Anchor.Truncate, true);
                    break;
                case "copy":
                    if (i == _statementIndex)
                        Copy(i);
                    break;
                case "trigger":
                    // "RETURNS trigger" declares a trigger function, which hooks nothing yet.
                    if (_statement is "create" or "drop" or "alter" && PreviousWord(i) != "returns")
                        Trigger(i);
                    break;
                case "set":
                    SetSearchPath(i);
                    break;
                case "reset":
                    if (WordAt(i + 1) == "search_path")
                        _searchPath = null;
                    break;
                case "set_config":
                    SetConfig(i);
                    break;
            }
        }

        // A comma-separated list of relations (FROM a.x, b.y; TRUNCATE a.x, b.y), each with an optional alias.
        private void ReadList(int index, Anchor anchor, bool isWrite) {
            while (true) {
                var next = ReadOne(index, anchor, isWrite);
                if (next < 0)
                    return;

                // An alias, with or without AS, then a comma continues the list.
                if (WordAt(next) == "as")
                    next++;
                if (next < tokens.Count && IsName(tokens[next]) && tokens[next].Text is not ("where" or "on" or "set"))
                    next++;
                if (next >= tokens.Count || tokens[next].Kind != Kind.Comma)
                    return;

                index = next + 1;
            }
        }

        // Reads one relation name at index, after the modifiers a relation may carry; returns the index after the name,
        // or -1 when no name follows.
        private int ReadOne(int index, Anchor anchor, bool isWrite) {
            while (WordAt(index) is "only" or "lateral" or "table")
                index++;

            if (!NameAt(index, anchor, out var parts, out var end))
                return -1;

            if (parts.Count >= 2) {
                Add(parts, isWrite);
                return end;
            }

            // A name without a schema: reported when asked for and when it reads like a relation of the statement; a
            // common table expression of the text reads no schema. Either way the list goes on after it.
            if (!unqualified)
                return end;
            if (!MayBeRelation(parts[0]))
                return -1;
            if (!_locals.Contains(parts[0].Text) && Follows(anchor, end))
                Add(parts, isWrite);

            return end;
        }

        // COPY name [(columns)] FROM … writes the relation, COPY name [(columns)] TO … reads it; COPY (query) TO reads
        // what the query reads.
        private void Copy(int i) {
            if (!NameAt(i + 1, Anchor.Copy, out var parts, out var end))
                return;

            var direction = end < tokens.Count && tokens[end].Kind == Kind.Open ? SkipParentheses(end) : end;
            var word = WordAt(direction);
            if (word is not ("from" or "to"))
                return;

            if (word == "from")
                _copyFrom = direction;
            if (parts.Count == 1 && (!unqualified || !MayBeRelation(parts[0]) || _locals.Contains(parts[0].Text)))
                return;

            Add(parts, word == "from");
        }

        // CREATE TRIGGER name … ON relation, DROP TRIGGER name ON relation, ALTER TRIGGER name ON relation: the trigger
        // hooks the relation's writes, a write of the relation.
        private void Trigger(int i) {
            for (var j = i + 1; j < tokens.Count; j++) {
                var token = tokens[j];
                if (token.Kind is Kind.Semicolon or Kind.Boundary || (token.Kind == Kind.Word && token.Text == "execute"))
                    return;
                if (token.Kind != Kind.Word || token.Text != "on")
                    continue;

                ReadOne(j + 1, Anchor.Trigger, true);
                return;
            }
        }

        // SET [SESSION | LOCAL] search_path { TO | = } a, b | DEFAULT
        private void SetSearchPath(int i) {
            var j = i + 1;
            if (WordAt(j) is "session" or "local")
                j++;
            if (WordAt(j) != "search_path")
                return;

            j++;
            if (WordAt(j) != "to" && !(j < tokens.Count && tokens[j] is { Kind: Kind.Other, Text: "=" }))
                return;

            var schemas = new List<string>();
            for (j++; j < tokens.Count; j++) {
                var token = tokens[j];
                if (token.Kind == Kind.Comma)
                    continue;
                if (token is { Kind: Kind.Word, Text: "default" }) {
                    _searchPath = null;
                    return;
                }

                if (token.Kind is Kind.Word or Kind.Quoted)
                    schemas.Add(token.Text);
                else if (token.Kind == Kind.Literal)
                    schemas.AddRange(SchemasOf(token.Text));
                else
                    break;
            }

            _searchPath = schemas.Count == 0 ? null : string.Join(",", schemas);
        }

        // set_config('search_path', 'a, b', …)
        private void SetConfig(int i) {
            if (i + 4 < tokens.Count && tokens[i + 1].Kind == Kind.Open &&
                tokens[i + 2] is { Kind: Kind.Literal, Text: "search_path" } && tokens[i + 3].Kind == Kind.Comma &&
                tokens[i + 4].Kind == Kind.Literal) {
                var schemas = SchemasOf(tokens[i + 4].Text);
                _searchPath = schemas.Count == 0 ? null : string.Join(",", schemas);
            }
        }

        private void ScanBody(Token literal) {
            var body = literal.Text;
            new Pass(Tokenize(body, int.MaxValue), unqualified, offset + literal.Start + 1, _searchPath, _locals, uses,
                incomplete, known).Run();
        }

        // A name at index: a plain or quoted identifier, then .identifier parts; false when none starts there or when it is
        // only part of a name the code completes (next to a computed value, or with a dot that leads nowhere).
        private bool NameAt(int index, Anchor anchor, out List<Token> parts, out int end) {
            parts = [];
            end = index;
            if (index >= tokens.Count)
                return false;

            // A relation the build knows by its record: complete unless the text goes on with more of a name, and then
            // the relation the caller says it is, as if it were written out here.
            if (tokens[index] is { Kind: Kind.Other, Text: var marker } && marker[0] == KnownName) {
                if (index + 1 < tokens.Count && tokens[index + 1].Start == tokens[index].End &&
                    (IsName(tokens[index + 1]) || IsPlaceholder(tokens[index + 1]) || tokens[index + 1].Kind == Kind.Dot)) {
                    Skip(index, anchor);
                    return false;
                }

                if (known is null || !known.TryGetValue(offset + tokens[index].Start, out var relation))
                    return false;

                // Quoted, so that a name spelled like a keyword is still the record's relation; the span is the marker's.
                var start = tokens[index].Start;
                if (relation.Schema is not null)
                    parts.Add(new Token(Kind.Quoted, relation.Schema, start, 0));
                parts.Add(new Token(Kind.Quoted, relation.Name, start, 1));
                end = index + 1;
                return true;
            }

            // Where a name stands, the code supplies all of it, or a placeholder begins its first part.
            if (IsPlaceholder(tokens[index])) {
                Skip(index, anchor);
                return false;
            }

            if (!IsName(tokens[index]))
                return false;

            // A name that begins in a computed value or after a dot is only the rest of a name.
            if (index > 0 && tokens[index - 1].End == tokens[index].Start &&
                (tokens[index - 1].Kind == Kind.Dot || IsPlaceholder(tokens[index - 1]))) {
                Skip(index - 1, anchor);
                return false;
            }

            parts.Add(tokens[index]);
            end = index + 1;
            while (end + 1 < tokens.Count && tokens[end].Kind == Kind.Dot && IsName(tokens[end + 1])) {
                parts.Add(tokens[end + 1]);
                end += 2;
            }

            if (end >= tokens.Count || tokens[end].Start != tokens[end - 1].End ||
                (tokens[end].Kind != Kind.Dot && !IsPlaceholder(tokens[end])))
                return true;

            // Before a dot that leads nowhere, or beside a placeholder: the code completes the name.
            Skip(index, anchor);
            return false;
        }

        // The place of a name the text holds only a part of, starting at first: the parts, dots and placeholders that
        // touch each other. One with a schema is a relation's name; one without must be followed by what may follow a
        // relation after the anchor, as a name without a schema must, so that prose that starts like SQL names none.
        private void Skip(int first, Anchor anchor) {
            if (incomplete is null)
                return;

            var last = first + 1;
            var qualified = tokens[first].Kind == Kind.Dot;
            while (last < tokens.Count && tokens[last].Start == tokens[last - 1].End &&
                   (IsName(tokens[last]) || IsPlaceholder(tokens[last]) || tokens[last].Kind == Kind.Dot ||
                    tokens[last] is { Kind: Kind.Other, Text: var digit } && char.IsDigit(digit[0]))) {
                qualified |= tokens[last].Kind == Kind.Dot;
                last++;
            }

            if (!qualified && !Follows(anchor, last))
                return;

            var start = tokens[first].Start;
            incomplete.Add(new Incomplete(offset + start, tokens[last - 1].End - start));
        }

        private void Add(List<Token> parts, bool isWrite) {
            var name = parts[parts.Count - 1];
            if (parts.Count == 1) {
                uses.Add(new Use(null, name.Text, isWrite, offset + name.Start, name.Length) { SearchPath = _searchPath });
                return;
            }

            // A three-part name is database.schema.name: the last two parts are the relation.
            var schema = parts[parts.Count - 2];
            uses.Add(new Use(schema.Text, name.Text, isWrite, offset + schema.Start, name.End - schema.Start));
        }

        private bool MayBeRelation(Token name) {
            return name.Kind == Kind.Quoted || !NotARelation.Contains(name.Text);
        }

        // Whether what follows a name without a schema at index is what may follow a relation after the anchor, so that
        // prose that starts like SQL ("Update invoices for the customer") names none.
        private bool Follows(Anchor anchor, int index) {
            if (index < tokens.Count && tokens[index] is { Kind: Kind.Other, Text: "*" })
                index++;

            switch (anchor) {
                case Anchor.From:
                case Anchor.Join:
                case Anchor.Using:
                case Anchor.Delete:
                    // A name with parentheses is a function: FROM unnest($1), JOIN LATERAL f(x).
                    if (index < tokens.Count && tokens[index].Kind == Kind.Open)
                        return false;
                    if (EndsClause(index, anchor))
                        return true;

                    index = AfterAlias(index);
                    return index >= 0 && EndsClause(index, anchor);
                case Anchor.Insert:
                    if (WordAt(index) == "as")
                        index = AfterAlias(index);
                    return index >= 0 && (EndsStatement(index) ||
                                          (index < tokens.Count && tokens[index].Kind == Kind.Open) ||
                                          WordAt(index) is "values" or "select" or "default" or "overriding" or "with"
                                              or "table");
                case Anchor.Merge:
                    if (WordAt(index) != "using")
                        index = AfterAlias(index);
                    return index >= 0 && WordAt(index) == "using";
                case Anchor.Update:
                    if (WordAt(index) != "set")
                        index = AfterAlias(index);
                    return index >= 0 && (WordAt(index) == "set" || IsHole(index));
                case Anchor.Truncate:
                    return EndsStatement(index) || (index < tokens.Count && tokens[index].Kind == Kind.Comma) ||
                           WordAt(index) is "restart" or "continue" or "cascade" or "restrict";
                case Anchor.References:
                    return EndsStatement(index) ||
                           (index < tokens.Count && tokens[index].Kind is Kind.Open or Kind.Comma) ||
                           WordAt(index) is "on" or "match" or "deferrable" or "not" or "initially";
                case Anchor.Copy:
                    return (index < tokens.Count && tokens[index].Kind == Kind.Open) || WordAt(index) is "from" or "to";
                case Anchor.Trigger:
                    return EndsStatement(index) ||
                           WordAt(index) is "from" or "not" or "deferrable" or "initially" or "referencing" or "for"
                               or "when" or "execute" or "cascade" or "restrict" or "rename" or "depends" or "no";
                default:
                    return false;
            }
        }

        // The end of what a FROM, JOIN, USING or DELETE FROM names: the end of the text or of a statement or subquery, the
        // next item of a list, a value the code supplies, or the next clause.
        private bool EndsClause(int index, Anchor anchor) {
            if (EndsStatement(index) || (index < tokens.Count && tokens[index].Kind == Kind.Comma))
                return true;

            var word = WordAt(index);
            if (word is null)
                return false;

            if (anchor == Anchor.Delete)
                return word is "where" or "using" or "returning";

            // FOR UPDATE, FOR SHARE, FOR NO KEY UPDATE, FOR KEY SHARE lock the rows; "for" in prose does not.
            if (word == "for")
                return WordAt(index + 1) is "update" or "share" or "no" or "key";

            return AfterFrom.Contains(word);
        }

        private bool EndsStatement(int index) {
            return index >= tokens.Count || tokens[index].Kind is Kind.Semicolon or Kind.Close or Kind.Boundary ||
                   IsHole(index);
        }

        // The index after an alias ([AS] alias [(columns)]) at index, or -1 when none is there.
        private int AfterAlias(int index) {
            if (WordAt(index) == "as")
                index++;
            if (index >= tokens.Count || !IsName(tokens[index]) || !MayBeRelation(tokens[index]))
                return -1;

            index++;
            return index < tokens.Count && tokens[index].Kind == Kind.Open ? SkipParentheses(index) : index;
        }

        private int SkipParentheses(int open) {
            var depth = 0;
            for (var i = open; i < tokens.Count; i++)
                if (tokens[i].Kind == Kind.Open) {
                    depth++;
                }
                else if (tokens[i].Kind == Kind.Close && --depth == 0) {
                    return i + 1;
                }

            return tokens.Count;
        }

        private bool IsHole(int index) {
            return index < tokens.Count && tokens[index] is { Kind: Kind.Other, Text: var text } && text[0] == Hole;
        }

        private string? WordAt(int index) {
            return index < tokens.Count && tokens[index].Kind == Kind.Word ? tokens[index].Text : null;
        }

        private string? PreviousWord(int index) {
            return index > 0 && tokens[index - 1].Kind == Kind.Word ? tokens[index - 1].Text : null;
        }

        // WITH [RECURSIVE] name [(columns)] AS [[NOT] MATERIALIZED] (…), and the next ", name AS (…)"; and a trigger's
        // REFERENCING {NEW | OLD} TABLE [AS] name.
        private void CollectLocals() {
            for (var i = 0; i + 1 < tokens.Count; i++) {
                var token = tokens[i];
                if (token is { Kind: Kind.Word, Text: "table" } && PreviousWord(i) is "new" or "old") {
                    var j = WordAt(i + 1) == "as" ? i + 2 : i + 1;
                    if (j < tokens.Count && IsName(tokens[j]))
                        _locals.Add(tokens[j].Text);
                    continue;
                }

                if (!(token.Kind == Kind.Comma || (token.Kind == Kind.Word && token.Text is "with" or "recursive")) ||
                    !IsName(tokens[i + 1]))
                    continue;

                var k = i + 2;
                if (k < tokens.Count && tokens[k].Kind == Kind.Open)
                    k = SkipParentheses(k);
                if (WordAt(k) != "as")
                    continue;

                k++;
                if (WordAt(k) == "not")
                    k++;
                if (WordAt(k) == "materialized")
                    k++;
                if (k < tokens.Count && tokens[k].Kind == Kind.Open)
                    _locals.Add(tokens[i + 1].Text);
            }
        }
    }

    // The schemas of a search_path written as a string: 'billing, "Odd", public'.
    private static List<string> SchemasOf(string value) {
        var schemas = new List<string>();
        foreach (var part in value.Split(',')) {
            var schema = part.Trim();
            if (schema.Length == 0)
                continue;

            schemas.Add(schema.Length > 1 && schema[0] == '"' && schema[schema.Length - 1] == '"'
                ? schema.Substring(1, schema.Length - 2).Replace("\"\"", "\"")
                : schema.ToLowerInvariant());
        }

        return schemas;
    }

    private static bool IsName(Token token) {
        return token.Kind is Kind.Word or Kind.Quoted;
    }

    // A value the code computes (Hole), or a placeholder a format fills in ({0}, %I): a name next to one is incomplete.
    private static bool IsPlaceholder(Token token) {
        return token is { Kind: Kind.Other, Length: 1 } && token.Text[0] is Hole or '{' or '}' or '%';
    }

    private static List<Token> Tokenize(string text, int limit) {
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length && tokens.Count < limit) {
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

            // 'string literal', '' escaping a quote; kept as written, without its quotes
            if (c == '\'') {
                var start = i;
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

                var closed = i - start >= 2 && text[i - 1] == '\'';
                tokens.Add(new Token(Kind.Literal,
                    text.Substring(start + 1, Math.Max(0, i - start - (closed ? 2 : 1))), start, i - start));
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
                var start = i;
                var end = i + 1;
                while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_'))
                    end++;
                var boundary = end < text.Length && text[end] == '$';
                i = boundary ? end + 1 : end;
                tokens.Add(new Token(boundary ? Kind.Boundary : Kind.Other, "$", start, i - start));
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
                ';' => Kind.Semicolon,
                _ => Kind.Other
            };
            tokens.Add(new Token(kind, c.ToString(), i, 1));
            i++;
        }

        return tokens;
    }
}
