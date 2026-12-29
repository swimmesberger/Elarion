using Elarion.Auditing.PostgreSql.Migrations;
using Elarion.Migrations;
using Elarion.Sql.Stores;

namespace Elarion.Auditing.PostgreSql.Sealing;

/// <summary>
/// The migration stream of the sealing (ADR-0229), registered only by a host that seals its audit trail: a host that
/// does not keeps the audit-log table as it was, without the column and the index the sealing needs. It runs after the
/// audit trail's own stream, whose table it changes, and keeps a history of its own,
/// <c>elarion_audit_seal_schema_history</c>.
/// </summary>
internal static class AuditSealMigrations {
    /// <summary>The stream, registered once by <c>AddElarionAuditSealing</c>.</summary>
    public static readonly MigrationStream Stream = new() {
        Name = "Elarion.Auditing.Sealing",
        HistoryTableName = "elarion_audit_seal_schema_history",
        DependsOn = [AuditMigrations.Stream.Name],
        Scopes = [new MigrationStreamScope(typeof(AuditSealMigrations).Assembly, typeof(AuditSealMigrations).Namespace)]
    };

    /// <summary>What sealing adds to the trail <paramref name="log"/>, with the chain <paramref name="seals"/>.</summary>
    public static string Tables(string log, string seals) {
        return $"""
                ALTER TABLE {log} ADD COLUMN IF NOT EXISTS seal_no bigint;
                CREATE INDEX IF NOT EXISTS ix_{log}_unsealed
                    ON {log} (id) WHERE seal_no IS NULL;
                CREATE INDEX IF NOT EXISTS ix_{log}_seal
                    ON {log} (seal_no) WHERE seal_no IS NOT NULL;
                CREATE TABLE IF NOT EXISTS {seals} (
                    seal_no bigint NOT NULL,
                    kind character varying(8) NOT NULL,
                    sealed_at_utc timestamp with time zone NOT NULL,
                    record_count bigint NOT NULL,
                    last_occurred_at_utc timestamp with time zone,
                    records_digest bytea,
                    purged_through bigint,
                    key_id character varying(128) NOT NULL,
                    previous_signature bytea,
                    signature bytea NOT NULL,
                    CONSTRAINT pk_{seals} PRIMARY KEY (seal_no)
                );
                """;
    }
}

/// <summary>
/// Version 1 of the sealing stream: the number of its seal on each audit record, the index the sealer finds the
/// records without one through, the index verification and retention find a seal's records through, and the chain
/// <c>elarion_audit_seals</c>.
/// </summary>
internal sealed class AuditSealTableMigration : ICodeMigration {
    /// <inheritdoc />
    public string Version => "1";

    /// <inheritdoc />
    public string Description => "Create the audit seal chain";

    /// <inheritdoc />
    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        StoreDatabase.ThrowUnlessPostgreSql(context.Connection, "The sealing of the Elarion audit trail",
            "its statements are written for PostgreSQL");
        return context.ExecuteSqlAsync(
            AuditSealMigrations.Tables("elarion_audit_log", "elarion_audit_seals"), cancellationToken);
    }
}
