using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Data.Common;
using System.Globalization;
using System.Text;

namespace Elarion.Sql;

/// <summary>
/// Turns the named parameters of an Npgsql command into positional ones (<c>$1</c>, <c>$2</c>) right before the tier
/// executes it. Npgsql parses and rewrites the text of a command with named parameters on every execution; a command
/// whose parameters are all unnamed is sent as written. The tier's texts are a small fixed set, so each is rewritten
/// once and cached: an execution then costs one lookup and the parameters' new order.
/// </summary>
/// <remarks>
/// <para>
/// Every statement keeps its named form where it is written and read (<c>@customer_name</c>): in the generated
/// constants, in <see cref="SqlStatement.Text"/>, in what <see cref="SqlCommandListeners"/> observe, and for any
/// provider but Npgsql. Named parameters are what hand-written SQL binds, and what a statement composed at run time
/// (a tenant filter, a row lock, a partial update) adds to; the rewrite sees the command as it is executed, whole.
/// </para>
/// <para>
/// A command is left as it is, and Npgsql binds its names, when it cannot be rewritten exactly: a parameter is already
/// positional, two parameters share a name, a placeholder has no parameter, the text numbers placeholders itself, or it
/// holds more than one statement (a positional command is sent as one statement). A parameter the text never names is
/// dropped, as Npgsql ignores it. A name in the text that no parameter has (an operator such as <c>@&gt;</c>, or a name
/// inside a string, quoted identifier or comment) stays as written.
/// </para>
/// </remarks>
internal static class SqlPositionalParameters {
    // Distinct texts kept, each under its named and its positional text. The tier's own statements are a few per
    // record; a text built per call adds one per shape. A full cache starts over: the hot texts are rewritten again on
    // their next execution, instead of every new text staying named for the life of the process.
    private const int MaxCachedTexts = 4096;

    private static readonly ConcurrentDictionary<string, Form> Forms = new(StringComparer.Ordinal);
    private static int _cachedTexts;
    private static Type? _npgsqlCommandType;

    /// <summary>Rewrites <paramref name="command"/> to positional parameters when it is an Npgsql command that can be.</summary>
    /// <returns>What became of the command; the tier ignores it, tests read it.</returns>
    public static SqlPositionalOutcome Apply(DbCommand command) {
        if (!IsNpgsql(command)) return SqlPositionalOutcome.NotNpgsql;

        var parameters = command.Parameters;
        // No parameters: nothing to bind. An unnamed first parameter: the command is positional already.
        if (parameters.Count == 0 || string.IsNullOrEmpty(parameters[0].ParameterName))
            return SqlPositionalOutcome.AlreadyPositional;

        var text = command.CommandText;
        if (!Forms.TryGetValue(text, out var form)) {
            var built = Build(text, parameters, out var textHasNoForm);
            // A text that has no positional form for any parameters is remembered as such, so it is examined once; a
            // failure of these parameters (two of one name, an unnamed one after a named one) is not held against it.
            if (built is null && !textHasNoForm) return SqlPositionalOutcome.LeftNamed;

            form = Remember(text, built ?? Form.None);
            if (form != Form.None) Remember(form.Text, form);
        }

        if (form == Form.None) return SqlPositionalOutcome.LeftNamed;

        SqlPositionalOutcome outcome;
        if (parameters.Count == form.Names.Length ? InOrder(parameters, form) : InOrderDroppingUnused(parameters, form))
            outcome = SqlPositionalOutcome.Rewritten;
        else if (Reorder(parameters, form)) outcome = SqlPositionalOutcome.Reordered;
        else return SqlPositionalOutcome.LeftNamed;

        for (var i = 0; i < parameters.Count; i++) parameters[i].ParameterName = "";
        if (!ReferenceEquals(text, form.Text)) command.CommandText = form.Text;
        return outcome;
    }

