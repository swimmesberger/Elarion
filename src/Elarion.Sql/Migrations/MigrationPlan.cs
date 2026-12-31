namespace Elarion.Migrations;

/// <summary>A step with its parsed version and its stream (<see langword="null"/>: the application's), as the plan orders it.</summary>
internal sealed record PlannedStep(MigrationStep Step, MigrationVersion? Version, string? Stream = null) {
    public MigrationStepInfo ToInfo() {
        return new MigrationStepInfo {
            Kind = Step.Kind,
            Name = Step.Name,
            Version = Version?.Text,
            Description = Step.Description,
            Checksum = Step.Checksum,
            Stream = Stream
        };
    }
}

/// <summary>The steps of one stream: one version-ordered sequence plus every problem found among them.</summary>
internal sealed record MigrationStepCatalog {
    /// <summary>Versioned steps of all kinds in one ascending version order.</summary>
    public required IReadOnlyList<PlannedStep> Versioned { get; init; }

    /// <summary>Repeatable steps, sorted by name (ordinal).</summary>
    public required IReadOnlyList<PlannedStep> Repeatable { get; init; }

    /// <summary>
    /// Baseline scripts in ascending version order (ADR-0139). They stand outside the version space of
    /// <see cref="Versioned"/>: a baseline script carries the version of the last step it holds.
    /// </summary>
    public required IReadOnlyList<PlannedStep> Baselines { get; init; }

    /// <summary>Every discovery problem: source errors, unparseable versions, duplicates across all kinds.</summary>
    public required IReadOnlyList<MigrationValidationError> Errors { get; init; }

    /// <summary>The steps of <paramref name="sources"/> as one stream, the application's.</summary>
    public static MigrationStepCatalog Build(IEnumerable<IMigrationStepSource> sources, IServiceProvider services) {
        var (planned, errors) = Discover(sources, services);
        var catalog = FromSteps(planned, null);
        return catalog with { Errors = [.. errors, .. catalog.Errors] };
    }

    /// <summary>Every step of every source with its parsed version, and every problem the sources reported.</summary>
    public static (List<PlannedStep> Planned, List<MigrationValidationError> Errors) Discover(
        IEnumerable<IMigrationStepSource> sources, IServiceProvider services) {
        var errors = new List<MigrationValidationError>();
        var planned = new List<PlannedStep>();

        foreach (var source in sources) {
            var set = source.Discover(services);
            errors.AddRange(set.Errors);
            foreach (var step in set.Steps) {
                if (step.Version is null) {
                    planned.Add(new PlannedStep(step, null));
                    continue;
                }

                if (!MigrationVersion.TryParse(step.Version, out var version)) {
                    errors.Add(new MigrationValidationError {
                        StepName = step.Origin,
                        Message = $"Migration step '{step.Origin}' has an invalid version '{step.Version}'."
                    });
                    continue;
                }

                planned.Add(new PlannedStep(step, version));
            }
        }

        return (planned, errors);
    }

    /// <summary>The catalog of one stream's steps, with the problems among them.</summary>
    /// <param name="steps">The steps of the stream, each carrying <paramref name="stream"/>.</param>
    /// <param name="stream">The stream's name, <see langword="null"/> for the application's.</param>
    public static MigrationStepCatalog FromSteps(IEnumerable<PlannedStep> steps, string? stream) {
        var errors = new List<MigrationValidationError>();
        var planned = steps.ToList();
        var where = stream is null ? "" : $" in migration stream '{stream}'";

        // One version space for every kind of a stream: a SQL script and a code step may not claim the same version, or
        // the history could not tell which one ran. A baseline script is outside it, since it carries the version of
        // the step it ends with; two baseline scripts may still not share one. Streams do not share a version space
        // (ADR-0143): each has its own history.
        var baselines = planned.Where(IsBaseline).OrderBy(p => p.Version).ToList();
        planned.RemoveAll(IsBaseline);
        foreach (var group in planned.Where(p => p.Version is not null).GroupBy(p => p.Version!)
                     .Where(g => g.Count() > 1)) {
            var origins = string.Join(", ", group.Select(p => $"'{p.Step.Origin}'"));
            errors.Add(new MigrationValidationError {
                Stream = stream,
                Message =
                    $"Duplicate migration version {group.Key.Text}{where}: {origins}. Each version must exist exactly once across all steps of a stream."
            });
        }

        foreach (var group in baselines.GroupBy(p => p.Version!).Where(g => g.Count() > 1)) {
            var origins = string.Join(", ", group.Select(p => $"'{p.Step.Origin}'"));
            errors.Add(new MigrationValidationError {
                Stream = stream,
                Message =
                    $"Duplicate baseline script version {group.Key.Text}{where}: {origins}. Each baseline script needs a version of its own."
            });
        }

        foreach (var group in planned.Where(p => p.Version is null).GroupBy(p => p.Step.Name, StringComparer.Ordinal)
                     .Where(g => g.Count() > 1)) {
            var origins = string.Join(", ", group.Select(p => $"'{p.Step.Origin}'"));
            errors.Add(new MigrationValidationError {
                StepName = group.Key,
                Stream = stream,
                Message =
                    $"Duplicate repeatable migration '{group.Key}'{where}: {origins}. Repeatable steps are identified by their name (a script's file name, a required data type's name), which must be unique."
            });
        }

        return new MigrationStepCatalog {
            Versioned = planned.Where(p => p.Version is not null).OrderBy(p => p.Version).ToList(),
            Repeatable = planned.Where(p => p.Version is null).OrderBy(p => p.Step.Name, StringComparer.Ordinal)
                .ToList(),
            Baselines = baselines,
            Errors = errors
        };
    }

