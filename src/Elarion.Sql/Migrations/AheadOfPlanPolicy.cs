namespace Elarion.Migrations;

/// <summary>
/// What <see cref="IMigrationRunner.MigrateAsync"/> does with a stream whose history records a version above every
/// version the stream's plan knows: the database ran steps of a newer release of that module or of the application,
/// and the release now deployed is older. Rows below the newest known version that the plan no longer holds (steps
/// deleted, or squashed into a baseline script) never count.
/// </summary>
public enum AheadOfPlanPolicy {
    /// <summary>
    /// Refuse the downgrade: <see cref="IMigrationRunner.ValidateAsync"/> reports the stream and
    /// <see cref="IMigrationRunner.MigrateAsync"/> fails before any step runs. The default, because the older release's
    /// code does not know the schema the newer one left.
    /// </summary>
    Deny,

    /// <summary>
    /// Plan the stream as if the newer rows were not there. Meant for one deployment: when a module moves out of the
    /// application's stream into a stream of its own (ADR-0143), its old steps leave the application's stream, and if
    /// they were newer than every step that stays, the application's stream looks ahead until the application adds a
    /// step of its own.
    /// </summary>
    Ignore
}