    private static Form Remember(string text, Form form) {
        // ConcurrentDictionary.Count takes every lock; the bound is kept with a counter of its own.
        if (Volatile.Read(ref _cachedTexts) >= MaxCachedTexts) {
            Forms.Clear();
            Volatile.Write(ref _cachedTexts, 0);
        }

        var stored = Forms.GetOrAdd(text, form);
        if (ReferenceEquals(stored, form)) Interlocked.Increment(ref _cachedTexts);
        return stored;
    }

    internal static bool IsNpgsql(DbCommand command) {
        var type = command.GetType();
        if (ReferenceEquals(type, _npgsqlCommandType)) return true;
        if (!SqlProviderDetection.IsNpgsql(command)) return false;

        _npgsqlCommandType = type;
        return true;
    }

    private static bool InOrder(DbParameterCollection parameters, Form form) {
        for (var i = 0; i < form.Names.Length; i++)
            if (!Trimmed(parameters[i].ParameterName).Equals(form.Names[i], StringComparison.OrdinalIgnoreCase))
                return false;

        return true;
    }

    // Whether the parameters the text names are bound in placeholder order, the others (a row's tenant column, which
    // its stamp only checks) aside; those are dropped then, as Npgsql ignores an unused named parameter.
    private static bool InOrderDroppingUnused(DbParameterCollection parameters, Form form) {
        var next = 0;
        for (var i = 0; i < parameters.Count; i++) {
            var name = Trimmed(parameters[i].ParameterName);
            if (next < form.Names.Length && name.Equals(form.Names[next], StringComparison.OrdinalIgnoreCase)) next++;
            else if (name.IsEmpty || form.Positions.GetAlternateLookup<ReadOnlySpan<char>>().ContainsKey(name)
                     || form.IsUnboundName(name)) return false;
        }

        if (next != form.Names.Length) return false;

        for (var i = parameters.Count - 1; i >= 0; i--)
            if (!form.Positions.GetAlternateLookup<ReadOnlySpan<char>>().ContainsKey(Trimmed(parameters[i].ParameterName)))
                parameters.RemoveAt(i);

        return true;
    }

    // Puts the parameters in the order of their placeholders and drops those the text never names, as Npgsql ignores an
    // unused named parameter (a row's tenant column, which its stamp only checks). False when a placeholder has no
    // parameter, two parameters share one, or a parameter is named where the form found no placeholder of that name: the
    // form was built for other parameters.
    private static bool Reorder(DbParameterCollection parameters, Form form) {
        var count = form.Names.Length;
        var ordered = ArrayPool<DbParameter?>.Shared.Rent(count);
        try {
            Array.Clear(ordered, 0, count);
            var positions = form.Positions.GetAlternateLookup<ReadOnlySpan<char>>();
            var placed = 0;
            for (var i = 0; i < parameters.Count; i++) {
                var parameter = parameters[i];
                var name = Trimmed(parameter.ParameterName);
                if (positions.TryGetValue(name, out var position)) {
                    if (ordered[position] is not null) return false;

                    ordered[position] = parameter;
                    placed++;
                }
                else if (name.IsEmpty || form.IsUnboundName(name)) {
                    return false;
                }
            }

            if (placed != count) return false;

            parameters.Clear();
            for (var i = 0; i < count; i++) parameters.Add(ordered[i]!);
            return true;
        }
        finally {
            Array.Clear(ordered, 0, count);
            ArrayPool<DbParameter?>.Shared.Return(ordered);
        }
    }

    // A parameter's name without the prefix a provider allows on it, as Npgsql compares names.
    private static ReadOnlySpan<char> Trimmed(string? name) {
        if (string.IsNullOrEmpty(name)) return [];

        return name[0] is '@' or ':' ? name.AsSpan(1) : name;
    }