    private static bool IsBaseline(PlannedStep planned) {
        return planned.Step is ScriptMigrationStep { IsBaseline: true };
    }
}

/// <summary>What a run would do, given the discovered steps and the current history.</summary>
internal sealed record MigrationPlan {
    /// <summary>
    /// The baseline script a run starts with: the one with the highest version, when the history is empty; otherwise
    /// <see langword="null"/>.
    /// </summary>
    public PlannedStep? PendingBaseline { get; init; }

    /// <summary>
    /// Whether <see cref="PendingBaseline"/> is recorded without running: EF Core brought the database to exactly the state
    /// the script stands for (ADR-0330).
    /// </summary>
    public bool AdoptsBaseline { get; init; }

    /// <summary>Pending versioned steps in version order, all kinds interleaved (out-of-order ones included).</summary>
    public required IReadOnlyList<PlannedStep> PendingVersioned { get; init; }

    /// <summary>The subset of <see cref="PendingVersioned"/> versioned below an already-applied version.</summary>
    public required IReadOnlyList<PlannedStep> OutOfOrder { get; init; }

    /// <summary>Repeatable steps whose checksum changed (or that never ran), in name order.</summary>
    public required IReadOnlyList<PlannedStep> PendingRepeatable { get; init; }

    /// <summary>Checksum/kind mismatches and corrupt history rows — each blocks a migrate.</summary>
    public required IReadOnlyList<MigrationValidationError> Errors { get; init; }

    /// <summary>Unresolved failed rows from earlier non-transactional steps — each blocks a migrate.</summary>
    public required IReadOnlyList<AppliedMigrationRow> FailedRows { get; init; }

    /// <summary>
    /// The newest recorded row (applied, baseline or satisfied) when its version is above every version the plan knows
    /// (its versioned steps and its baseline scripts): the database ran steps of a newer release. A downgrade, which
    /// <see cref="MigrationOptions.AheadOfPlan"/> decides about. <see langword="null"/> when the database is not ahead.
    /// </summary>
    public AppliedMigrationRow? Ahead { get; init; }

    /// <summary>The newest version the plan knows, <see langword="null"/> when it knows none; set with <see cref="Ahead"/>.</summary>
    public MigrationVersion? NewestKnown { get; init; }

    public IEnumerable<PlannedStep> Pending {
        get {
            if (PendingBaseline is not null) yield return PendingBaseline;
            foreach (var planned in PendingVersioned) yield return planned;
            foreach (var planned in PendingRepeatable) yield return planned;
        }
    }
}

/// <summary>What EF Core recorded in a database that has no migration history (ADR-0330).</summary>
/// <param name="Applied">The ids in EF Core's own history table; empty without one.</param>
/// <param name="Known">Every id the plan can account for: those its baseline scripts name and those of its steps, of all streams.</param>
internal sealed record EntityFrameworkHistory(IReadOnlySet<string> Applied, IReadOnlySet<string> Known);

/// <summary>Pure planning shared by migrate, validate, and pending queries.</summary>
internal static class MigrationPlanner {
    private const int NamedMigrations = 5;

    /// <summary>
    /// The newest baseline script that names the EF Core migrations it stands for. A newer one without them, written after
    /// the application left EF Core, does not hide it: the steps between the two bring the database there.
    /// </summary>
    public static PlannedStep? FindAdoptable(MigrationStepCatalog steps) {
        return steps.Baselines.LastOrDefault(p => EntityFrameworkMigrationsOf(p).Count > 0);
    }

    /// <summary>The EF Core migrations a baseline script stands for; empty for every other step.</summary>
    public static IReadOnlyList<string> EntityFrameworkMigrationsOf(PlannedStep planned) {
        return planned.Step is ScriptMigrationStep script ? script.EntityFrameworkMigrations : [];
    }

