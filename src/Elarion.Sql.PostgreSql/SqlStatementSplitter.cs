namespace Elarion.Sql.PostgreSql;

/// <summary>One statement of a script that runs outside a transaction.</summary>
internal readonly record struct ScriptStatement {
    public required string Text { get; init; }

    /// <summary>A <c>SET</c>, which changes the session and nothing in the database.</summary>
    public bool IsSet { get; init; }

    /// <summary>A <c>SET lock_timeout</c> for the session. <c>SET LOCAL</c> has no effect outside a transaction.</summary>
    public bool SetsSessionLockTimeout { get; init; }

    /// <summary>Has the keyword <c>CONCURRENTLY</c>: its waits hold up no read or write of the table.</summary>
    public bool IsConcurrent { get; init; }

    /// <summary>
    /// Can commit a part of its work before it fails: a concurrent index build leaves an invalid index, a procedure or a
    /// <c>DO</c> block may commit on its own. It is never run twice.
    /// </summary>
    public bool MayLeavePart { get; init; }
}

/// <summary>
/// Splits a <c>-- elarion: no-transaction</c> script into individual statements so each executes as its
/// own implicit transaction — a multi-statement command travels as one simple-query message, which
/// PostgreSQL wraps in a single implicit transaction and which therefore breaks
/// <c>CREATE INDEX CONCURRENTLY</c>, the very statement the directive exists for. Understands line and
/// nested block comments, single-/double-quoted and <c>E''</c> strings, and dollar quoting. Transactional
/// scripts are never split; they run as one command inside their explicit transaction.
/// </summary>
internal static class SqlStatementSplitter {
    public static List<string> Split(string sql) {
        return Read(sql).ConvertAll(static statement => statement.Text);
    }

    /// <summary>
    /// The statements with what the rules for a wait for a lock need to know of each (ADR-0264), read from the words
    /// outside comments, strings and quoted names.
    /// </summary>
    public static List<ScriptStatement> Read(string sql) {
        var statements = new List<ScriptStatement>();
        var words = new StatementWords();
        var start = 0;
        var significant = false;
        var i = 0;
        var n = sql.Length;

        while (i < n) {
            var c = sql[i];

            if (c == '-' && i + 1 < n && sql[i + 1] == '-') {
                var newline = sql.IndexOf('\n', i + 2);
                i = newline < 0 ? n : newline + 1;
                continue;
            }

            if (c == '/' && i + 1 < n && sql[i + 1] == '*') {
                // PostgreSQL block comments nest.
                var depth = 1;
                i += 2;
                while (i < n && depth > 0)
                    if (sql[i] == '/' && i + 1 < n && sql[i + 1] == '*') {
                        depth++;
                        i += 2;
                    }
                    else if (sql[i] == '*' && i + 1 < n && sql[i + 1] == '/') {
                        depth--;
                        i += 2;
                    }
                    else {
                        i++;
                    }

                continue;
            }

            if (c == '\'') {
                var escapeString = IsEscapeStringPrefix(sql, i);
                significant = true;
                i++;
                while (i < n) {
                    if (escapeString && sql[i] == '\\' && i + 1 < n) {
                        i += 2;
                        continue;
                    }

                    if (sql[i] == '\'') {
                        if (i + 1 < n && sql[i + 1] == '\'') {
                            i += 2;
                            continue;
                        }

                        i++;
                        break;
                    }

                    i++;
                }

                continue;
            }

            if (c == '"') {
                significant = true;
                i++;
                while (i < n) {
                    if (sql[i] == '"') {
                        if (i + 1 < n && sql[i + 1] == '"') {
                            i += 2;
                            continue;
                        }

                        i++;
                        break;
                    }

                    i++;
                }

                continue;
            }

            // A '$' continuing an identifier (x$$ is a legal PostgreSQL identifier) is not a quote opener.
            if (c == '$' && (i == 0 || !IsIdentifierChar(sql[i - 1])) && TryReadDollarTag(sql, i, out var tag)) {
                significant = true;
                var close = sql.IndexOf(tag, i + tag.Length, StringComparison.Ordinal);
                i = close < 0 ? n : close + tag.Length;
                continue;
            }

            if (c == ';') {
                if (significant) statements.Add(words.Describe(sql[start..i].Trim()));

                i++;
                start = i;
                significant = false;
                words = new StatementWords();
                continue;
            }

            // A whole word at once; the character after it still finds the word's last one before it, which is what the
            // checks for E'…' and for a '$' inside an identifier look at.
            if (char.IsLetter(c) || c == '_') {
                var end = i + 1;
                while (end < n && IsIdentifierChar(sql[end])) end++;

                words.Add(sql.AsSpan(i, end - i));
                significant = true;
                i = end;
                continue;
            }

            if (!char.IsWhiteSpace(c)) significant = true;

            i++;
        }

        if (significant) {
            var tail = sql[start..].Trim();
            if (tail.Length > 0) statements.Add(words.Describe(tail));
        }

        return statements;
    }

    private struct StatementWords {
        private bool _any;
        private bool _set;
        private bool _block;
        private bool _concurrently;
        private bool _local;
        private bool _lockTimeout;

        public void Add(ReadOnlySpan<char> word) {
            if (!_any) {
                _any = true;
                _set = Is(word, "SET");
                _block = Is(word, "CALL") || Is(word, "DO");
            }

            _concurrently |= Is(word, "CONCURRENTLY");
            _local |= Is(word, "LOCAL");
            _lockTimeout |= Is(word, "lock_timeout");
        }

        public readonly ScriptStatement Describe(string text) {
            return new ScriptStatement {
                Text = text,
                IsSet = _set,
                SetsSessionLockTimeout = _set && _lockTimeout && !_local,
                IsConcurrent = _concurrently,
                MayLeavePart = _concurrently || _block
            };
        }

        private static bool Is(ReadOnlySpan<char> word, string keyword) {
            return word.Equals(keyword, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>An <c>E'…'</c>/<c>e'…'</c> string uses backslash escapes; the E must not itself end an identifier.</summary>
    private static bool IsEscapeStringPrefix(string sql, int quoteIndex) {
        if (quoteIndex == 0) return false;

        var previous = sql[quoteIndex - 1];
        if (previous is not ('E' or 'e')) return false;

        if (quoteIndex == 1) return true;

        var beforePrevious = sql[quoteIndex - 2];
        return !char.IsLetterOrDigit(beforePrevious) && beforePrevious != '_';
    }

    private static bool IsIdentifierChar(char c) {
        return char.IsLetterOrDigit(c) || c is '_' or '$';
    }

    /// <summary>Reads a <c>$tag$</c> opener at <paramref name="index"/>: <c>$$</c> or <c>$identifier$</c>.</summary>
    private static bool TryReadDollarTag(string sql, int index, out string tag) {
        tag = "";
        var i = index + 1;
        while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_')) {
            // A tag must not start with a digit ($1 is a parameter, not a quote).
            if (i == index + 1 && char.IsDigit(sql[i])) return false;

            i++;
        }

        if (i >= sql.Length || sql[i] != '$') return false;

        tag = sql[index..(i + 1)];
        return true;
    }
}
