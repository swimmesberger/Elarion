namespace Elarion.Migrations;

/// <summary>One problem found by <see cref="IMigrationRunner.ValidateAsync"/>.</summary>
public sealed record MigrationValidationError {
    /// <summary>The step (name, file name or resource name) the problem concerns, when attributable to one.</summary>
    public string? StepName { get; init; }

    /// <summary>
    /// The <see cref="MigrationStream"/> the problem concerns, or <see langword="null"/> for the application's stream
    /// and for a problem of no stream in particular (ADR-0143).
    /// </summary>
    public string? Stream { get; init; }

    /// <summary>What is wrong and how to resolve it.</summary>
    public required string Message { get; init; }
}

/// <summary>The point-in-time report produced by <see cref="IMigrationRunner.ValidateAsync"/>; never writes.</summary>
public sealed record MigrationValidationResult {
    /// <summary>
    /// Everything that would make <see cref="IMigrationRunner.MigrateAsync"/> fail before applying
    /// anything: invalid steps or script resources, checksum mismatches, unresolved failed migrations,
    /// out-of-order scripts under <see cref="OutOfOrderPolicy.Deny"/>, and a history ahead of its plan under
    /// <see cref="AheadOfPlanPolicy.Deny"/>.
    /// </summary>
    public required IReadOnlyList<MigrationValidationError> Errors { get; init; }

    /// <summary>
    /// The steps a <see cref="IMigrationRunner.MigrateAsync"/> would apply, in execution order: stream by stream, each
    /// stream's steps in its version order.
    /// </summary>
    public required IReadOnlyList<MigrationStepInfo> Pending { get; init; }

    /// <summary>
    /// The history tables in the database that no stream of the plan keeps its history in: the streams of modules the
    /// application no longer composes. Not a problem and never in <see cref="Errors"/>: their schemas and data stay on
    /// purpose until an operator drops them (<see cref="IMigrationRunner.DropStreamAsync"/>).
    /// </summary>
    public IReadOnlyList<MigrationHistoryLocation> Orphaned { get; init; } = [];

    /// <summary>Whether <see cref="Errors"/> is empty.</summary>
    public bool IsValid => Errors.Count == 0;
}
