namespace Elarion.Migrations;

/// <summary>
/// Plans the streams of one operation on its session. EF Core's own history is read at most once, and only for a stream
/// whose history is empty and whose baseline script names EF Core migrations (ADR-0330): a database that has a history costs
/// no statement.
/// </summary>
internal sealed class StreamPlanner(IMigrationSession session, MigrationCatalog catalog) {
    private EntityFrameworkHistory? _entityFramework;

    /// <summary>The plan of <paramref name="stream"/>, which the session has entered and is in again afterwards.</summary>
    public async Task<MigrationPlan> PlanAsync(PlannedStream stream, IReadOnlyList<AppliedMigrationRow> rows,
        CancellationToken cancellationToken) {
        if (rows.Count > 0 || MigrationPlanner.FindAdoptable(stream.Steps) is not { } baseline)
            return MigrationPlanner.Build(stream.Steps, rows);

        var entityFramework = _entityFramework ??= await ReadAsync(stream, cancellationToken);
        return entityFramework.Applied.Count == 0
            ? MigrationPlanner.Build(stream.Steps, rows)
            : MigrationPlanner.BuildOnEntityFramework(stream.Steps, baseline, entityFramework);
    }

    private async Task<EntityFrameworkHistory> ReadAsync(PlannedStream stream, CancellationToken cancellationToken) {
        // The table is the application's, and the role of a module's stream may not read it (ADR-0172).
        await session.EnterStreamAsync(null, cancellationToken);
        var applied = await session.FindEntityFrameworkMigrationsAsync(cancellationToken);
        await session.EnterStreamAsync(stream.Definition.Name, cancellationToken);
        return new EntityFrameworkHistory(applied.ToHashSet(StringComparer.Ordinal),
            catalog.Streams
                .SelectMany(s => s.Steps.Baselines.SelectMany(MigrationPlanner.EntityFrameworkMigrationsOf)
                    .Concat(s.Steps.Versioned.Select(p => p.Step.Name)))
                .ToHashSet(StringComparer.Ordinal));
    }
}
