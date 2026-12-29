using System.Reflection;

namespace Elarion.Migrations;

/// <summary>One stream as the runner drives it: its name (<see langword="null"/> for the application's) and its history.</summary>
internal sealed record PlannedStreamDefinition(
    string? Name,
    MigrationHistoryLocation Location,
    IReadOnlyList<MigrationStreamScope> Scopes,
    MigrationStore Store = MigrationStore.Tenant,
    IReadOnlyList<string>? ReadSurface = null,
    bool RunsFirst = false) {
    /// <summary>How logs and messages name the stream.</summary>
    public string DisplayName => Name is null ? "the application's stream" : $"stream '{Name}'";
}

/// <summary>
/// The streams of a plan, checked and in run order (ADR-0143): the streams that run first (ADR-0319), then the other
/// declared ones, each group in dependency order, ties by ordinal name, then the application's stream. Decides which stream a step belongs to.
/// </summary>
internal sealed class MigrationStreamSet {
    private readonly Dictionary<string, PlannedStreamDefinition> _byName;

    private MigrationStreamSet(IReadOnlyList<PlannedStreamDefinition> ordered) {
        Ordered = ordered;
        _byName = ordered.Where(s => s.Name is not null).ToDictionary(s => s.Name!, StringComparer.Ordinal);
    }

    /// <summary>Every stream in the order they run, the application's last.</summary>
    public IReadOnlyList<PlannedStreamDefinition> Ordered { get; }

    /// <summary>The application's stream.</summary>
    public PlannedStreamDefinition Application => Ordered[^1];

    /// <summary>The embedded-script sources of the declared streams' scopes, scanned without an <c>AddScripts</c> call.</summary>
    public IEnumerable<MigrationScriptSource> ScriptSources =>
        Ordered.SelectMany(stream => stream.Scopes)
            .Select(scope => new MigrationScriptSource(scope.Assembly, scope.Namespace is null ? null : scope.Namespace + "."));

    /// <summary>Checks <paramref name="streams"/> and orders them; a problem is a configuration error, thrown.</summary>
    /// <exception cref="MigrationException">A stream is malformed, named twice, or shares its history with another.</exception>
    public static MigrationStreamSet Create(IReadOnlyList<MigrationStream> streams, string historyTableName) {
        var problems = new List<string>();
        var application = new PlannedStreamDefinition(null, new MigrationHistoryLocation { TableName = historyTableName }, []);
        var byName = new Dictionary<string, MigrationStream>(StringComparer.Ordinal);
        var locations = new Dictionary<(string? Schema, string Table), string>();
        locations[(null, historyTableName)] = application.DisplayName;

        foreach (var stream in streams) {
            if (string.IsNullOrWhiteSpace(stream.Name)) {
                problems.Add("A migration stream has no name.");
                continue;
            }

            if (!byName.TryAdd(stream.Name, stream)) {
                problems.Add($"Migration stream '{stream.Name}' is declared twice; a stream name is unique in the plan.");
                continue;
            }

            if (stream.Schema is not null && !IsPlainIdentifier(stream.Schema))
                problems.Add($"Migration stream '{stream.Name}' names the schema '{stream.Schema}', which is not a plain "
                             + "identifier (letters, digits, underscores, not starting with a digit).");
            if (stream.HistoryTableName is not null && !IsPlainIdentifier(stream.HistoryTableName))
                problems.Add($"Migration stream '{stream.Name}' names the history table '{stream.HistoryTableName}', which "
                             + "is not a plain identifier (letters, digits, underscores, not starting with a digit).");
            foreach (var scope in stream.Scopes)
                if (scope.Namespace is { } ns && string.IsNullOrWhiteSpace(ns))
                    problems.Add($"Migration stream '{stream.Name}' has a scope with a blank namespace; leave it null to "
                                 + "take the whole assembly.");

            var location = (stream.Schema, stream.HistoryTableName ?? historyTableName);
            if (!locations.TryAdd(location, $"stream '{stream.Name}'"))
                problems.Add($"Migration stream '{stream.Name}' keeps its history in "
                             + $"{(location.Schema is null ? location.Item2 : location.Schema + "." + location.Item2)}, where "
                             + $"{locations[location]} keeps its own. Give the stream a schema or a history table of its own.");
        }

        if (problems.Count > 0)
            throw new MigrationException("The migration streams are not valid:\n" +
                                         string.Join("\n", problems.Select(p => "- " + p)));

        var ordered = Order(byName)
            .Select(stream => new PlannedStreamDefinition(
                stream.Name,
                new MigrationHistoryLocation {
                    Schema = stream.Schema, TableName = stream.HistoryTableName ?? historyTableName
                },
                stream.Scopes,
                stream.Store,
                stream.ReadSurface,
                stream.RunsFirst))
            .Append(application)
            .ToList();
        return new MigrationStreamSet(ordered);
    }

    /// <summary>The stream of that name; <see langword="null"/> is the application's.</summary>
    /// <exception cref="MigrationException">No stream carries the name.</exception>
    public PlannedStreamDefinition Find(string? name) {
        if (name is null)
            return Application;

        return _byName.TryGetValue(name, out var stream)
            ? stream
            : throw new MigrationException(
                $"No migration stream is named '{name}'. Pass null for the application's stream"
                + (_byName.Count == 0
                    ? "; the plan has no other."
                    : "; the plan's other streams are " +
                      string.Join(", ", _byName.Keys.Order(StringComparer.Ordinal).Select(n => $"'{n}'")) + "."));
    }

