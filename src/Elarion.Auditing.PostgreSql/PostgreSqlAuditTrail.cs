using System.Data.Common;
using System.Text.Json;
using Elarion.Abstractions.Auditing;
using Elarion.Sql;

namespace Elarion.Auditing.PostgreSql;

/// <summary>
/// The durable <see cref="IAuditTrail"/> (ADR-0045), written once against the scope's <see cref="ISqlSession"/>
/// (ADR-0145): one <see cref="AuditLogRow"/> per audited invocation, the same in a host with EF Core contexts enlisted
/// in the session and in a host without EF Core.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="RecordAsync"/> is the success path. It first asks the session's participants to write what they hold
/// back (<see cref="ISqlSessionEnlistment.FlushAsync"/>): an EF Core context saves the handler's pending changes, so
/// the change capture for <c>[Audited]</c> entities contributes their diffs before the record is built. Then it
/// inserts the row on the session. Inside the unit of work's transaction the row commits or rolls back with the
/// business writes, and the scope counts as recorded only once that transaction committed: the trail takes part in
/// the session for that (<see cref="AuditRecordPromotion"/>), so a commit-phase failure still reaches the detached
/// failure record. Without a transaction (a query, read auditing) the insert is durable at once.
/// </para>
/// <para>
/// <see cref="RecordDetachedAsync"/> is the denial and failure path: it inserts on a session of its own, opened from
/// the scope's database, so the record survives the caller's rollback.
/// </para>
/// </remarks>
internal sealed class PostgreSqlAuditTrail(
    ISqlSession session,
    ISqlSessionEnlistment enlistment,
    ISqlDatabase database,
    AuditScope scope) : IAuditTrail {
    private bool _promotionEnlisted;

    /// <inheritdoc />
    public async ValueTask<AuditRecordDurability> RecordAsync(
        Func<AuditRecord> buildRecord, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(buildRecord);

        // The handler's pending writes first: the common shape leaves them for the commit, which runs only after the
        // record was built — too late for change capture to contribute their diffs.
        await enlistment.FlushAsync(cancellationToken).ConfigureAwait(false);

        await InsertAsync(session, ToRow(buildRecord()), cancellationToken).ConfigureAwait(false);
        if (session.CurrentTransaction is null) return AuditRecordDurability.Durable;

        // Durable only once the transaction commits; the participant promotes the scope's pending mark then.
        if (!_promotionEnlisted) {
            enlistment.Enlist(new AuditRecordPromotion(scope));
            _promotionEnlisted = true;
        }

        return AuditRecordDurability.EnlistedInTransaction;
    }

    /// <inheritdoc />
    public async ValueTask RecordDetachedAsync(AuditRecord record, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(record);

        await using var detached = await database.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        await InsertAsync(detached, ToRow(record), cancellationToken).ConfigureAwait(false);
    }

    private static async Task InsertAsync(ISqlSession target, AuditLogRow row, CancellationToken cancellationToken) {
        await target.ExecuteAsync(
                $"""
                 INSERT INTO {AuditLogRow.Table}
                     (id, occurred_at_utc, action, module, user_id, tenant_id, resource_type, resource_id, parent_resource_type,
                      parent_resource_id, outcome, error_kind, correlation_id, changes, details)
                 VALUES ({row.Id}, {row.OccurredAtUtc}, {row.Action}, {row.Module}, {row.UserId}, {row.TenantId}, {row.ResourceType},
                         {row.ResourceId}, {row.ParentResourceType}, {row.ParentResourceId}, {row.Outcome},
                         {row.ErrorKind}, {row.CorrelationId}, {row.Changes}, {row.Details})
                 """,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static AuditLogRow ToRow(AuditRecord record) {
        return new AuditLogRow {
            Id = record.Id,
            OccurredAtUtc = record.OccurredAt,
            Action = record.Action,
            Module = record.Module,
            UserId = record.UserId,
            TenantId = record.TenantId,
            ResourceType = record.ResourceType,
            ResourceId = record.ResourceId,
            ParentResourceType = record.ParentResourceType,
            ParentResourceId = record.ParentResourceId,
            Outcome = record.Outcome.ToString(),
            ErrorKind = record.ErrorKind,
            CorrelationId = record.CorrelationId,
            Changes = record.Changes.Count > 0
                ? JsonSerializer.Serialize(
                    record.Changes as AuditChange[] ?? [.. record.Changes],
                    AuditingJsonContext.Default.AuditChangeArray)
                : null,
            Details = record.Details.Count > 0
                ? JsonSerializer.Serialize(
                    record.Details as Dictionary<string, string> ?? new Dictionary<string, string>(record.Details),
                    AuditingJsonContext.Default.DictionaryStringString)
                : null
        };
    }
}

/// <summary>
/// Promotes the invocation's pending success record to recorded once the session's transaction committed — the
/// moment the row became durable (ADR-0045). A rollback, or a commit that failed, leaves the mark unpromoted, so the
/// outer audit decorator writes the detached failure record instead.
/// </summary>
internal sealed class AuditRecordPromotion(AuditScope scope) : ISqlSessionParticipant {
    /// <inheritdoc />
    public void Join(DbTransaction transaction) {
    }

    /// <inheritdoc />
    public ValueTask FlushAsync(CancellationToken cancellationToken) {
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask LeaveAsync(bool committed, CancellationToken cancellationToken) {
        if (committed && scope.RecordPending) scope.MarkRecorded();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask SavepointAsync(SqlSavepointAction action, string name, CancellationToken cancellationToken) {
        return ValueTask.CompletedTask;
    }
}