    /// <summary>
    /// The plan for a database whose history is empty and in which EF Core recorded <paramref name="ef"/> (ADR-0330). It is
    /// taken over only when EF Core ran exactly what <paramref name="baseline"/> stands for; a difference is refused, since
    /// a missing migration would be skipped for good.
    /// </summary>
    public static MigrationPlan BuildOnEntityFramework(MigrationStepCatalog steps, PlannedStep baseline,
        EntityFrameworkHistory ef) {
        var named = EntityFrameworkMigrationsOf(baseline);
        var missing = named.Where(id => !ef.Applied.Contains(id)).ToList();
        var unknown = ef.Applied.Where(id => !ef.Known.Contains(id)).Order(StringComparer.Ordinal).ToList();

        // None of this stream's migrations and none the plan cannot account for: the database is new to the stream, for
        // example to a module added in this release, whose table of ids holds those of the other contexts.
        if (unknown.Count == 0 && missing.Count == named.Count) return Build(steps, []);

        if (unknown.Count == 0 && missing.Count == 0) {
            var marker = new AppliedMigrationRow {
                InstalledRank = 1,
                Kind = MigrationOutcomes.Baseline,
                Version = baseline.Version!.Text,
                Description = baseline.Step.Description,
                StepName = baseline.Step.Name,
                Checksum = null,
                Outcome = MigrationOutcomes.Baseline
            };
            return Build(steps, [marker]) with { PendingBaseline = baseline, AdoptsBaseline = true };
        }

        // An application that keeps its EF Core migrations still holds the missing ones as steps: they run, and each that
        // EF Core ran is recorded as satisfied, as if there were no baseline script.
        if (unknown.Count == 0 && missing.All(id => steps.Versioned.Any(p => p.Step.Name == id)))
            return Build(steps with { Baselines = [] }, []);

        return new MigrationPlan {
            PendingVersioned = [],
            OutOfOrder = [],
            PendingRepeatable = [],
            Errors = [new MigrationValidationError { StepName = baseline.Step.Name, Message = Mismatch(baseline, missing, unknown) }],
            FailedRows = []
        };
    }

    private static string Mismatch(PlannedStep baseline, List<string> missing, List<string> unknown) {
        var version = baseline.Version!.Text;
        var message = "The database has no migration history, and what EF Core recorded in __EFMigrationsHistory is not what the "
                      + $"baseline script '{baseline.Step.Name}' stands for.";
        if (missing.Count > 0)
            message += $" EF Core did not run {Names(missing)}: migrate this database with the last release that holds the EF "
                       + "Core migrations first.";
        if (unknown.Count > 0)
            message += $" The script does not know {Names(unknown)}. When the schema is the script's all the same, for example "
                       + $"because old migrations were combined, record it with 'db baseline {version}"
                       + (baseline.Stream is null ? "" : $" --stream {baseline.Stream}")
                       + "'. When they are another application's, delete the script's "
                       + $"'-- elarion: {MigrationScriptDiscovery.EntityFrameworkMigrationDirective}' lines.";
        return message;
    }

    private static string Names(List<string> ids) {
        var named = string.Join(", ", ids.Take(NamedMigrations).Select(id => $"'{id}'"));
        return ids.Count <= NamedMigrations ? named : $"{named} and {ids.Count - NamedMigrations} more";
    }

