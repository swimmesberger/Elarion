using Elarion.Sql;

namespace Elarion.Messaging.Outbox;

/// <summary>
/// The outbox's storage, written once against the scope's <see cref="ISqlSession"/> (ADR-0145), so it works the same in
/// a host with EF Core contexts on the session and in a host without EF Core. PostgreSQL: the claim takes its rows
/// with <c>FOR UPDATE SKIP LOCKED</c>, so workers on several nodes never wait on each other.
/// </summary>
/// <remarks>
/// <para>
/// The append joins the unit of work's transaction, the claim and the finalizers are one autonomous statement each,
/// and no statement holds a lock across the delivery itself: a worker claims a batch by stamping its lease token and a
/// lease deadline, delivers with no database resources held, then finalizes each group with an update guarded on its
/// token (ADR-0073). A crashed worker's stamps lapse at the deadline and the groups become claimable again; its late
/// finalize matches no row.
/// </para>
/// <para>
/// Eligibility: not processed, under <see cref="OutboxOptions.MaxDeliveryAttempts"/>, the target role held (or no
/// target), and the lease free (never stamped, expired, or a retry backoff that has elapsed). Queue order is
/// <see cref="OutboxMessage.OccurredOnUtc"/>, then the id: the order of <c>ix_elarion_outbox_messages_due</c>, the
/// partial index over the pending rows, so a claim reads them in order and stops after its batch instead of sorting
/// the backlog. The role is a filter on that scan, not a column of the index: one claim takes the unbound rows and
/// those of every held role.
/// </para>
/// </remarks>
internal sealed partial class OutboxStore(ISqlSession session, OutboxOptions options, TimeProvider timeProvider)
    : IOutboxStore {
    private const int PurgeBatchSize = 1_000;

    // RETURNING names every column through the updated table's alias: the claim CTE also has an "id".
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Elarion.Sql", "ELSQL042",
        Justification = "The text is the generated column list, each name prefixed with the table's alias.")]
    private static readonly SqlStatement ClaimedColumns = SqlStatement.Verbatim(
        string.Join(", ", OutboxMessageSqlMapper.Columns.All.Split(", ").Select(static column => "m." + column)));

    /// <inheritdoc />
    public async ValueTask AppendAsync(OutboxMessage message, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(message);
        await session.InsertAsync(message, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<OutboxMessage>> ClaimPendingAsync(
        Guid lockId,
        DateTimeOffset leaseUntil,
        int batchSize,
        IReadOnlyCollection<string> heldRoles,
        CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(heldRoles);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        var now = timeProvider.GetUtcNow();
        var maxAttempts = options.MaxDeliveryAttempts;
        var roleFilter = heldRoles.Count == 0
            ? SqlStatement.Verbatim("target_role IS NULL")
            : new SqlStatement($"(target_role IS NULL OR target_role = ANY({SqlArray.Of(heldRoles)}))");

        // The CTE is materialized so the locking select runs once; SKIP LOCKED lets a concurrent claim take the next
        // rows instead of waiting, and the stamp makes them ineligible once this statement commits.
        var claimed = await session.QueryAsync<OutboxMessage>(
                $"""
                 WITH claimable AS MATERIALIZED (
                     SELECT id FROM {OutboxMessage.Table}
                     WHERE processed_on_utc IS NULL
                       AND attempts < {maxAttempts}
                       AND {roleFilter}
                       AND (locked_until_utc IS NULL OR locked_until_utc < {now})
                     ORDER BY occurred_on_utc, id
                     LIMIT {batchSize}
                     FOR UPDATE SKIP LOCKED)
                 UPDATE {OutboxMessage.Table} AS m
                 SET lock_id = {lockId}, locked_until_utc = {leaseUntil}
                 FROM claimable
                 WHERE m.id = claimable.id
                 RETURNING {ClaimedColumns}
                 """,
                ct)
            .ConfigureAwait(false);

        // RETURNING keeps no order; deliver in queue order.
        claimed.Sort(static (left, right) => left.OccurredOnUtc != right.OccurredOnUtc
            ? left.OccurredOnUtc.CompareTo(right.OccurredOnUtc)
            : left.Id.CompareTo(right.Id));
        return claimed;
    }

    /// <inheritdoc />
    public async ValueTask<bool> ReleaseClaimAsync(Guid groupId, Guid lockId, CancellationToken ct) =>
        await ReleaseAsync(session, groupId, lockId, ct).ConfigureAwait(false) > 0;

    /// <inheritdoc />
    public async ValueTask<bool> MarkProcessedAsync(
        Guid groupId,
        Guid lockId,
        DateTimeOffset processedOnUtc,
        CancellationToken ct) =>
        await SetProcessedAsync(session, groupId, lockId, processedOnUtc, ct).ConfigureAwait(false) > 0;

    /// <inheritdoc />
    public async ValueTask<bool> MarkFailedAsync(
        Guid groupId,
        Guid lockId,
        string error,
        DateTimeOffset retryVisibleAfterUtc,
        CancellationToken ct) =>
        await SetFailedAsync(session, groupId, lockId, error, retryVisibleAfterUtc, ct).ConfigureAwait(false) > 0;

    /// <inheritdoc />
    public async ValueTask<bool> MarkPermanentlyFailedAsync(
        Guid groupId,
        Guid lockId,
        string error,
        CancellationToken ct) =>
        await SetPermanentlyFailedAsync(session, groupId, lockId, options.MaxDeliveryAttempts, error, ct)
            .ConfigureAwait(false) > 0;

    /// <inheritdoc />
    public async ValueTask<int> PurgeProcessedAsync(DateTimeOffset olderThanUtc, CancellationToken ct) {
        var purged = 0;
        while (true) {
            // Bounded batches keep each delete short, so the purge never holds many row locks at once.
            var deleted = await DeleteProcessedAsync(session, olderThanUtc, PurgeBatchSize, ct).ConfigureAwait(false);
            purged += deleted;
            if (deleted < PurgeBatchSize) return purged;
        }
    }

    [SqlQuery("""
        UPDATE elarion_outbox_messages SET lock_id = NULL, locked_until_utc = NULL
        WHERE id = @groupId AND lock_id = @lockId
        """)]
    private static partial Task<int> ReleaseAsync(
        ISqlStatementSession db, Guid groupId, Guid lockId, CancellationToken ct);

    [SqlQuery("""
        UPDATE elarion_outbox_messages
        SET processed_on_utc = @processedOnUtc, error = NULL, lock_id = NULL, locked_until_utc = NULL
        WHERE id = @groupId AND lock_id = @lockId
        """)]
    private static partial Task<int> SetProcessedAsync(
        ISqlStatementSession db, Guid groupId, Guid lockId, DateTimeOffset processedOnUtc, CancellationToken ct);

    [SqlQuery("""
        UPDATE elarion_outbox_messages
        SET attempts = attempts + 1, error = @error, lock_id = NULL, locked_until_utc = @retryVisibleAfterUtc
        WHERE id = @groupId AND lock_id = @lockId
        """)]
    private static partial Task<int> SetFailedAsync(
        ISqlStatementSession db, Guid groupId, Guid lockId, string error, DateTimeOffset retryVisibleAfterUtc,
        CancellationToken ct);

    [SqlQuery("""
        UPDATE elarion_outbox_messages
        SET attempts = @maxAttempts, error = @error, lock_id = NULL, locked_until_utc = NULL
        WHERE id = @groupId AND lock_id = @lockId
        """)]
    private static partial Task<int> SetPermanentlyFailedAsync(
        ISqlStatementSession db, Guid groupId, Guid lockId, int maxAttempts, string error, CancellationToken ct);

    [SqlQuery("""
        DELETE FROM elarion_outbox_messages WHERE id IN (
            SELECT id FROM elarion_outbox_messages
            WHERE processed_on_utc IS NOT NULL AND processed_on_utc < @olderThanUtc
            ORDER BY processed_on_utc, id
            LIMIT @batchSize)
        """)]
    private static partial Task<int> DeleteProcessedAsync(
        ISqlStatementSession db, DateTimeOffset olderThanUtc, int batchSize, CancellationToken ct);
}
