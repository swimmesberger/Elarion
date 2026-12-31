using System.Reflection;

namespace Elarion.Migrations;

/// <summary>One discovered, parsed, and checksummed embedded SQL script, as a plan step.</summary>
internal sealed class ScriptMigrationStep : MigrationStep {
    /// <summary>The full manifest resource name the script came from.</summary>
    public required string ResourceName { get; init; }

    /// <summary>
    /// The assembly the script is embedded in; with <see cref="ResourceName"/> it decides the script's stream
    /// (ADR-0143). <see langword="null"/> only for a script built by hand in a test, which belongs to the application.
    /// </summary>
    public Assembly? SourceAssembly { get; init; }

    /// <summary>The script file name (the resource name's last segment), e.g. <c>V1__init.sql</c>.</summary>
    public required string ScriptName { get; init; }

    /// <summary>
    /// The normalized (BOM-stripped, CRLF→LF) script content as it is sent; for a baseline script without the dump
    /// tool's client lines.
    /// </summary>
    public required string Sql { get; init; }

    /// <summary>SHA-256 (lowercase hex) of the normalized content of the file.</summary>
    public required string ContentChecksum { get; init; }

    /// <summary>Whether the script carries the <c>-- elarion: no-transaction</c> directive.</summary>
    public required bool NoTransaction { get; init; }

    /// <summary>The parsed version, or <see langword="null"/> for a repeatable script.</summary>
    public required MigrationVersion? ParsedVersion { get; init; }

    public required string ScriptDescription { get; init; }

    /// <summary>
    /// Whether this is a baseline script (<c>B{version}__{description}.sql</c>, ADR-0139): it runs only on a database
    /// whose history is empty, and stands for every versioned step at or below its version.
    /// </summary>
    public bool IsBaseline { get; init; }

    /// <summary>
    /// The ids of the EF Core migrations a baseline script stands for, from its <c>-- elarion: ef-migration {id}</c> lines
    /// (ADR-0330): a database that EF Core brought to exactly this state is recorded as being at the script's version.
    /// </summary>
    public IReadOnlyList<string> EntityFrameworkMigrations { get; init; } = [];

    public override string Kind => MigrationStepKinds.Sql;

    public override string Name => ScriptName;

    public override string? Version => ParsedVersion?.Text;

    public override string Description => ScriptDescription;

    public override string Origin => ResourceName;

    public override string? Checksum => ContentChecksum;

    public override bool UseTransaction => !NoTransaction;

    // A half-applied schema needs a human: a failed versioned no-transaction script fails closed. A repeatable
    // is idempotent by doctrine and its changed checksum was never recorded, so it simply retries.
    public override bool RecordsFailedRow => ParsedVersion is not null;

    public override Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        return IsBaseline
            ? context.ExecuteBaselineScriptAsync(Sql, cancellationToken)
            : context.ExecuteSqlAsync(Sql, cancellationToken);
    }
}

/// <summary>The embedded-SQL-script step source (<see cref="MigrationOptions.AddScripts"/>).</summary>
internal sealed class ScriptStepSource(IReadOnlyList<MigrationScriptSource> sources) : IMigrationStepSource {
    public MigrationStepSet Discover(IServiceProvider services) {
        return MigrationScriptDiscovery.Discover(sources);
    }
}
