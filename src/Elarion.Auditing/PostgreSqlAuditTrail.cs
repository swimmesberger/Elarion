using System.Data.Common;
using System.Text.Json;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Stores;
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
/// a write that fails leaves no success record, and a change the application adds to the scope while a context saves is
/// in the record. Then it inserts the row on the session. Inside the unit of work's transaction the row commits or rolls back with the
/// business writes, and the scope counts as recorded only once that transaction committed: the trail takes part in
/// the session for that (<see cref="AuditRecordPromotion"/>), so a commit-phase failure still reaches the detached
/// failure record. Without a transaction (a query, read auditing) the insert is durable at once.
/// </para>
/// <para>
/// <see cref="RecordDetachedAsync"/> is the denial and failure path: it inserts on a session of its own, opened from
/// the scope's database, so the record survives the caller's rollback.
/// </para>
/// <para>
/// Under a store per tenant, a call in no tenant is recorded in the application's own store (<see cref="AuditStores"/>). So is one
/// in a tenant whose store is refused, and the detail <c>tenant</c> says which.
/// </para>
/// </remarks>
internal sealed class PostgreSqlAuditTrail(
    AuditStores stores,
    ISqlSessionEnlistment enlistment,
    AuditScope scope,
    IScopeStore? scopeStore = null) : IAuditTrail {
    private const string TenantDetail = "tenant";

    private bool _promotionEnlisted;

    /// <inheritdoc />
    public async ValueTask<AuditRecordDurability> RecordAsync(
        Func<AuditRecord> buildRecord, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(buildRecord);

        // The handler's pending writes first: the common shape leaves them for the commit, which runs only after the
        // record was built — too late for change capture to contribute their diffs.
        await enlistment.FlushAsync(cancellationToken).ConfigureAwait(false);

        var (session, tables) = stores.Current();
        await session.ExecuteAsync(tables.Insert(ToRow(buildRecord(), tables)), cancellationToken).ConfigureAwait(false);
        if (session.CurrentTransaction is null) return AuditRecordDurability.Durable;

        // Durable only once the transaction commits; the participant promotes the scope's pending mark then.
        if (!_promotionEnlisted) {
            // In no tenant under a store per tenant the transaction is one the handler began on the catalog session itself.
            (session as ISqlSessionEnlistment ?? enlistment).Enlist(new AuditRecordPromotion(scope));
            _promotionEnlisted = true;
        }

        return AuditRecordDurability.EnlistedInTransaction;
    }

    /// <inheritdoc />
    public async ValueTask RecordDetachedAsync(AuditRecord record, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(record);

        var (detached, tables) = await stores.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (detached.ConfigureAwait(false))
            await detached.ExecuteAsync(tables.Insert(ToRow(record, tables)), cancellationToken).ConfigureAwait(false);
    }

    private AuditLogRow ToRow(AuditRecord record, AuditTables tables) {
        var details = DetailsOf(record, tables);
        return new AuditLogRow {
            Id = record.Id,
            OccurredAtUtc = record.OccurredAt,
            Action = record.Action,
            Module = record.Module,
            UserId = record.UserId,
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
            Details = details.Count > 0
                ? JsonSerializer.Serialize(
                    details as Dictionary<string, string> ?? new Dictionary<string, string>(details),
                    AuditingJsonContext.Default.DictionaryStringString)
                : null
        };
    }

    // In a tenant's store the store says whose record it is. In the application's own nothing else would.
    private IReadOnlyDictionary<string, string> DetailsOf(AuditRecord record, AuditTables tables) {
        if (!ReferenceEquals(tables, AuditTables.Own) || scopeStore?.Current.Key is not { } tenant
            || record.Details.ContainsKey(TenantDetail))
            return record.Details;

        return new Dictionary<string, string>(record.Details, StringComparer.Ordinal) { [TenantDetail] = tenant };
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