    public static MigrationPlan Build(MigrationStepCatalog steps, IReadOnlyList<AppliedMigrationRow> history) {
        var errors = new List<MigrationValidationError>();
        var failedRows = new List<AppliedMigrationRow>();
        var appliedVersions = new Dictionary<MigrationVersion, AppliedMigrationRow>();
        MigrationVersion? baseline = null;
        MigrationVersion? maxKnown = null;
        (AppliedMigrationRow Row, MigrationVersion Version)? newestDone = null;

        foreach (var row in history) {
            if (row.Outcome == MigrationOutcomes.Failed) failedRows.Add(row);

            if (row.Version is null) continue;

            if (!MigrationVersion.TryParse(row.Version, out var version)) {
                errors.Add(new MigrationValidationError {
                    StepName = row.StepName,
                    Message = $"History row {row.InstalledRank} has an unparseable version '{row.Version}'."
                });
                continue;
            }

            appliedVersions[version] = row;
            if (row.Outcome == MigrationOutcomes.Baseline && (baseline is null || version.CompareTo(baseline) > 0))
                baseline = version;

            if (maxKnown is null || version.CompareTo(maxKnown) > 0) maxKnown = version;
            if (row.Outcome != MigrationOutcomes.Failed
                && (newestDone is null || version.CompareTo(newestDone.Value.Version) > 0))
                newestDone = (row, version);
        }

        // A recorded version above everything the plan knows is a database a newer release migrated: running this
        // older plan on it is a downgrade. Rows below the newest known version that the plan no longer holds are steps
        // deleted or squashed into a baseline script (ADR-0139, ADR-0143), and are left alone.
        var newestKnown = steps.Versioned.Concat(steps.Baselines).Select(p => p.Version!).Max();
        var ahead = newestDone is { } done && (newestKnown is null || done.Version.CompareTo(newestKnown) > 0)
            ? done.Row
            : null;

        // A baseline script builds a new database and nothing else (ADR-0139): it runs on an empty history, and the
        // versions it stands for are then skipped like the versions below an explicit baseline.
        PlannedStep? pendingBaseline = null;
        var newestBaseline = steps.Baselines.Count == 0 ? null : steps.Baselines[^1];
        if (history.Count == 0 && newestBaseline is not null) {
            pendingBaseline = newestBaseline;
            baseline = newestBaseline.Version;
        }
        else if (newestBaseline is not null && (maxKnown is null || maxKnown.CompareTo(newestBaseline.Version!) < 0)
                                             && !steps.Versioned.Any(p =>
                                                 (maxKnown is null || p.Version!.CompareTo(maxKnown) > 0)
                                                 && p.Version!.CompareTo(newestBaseline.Version!) <= 0)) {
            // The database stops below the baseline script and the steps that would bring it there are gone: newer
            // steps would run on a schema that lacks the older ones.
            errors.Add(new MigrationValidationError {
                StepName = newestBaseline.Step.Name,
                Message = $"The database's history ends at version {maxKnown?.Text ?? "(none)"}, below the baseline "
                          + $"script '{newestBaseline.Step.Name}' (version {newestBaseline.Version!.Text}), and the plan no "
                          + "longer holds the steps between them. A baseline script runs only on an empty database; "
                          + "migrate this database with a release that still holds those steps first."
            });
        }

        var pendingVersioned = new List<PlannedStep>();
        var outOfOrder = new List<PlannedStep>();
        foreach (var planned in steps.Versioned) {
            var step = planned.Step;
            if (appliedVersions.TryGetValue(planned.Version!, out var row)) {
                // A baseline row is a prefix marker, not an identity: only a real row pins kind and content.
                if (row.Outcome != MigrationOutcomes.Baseline && row.Kind != step.Kind)
                    errors.Add(new MigrationValidationError {
                        StepName = step.Name,
                        Message = $"Version {planned.Version!.Text} was recorded for a '{row.Kind}' step "
                                  + $"('{row.StepName}') but is now claimed by the '{step.Kind}' step '{step.Name}'. "
                                  + "A version identifies one step forever; give the new step its own version."
                    });
                // Only applied rows are checksum-guarded: editing a failed script is the legitimate fix path,
                // and baseline/satisfied rows never had this content.
                else if (row.Outcome == MigrationOutcomes.Applied && row.Checksum is not null
                                                                  && step.Checksum is not null
                                                                  && row.Checksum != step.Checksum)
                    errors.Add(new MigrationValidationError {
                        StepName = step.Name,
                        Message = $"Checksum mismatch for applied migration '{step.Name}': "
                                  + $"applied {row.Checksum}, resource {step.Checksum}. "
                                  + "An applied script was edited; either revert the edit or add a new migration script with the change."
                    });

                continue;
            }

            // Versions at or below an explicit baseline are the schema the baseline declared already present.
            if (baseline is not null && planned.Version!.CompareTo(baseline) <= 0) continue;

            pendingVersioned.Add(planned);
            if (maxKnown is not null && planned.Version!.CompareTo(maxKnown) < 0) outOfOrder.Add(planned);
        }

        // A repeatable reruns when its latest recorded checksum (highest rank per name) differs.
        var latestRepeatable = new Dictionary<string, AppliedMigrationRow>(StringComparer.Ordinal);
        foreach (var row in history)
            if (row.Version is null && row.Outcome == MigrationOutcomes.Applied)
                latestRepeatable[row.StepName] = row;

        var pendingRepeatable = steps.Repeatable
            .Where(planned => !latestRepeatable.TryGetValue(planned.Step.Name, out var row) ||
                              row.Checksum != planned.Step.Checksum)
            .ToList();

        return new MigrationPlan {
            PendingBaseline = pendingBaseline,
            PendingVersioned = pendingVersioned,
            OutOfOrder = outOfOrder,
            PendingRepeatable = pendingRepeatable,
            Errors = errors,
            FailedRows = failedRows,
            Ahead = ahead,
            NewestKnown = newestKnown
        };
    }
}
