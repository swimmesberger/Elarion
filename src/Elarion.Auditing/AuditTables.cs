using Elarion.Sql;

namespace Elarion.Auditing.PostgreSql;

/// <summary>
/// The tables of an audit trail: those of the store a trail normally lives in, or those of the application's own store
/// where the host keeps a store per tenant (spec 0164, FR-002). They have names of their own there, because the database
/// commands that build a throwaway database run the steps of every stream on one database.
/// </summary>
internal sealed class AuditTables {
    public static readonly AuditTables Default = new(AuditLogRow.Table, AuditSealRow.Table);

    public static readonly AuditTables Own = new(SqlStatement.Verbatim("elarion_catalog_audit_log"),
        SqlStatement.Verbatim("elarion_catalog_audit_seals"));

    private AuditTables(SqlStatement log, SqlStatement seals) {
        Log = log;
        Seals = seals;
    }

    /// <summary>The records.</summary>
    public SqlStatement Log { get; }

    /// <summary>The chain of the seals, in a host that seals.</summary>
    public SqlStatement Seals { get; }

    /// <summary>Writes one record.</summary>
    public SqlStatement Insert(AuditLogRow row) {
        ArgumentNullException.ThrowIfNull(row);
        return new SqlStatement(
            $"""
             INSERT INTO {Log}
                 (id, occurred_at_utc, action, module, user_id, tenant_id, resource_type, resource_id, parent_resource_type,
                  parent_resource_id, outcome, error_kind, correlation_id, changes, details)
             VALUES ({row.Id}, {row.OccurredAtUtc}, {row.Action}, {row.Module}, {row.UserId}, {row.TenantId},
                     {row.ResourceType}, {row.ResourceId}, {row.ParentResourceType}, {row.ParentResourceId}, {row.Outcome},
                     {row.ErrorKind}, {row.CorrelationId}, {row.Changes}, {row.Details})
             """);
    }

    /// <summary>Appends one signed entry to the chain.</summary>
    public SqlStatement Append(AuditSealRow entry) {
        ArgumentNullException.ThrowIfNull(entry);
        return new SqlStatement(
            $"""
             INSERT INTO {Seals}
                 (seal_no, kind, sealed_at_utc, record_count, last_occurred_at_utc, records_digest, purged_through, key_id,
                  previous_signature, signature)
             VALUES ({entry.SealNo}, {entry.Kind}, {entry.SealedAtUtc}, {entry.RecordCount}, {entry.LastOccurredAtUtc},
                     {entry.RecordsDigest}, {entry.PurgedThrough}, {entry.KeyId}, {entry.PreviousSignature}, {entry.Signature})
             """);
    }
}