    /// <summary>
    /// The positional form of <paramref name="text"/> for these parameters, or <see langword="null"/> when it has none:
    /// each <c>@name</c> of a parameter, outside strings, quoted identifiers and comments, becomes <c>$n</c>, numbered
    /// by first appearance (a name used twice keeps its number).
    /// </summary>
    /// <param name="text">The command's text.</param>
    /// <param name="parameters">The command's parameters.</param>
    /// <param name="textHasNoForm">
    /// Whether the text itself has no positional form, whatever the parameters: it holds more than one statement, or
    /// numbers placeholders of its own.
    /// </param>
    internal static Form? Build(string text, DbParameterCollection parameters, out bool textHasNoForm) {
        textHasNoForm = false;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (DbParameter parameter in parameters) {
            var name = Trimmed(parameter.ParameterName);
            if (name.IsEmpty || !names.Add(name.ToString())) return null;
        }

        var positions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>(names.Count);
        List<string>? unbound = null;
        var builder = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length) {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            int end;
            if (c == '\'') {
                end = SkipQuoted(text, i, '\'', EscapesWithBackslash(text, i));
            }
            else if (c == '"') {
                end = SkipQuoted(text, i, '"', backslash: false);
            }
            else if (c == '-' && next == '-') {
                end = text.IndexOf('\n', i);
                if (end < 0) end = text.Length;
            }
            else if (c == '/' && next == '*') {
                end = SkipBlockComment(text, i);
            }
            else if (c == '$' && DollarTagEnd(text, i) is var tagEnd and > 0) {
                var tag = text.AsSpan(i, tagEnd - i + 1);
                var close = text.AsSpan(tagEnd + 1).IndexOf(tag, StringComparison.Ordinal);
                end = close < 0 ? text.Length : tagEnd + 1 + close + tag.Length;
            }
            else if (c == '$' && char.IsAsciiDigit(next) && (i == 0 || !IsNamePart(text[i - 1]))) {
                // The text numbers placeholders itself: named and positional parameters do not mix.
                textHasNoForm = true;
                return null;
            }
            else if (c == ';') {
                // A positional command is sent as one statement; only trailing whitespace may follow.
                if (!text.AsSpan(i + 1).IsWhiteSpace()) {
                    textHasNoForm = true;
                    return null;
                }

                end = i + 1;
            }
            else if (c == '@' && IsNameStart(next) && (i == 0 || !IsNamePart(text[i - 1]))) {
                end = i + 1;
                while (end < text.Length && IsNamePart(text[end])) end++;
                var name = text[(i + 1)..end];
                if (names.Contains(name)) {
                    if (!positions.TryGetValue(name, out var position)) {
                        position = order.Count;
                        positions[name] = position;
                        order.Add(name);
                    }

                    builder.Append('$').Append((position + 1).ToString(CultureInfo.InvariantCulture));
                    i = end;
                    continue;
                }

                // A name no parameter has stays as written; a later command that binds it was not this form's.
                (unbound ??= []).Add(name);
            }
            else {
                end = i + 1;
            }

            builder.Append(text, i, end - i);
            i = end;
        }

        // No placeholder at all: nothing to number, and the parameters would all be dropped.
        if (order.Count == 0) return null;