    /// <summary>
    /// The stream <paramref name="step"/> belongs to: the declared stream whose scope contains where it comes from, the
    /// longest namespace winning; <see langword="null"/>, the application's, when none does.
    /// </summary>
    /// <param name="step">The step.</param>
    /// <param name="conflict">The problem when two streams claim the step equally; the step then stays unassigned.</param>
    public string? StreamOf(MigrationStep step, out MigrationValidationError? conflict) {
        conflict = null;
        if (!TryGetOwner(step, out var assembly, out var name))
            return null;

        // A longer namespace beats any tie below it, so a tie is only a conflict once every scope was seen.
        PlannedStreamDefinition? best = null;
        PlannedStreamDefinition? tie = null;
        var bestLength = int.MinValue;
        foreach (var stream in Ordered) {
            if (stream.Name is null)
                continue;

            foreach (var scope in stream.Scopes) {
                if (scope.Assembly != assembly)
                    continue;
                if (scope.Namespace is not null && !name.StartsWith(scope.Namespace + ".", StringComparison.Ordinal))
                    continue;

                var length = scope.Namespace?.Length ?? -1;
                if (length < bestLength || (length == bestLength && ReferenceEquals(best, stream)))
                    continue;

                if (length == bestLength) {
                    tie = stream;
                    continue;
                }

                best = stream;
                tie = null;
                bestLength = length;
            }
        }

        if (best is not null && tie is not null) {
            conflict = new MigrationValidationError {
                StepName = step.Name,
                Message = $"Migration step '{step.Origin}' lies in the scopes of both stream '{best.Name}' and "
                          + $"stream '{tie.Name}'; a step belongs to one stream."
            };
            return null;
        }

        return best?.Name;
    }

    private static bool TryGetOwner(MigrationStep step, out Assembly assembly, out string name) {
        switch (step) {
            case ScriptMigrationStep { SourceAssembly: { } scriptAssembly } script:
                assembly = scriptAssembly;
                name = script.ResourceName;
                return true;
            default:
                if (step.OwnerType is { } type) {
                    assembly = type.Assembly;
                    name = type.FullName ?? type.Name;
                    return true;
                }

                assembly = null!;
                name = "";
                return false;
        }
    }

    // Those that run first, then the others. A dependency across the two groups needs no look: it already ran, or the
    // stream asked to run before it.
    private static IEnumerable<MigrationStream> Order(Dictionary<string, MigrationStream> streams) {
        var groups = streams.Values.ToLookup(static stream => stream.RunsFirst);
        return OrderByDependency(groups[true]).Concat(OrderByDependency(groups[false]));
    }

    // Dependency order, ties by ordinal name; a cycle runs its members by name, starting with the first not yet run.
    private static List<MigrationStream> OrderByDependency(IEnumerable<MigrationStream> group) {
        var streams = group.ToDictionary(static stream => stream.Name, StringComparer.Ordinal);
        var remaining = new SortedDictionary<string, MigrationStream>(streams, StringComparer.Ordinal);
        var done = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<MigrationStream>(streams.Count);
        while (remaining.Count > 0) {
            var next = remaining.Values.FirstOrDefault(stream => stream.DependsOn.All(dependency =>
                           dependency == stream.Name || !streams.ContainsKey(dependency) || done.Contains(dependency)))
                       ?? remaining.Values.First();
            ordered.Add(next);
            done.Add(next.Name);
            remaining.Remove(next.Name);
        }

        return ordered;
    }

    private static bool IsPlainIdentifier(string name) {
        return name.Length > 0
               && (char.IsAsciiLetter(name[0]) || name[0] == '_')
               && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    }
}

/// <summary>One stream's steps, as the runner plans it.</summary>
internal sealed record PlannedStream(PlannedStreamDefinition Definition, MigrationStepCatalog Steps);

/// <summary>Every stream's steps in run order, plus every discovery problem of the plan.</summary>
internal sealed record MigrationCatalog {
    /// <summary>Every stream, in the order they run.</summary>
    public required IReadOnlyList<PlannedStream> Streams { get; init; }

    /// <summary>Every problem: those of the sources, of step assignment and of each stream's steps.</summary>
    public required IReadOnlyList<MigrationValidationError> Errors { get; init; }

    public static MigrationCatalog Build(IEnumerable<IMigrationStepSource> sources, MigrationStreamSet streams,
        IServiceProvider services) {
        var (planned, errors) = MigrationStepCatalog.Discover(sources, services);
        var byStream = new Dictionary<string, List<PlannedStep>>(StringComparer.Ordinal);
        var application = new List<PlannedStep>();
        foreach (var step in planned) {
            var stream = streams.StreamOf(step.Step, out var conflict);
            if (conflict is not null) {
                errors.Add(conflict);
                continue;
            }

            if (stream is null) {
                application.Add(step);
                continue;
            }

            if (!byStream.TryGetValue(stream, out var list))
                byStream[stream] = list = [];
            list.Add(step with { Stream = stream });
        }

        var result = new List<PlannedStream>(streams.Ordered.Count);
        foreach (var definition in streams.Ordered) {
            var steps = definition.Name is null
                ? application
                : byStream.TryGetValue(definition.Name, out var list)
                    ? list
                    : [];
            var catalog = MigrationStepCatalog.FromSteps(steps, definition.Name);
            errors.AddRange(catalog.Errors);
            result.Add(new PlannedStream(definition, catalog));
        }

        return new MigrationCatalog { Streams = result, Errors = errors };
    }
}
