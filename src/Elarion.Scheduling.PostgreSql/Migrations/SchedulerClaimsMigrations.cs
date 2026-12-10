using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.Scheduling.PostgreSql.Migrations;

/// <summary>
/// The scheduler claims' migration stream (ADR-0143, ADR-0145): the steps that create and change the claims table,
/// with a version sequence and a history of their own, <c>elarion_scheduler_schema_history</c>, where the connection
/// points. The table sits beside it, in the application's schema.
/// </summary>
internal static class SchedulerClaimsMigrations {
    /// <summary>The stream, registered once by <c>AddElarionPostgreSqlSchedulerClaims</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Scheduling",
        HistoryTableName = "elarion_scheduler_schema_history",
        // Not a tenant's: on a store per tenant it is in the catalog (ADR-0160).
        Store = MigrationStore.Catalog,
        Scopes = [new MigrationStreamScope(typeof(SchedulerClaimsMigrations).Assembly, typeof(SchedulerClaimsMigrations).Namespace)]
    };
}

/// <summary>
/// Version 1 of the scheduler stream: creates <c>elarion_scheduler_claims</c> and its purge index, each only when it is
/// missing. A database whose EF Core model held the table (<c>UseElarionSchedulerClaims</c>,
/// <c>[GenerateElarionSchedulerClaims]</c> before ADR-0145) keeps it and every claim in it: the columns and index names
/// are the ones that mapping produced with its defaults.
/// </summary>
internal sealed class SchedulerClaimsTableMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the scheduler claims table";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The Elarion scheduler claims store");
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE IF NOT EXISTS elarion_scheduler_claims (
                job_name character varying(256) NOT NULL,
                occurrence_utc timestamp with time zone NOT NULL,
                claimed_at_utc timestamp with time zone NOT NULL,
                CONSTRAINT pk_elarion_scheduler_claims PRIMARY KEY (job_name, occurrence_utc)
            );
            CREATE INDEX IF NOT EXISTS ix_elarion_scheduler_claims_purge
                ON elarion_scheduler_claims (occurrence_utc);
            """,
            cancellationToken);
    }
}