        return new Form(builder.ToString(), [.. order], positions, unbound?.ToArray() ?? []);
    }

    // E'…' (and e'…') is the escape string syntax, where a backslash escapes the next character.
    private static bool EscapesWithBackslash(string text, int quote) {
        return quote > 0 && text[quote - 1] is 'E' or 'e' && (quote == 1 || !IsNamePart(text[quote - 2]));
    }

    // The index after the closing quote; a doubled quote is part of the content.
    private static int SkipQuoted(string text, int start, char quote, bool backslash) {
        var i = start + 1;
        while (i < text.Length) {
            var c = text[i];
            if (backslash && c == '\\') {
                i += 2;
                continue;
            }

            if (c == quote) {
                if (i + 1 < text.Length && text[i + 1] == quote) {
                    i += 2;
                    continue;
                }

                return i + 1;
            }

            i++;
        }

        return text.Length;
    }

    // Block comments nest in PostgreSQL.
    private static int SkipBlockComment(string text, int start) {
        var depth = 0;
        var i = start;
        while (i < text.Length - 1) {
            if (text[i] == '/' && text[i + 1] == '*') {
                depth++;
                i += 2;
            }
            else if (text[i] == '*' && text[i + 1] == '/') {
                depth--;
                i += 2;
                if (depth == 0) return i;
            }
            else {
                i++;
            }
        }

        return text.Length;
    }

    // The index of the closing '$' of a dollar-quote tag ($$ or $tag$) starting at start, or -1: a tag does not start
    // with a digit, so $1 is a positional parameter, not a quote.
    private static int DollarTagEnd(string text, int start) {
        if (start > 0 && IsNamePart(text[start - 1])) return -1;

        var i = start + 1;
        if (i < text.Length && text[i] == '$') return i;
        if (i >= text.Length || !IsNameStart(text[i])) return -1;

        while (i < text.Length && IsNamePart(text[i])) i++;
        return i < text.Length && text[i] == '$' ? i : -1;
    }

    private static bool IsNameStart(char c) {
        return char.IsLetter(c) || c == '_';
    }

    private static bool IsNamePart(char c) {
        return char.IsLetterOrDigit(c) || c == '_';
    }

    /// <summary>A text's positional form: the text with <c>$n</c>, and the parameter names in the order of n.</summary>
    internal sealed class Form(string text, string[] names, Dictionary<string, int> positions, string[] unboundNames) {
        /// <summary>A text that stays named.</summary>
        public static readonly Form None =
            new("", [], new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase), []);

        public string Text { get; } = text;

        public string[] Names { get; } = names;

        public Dictionary<string, int> Positions { get; } = positions;

        // The @names in the text no parameter had when the form was built.
        public bool IsUnboundName(ReadOnlySpan<char> name) {
            foreach (var unbound in unboundNames)
                if (name.Equals(unbound, StringComparison.OrdinalIgnoreCase)) return true;

            return false;
        }
    }
}

/// <summary>What <see cref="SqlPositionalParameters.Apply"/> did to a command.</summary>
internal enum SqlPositionalOutcome {
    /// <summary>Not an Npgsql command: left as it is.</summary>
    NotNpgsql,

    /// <summary>No parameters, or unnamed ones already: left as it is.</summary>
    AlreadyPositional,

    /// <summary>Rewritten; the parameters were bound in placeholder order already, unused ones aside, which were dropped.</summary>
    Rewritten,

    /// <summary>Rewritten after putting the parameters in placeholder order.</summary>
    Reordered,

    /// <summary>Left named, for Npgsql to bind: no exact positional form.</summary>
    LeftNamed
}

/// <summary>
/// The tier's way to execute a command it built: each rewrites an Npgsql command to positional parameters first
/// (<see cref="SqlPositionalParameters"/>). For the framework's stores that bind a command by hand.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class SqlCommandExecution {
    /// <summary>Executes <paramref name="command"/> and reads its rows.</summary>
    public static Task<DbDataReader> RunReaderAsync(this DbCommand command, CancellationToken cancellationToken) {
        SqlPositionalParameters.Apply(command);
        return command.ExecuteReaderAsync(cancellationToken);
    }

    /// <summary>Executes <paramref name="command"/> and reads its rows as <paramref name="behavior"/> says.</summary>
    public static Task<DbDataReader> RunReaderAsync(this DbCommand command, System.Data.CommandBehavior behavior,
        CancellationToken cancellationToken) {
        SqlPositionalParameters.Apply(command);
        return command.ExecuteReaderAsync(behavior, cancellationToken);
    }

    /// <summary>Executes <paramref name="command"/> and answers the number of rows it changed.</summary>
    public static Task<int> RunNonQueryAsync(this DbCommand command, CancellationToken cancellationToken) {
        SqlPositionalParameters.Apply(command);
        return command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Executes <paramref name="command"/> and answers its first value.</summary>
    public static Task<object?> RunScalarAsync(this DbCommand command, CancellationToken cancellationToken) {
        SqlPositionalParameters.Apply(command);
        return command.ExecuteScalarAsync(cancellationToken);
    }
}
