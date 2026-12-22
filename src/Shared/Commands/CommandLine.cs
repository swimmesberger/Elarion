using System.Text;

namespace Elarion.Commands;

// The parsing of the application's command line (ADR-0150, ADR-0163), compiled into each package that adds commands
// (the database commands, the job commands), so every command reads its options and reports a usage error alike.

/// <summary>A command that cannot go on, with the message to print and the exit code.</summary>
internal sealed class CommandException(string message, int exitCode) : Exception(message) {
    /// <summary>The exit code of a usage error: an unknown command, an unknown option, a missing argument.</summary>
    public const int UsageError = 2;

    public int ExitCode { get; } = exitCode;
}

/// <summary>The arguments of a command: <c>group verb [arguments] [--option value | --option=value | --flag]</c>.</summary>
internal sealed class CommandLine {
    private readonly List<string> _arguments = [];
    private readonly Dictionary<string, string?> _options = new(StringComparer.Ordinal);
    private readonly HashSet<string> _read = new(StringComparer.Ordinal);
    private int _argumentsRead;

    private CommandLine(string group, string verb) {
        Group = group;
        Verb = verb;
    }

    public string Group { get; }

    public string Verb { get; }

    public static CommandLine Parse(IReadOnlyList<string> args) {
        var line = new CommandLine(args[0], args.Count > 1 ? args[1] : "help");
        for (var i = 2; i < args.Count; i++) {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal)) {
                line._arguments.Add(arg);
                continue;
            }

            var equals = arg.IndexOf('=', StringComparison.Ordinal);
            if (equals > 2) {
                line._options[arg[2..equals]] = arg[(equals + 1)..];
                continue;
            }

            var name = arg[2..];
            if (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                line._options[name] = args[++i];
            else
                line._options[name] = null;
        }

        return line;
    }

    public string? Option(string name) {
        _read.Add(name);
        if (!_options.TryGetValue(name, out var value)) return null;

        return value ?? throw new CommandException($"--{name} needs a value.", CommandException.UsageError);
    }

    public bool Flag(string name) {
        _read.Add(name);
        if (!_options.TryGetValue(name, out var value)) return false;

        // "--force value" read the next word as the flag's value; it is an argument after all.
        if (value is not null) _arguments.Add(value);
        return true;
    }

    /// <summary>Whether the command line names <paramref name="name"/>, with or without a value.</summary>
    public bool HasOption(string name) {
        return _options.ContainsKey(name);
    }

    public string? Argument(int index) {
        _argumentsRead = Math.Max(_argumentsRead, index + 1);
        return index < _arguments.Count ? _arguments[index] : null;
    }

    /// <summary>Refuses an option or argument the command did not read.</summary>
    public void ExpectNoOther(int arguments = 0) {
        var unknown = _options.Keys.Where(name => !_read.Contains(name)).ToList();
        if (unknown.Count > 0)
            throw new CommandException(
                $"{Group} {Verb} does not take {string.Join(", ", unknown.Select(n => "--" + n))}.", CommandException.UsageError);

        if (_arguments.Count > Math.Max(arguments, _argumentsRead))
            throw new CommandException(
                $"{Group} {Verb} does not take '{string.Join(' ', _arguments.Skip(arguments))}'.", CommandException.UsageError);
    }

    /// <summary>A command line into words: spaces separate, double quotes group.</summary>
    public static IReadOnlyList<string> Split(string commandLine) {
        var words = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        var any = false;
        foreach (var c in commandLine) {
            if (c == '"') {
                quoted = !quoted;
                any = true;
                continue;
            }

            if (char.IsWhiteSpace(c) && !quoted) {
                if (any) words.Add(current.ToString());
                current.Clear();
                any = false;
                continue;
            }

            current.Append(c);
            any = true;
        }

        if (any) words.Add(current.ToString());
        return words;
    }
}
