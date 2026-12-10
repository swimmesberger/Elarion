namespace Elarion.Messaging.Outbox;

/// <summary>
/// Storage seam for the outbox, on the scope's SQL session (ADR-0145).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="AppendAsync"/> runs on the request scope's <c>ISqlSession</c>, the unit of work (ADR-0142), so the
/// outbox row commits and rolls back with the business data, whether the handler wrote that data through the session
/// or through an EF Core context enlisted in it. The claim and finalize operations run on the delivery worker's own
/// scope, outside any transaction, one short statement each.
/// </para>
/// <para>
/// The seam keeps the bus, dispatcher, and delivery loop unit-testable without a database.
/// </para>
/// </remarks>
internal interface IOutboxStore {
    /// <summary>
    /// Inserts <paramref name="message"/> on the scope's session, in its open transaction when there is one: the row is
    /// committed with the unit of work and discarded if it rolls back. Without a transaction the row is written at once.
    /// </summary>
    ValueTask AppendAsync(OutboxMessage message, CancellationToken ct);

    /// <summary>
    /// Atomically claims up to <paramref name="batchSize"/> eligible pending target groups.
    /// A role-bound group is eligible only when its target is present in <paramref name="heldRoles"/>.
    /// </summary>
    ValueTask<IReadOnlyList<OutboxMessage>> ClaimPendingAsync(
        Guid lockId,
        DateTimeOffset leaseUntil,
        int batchSize,
        IReadOnlyCollection<string> heldRoles,
        CancellationToken ct);

    /// <summary>
    /// Releases a still-owned claim without recording an attempt or applying retry backoff.
    /// Used when this process loses a delivery's target role after claiming it but before dispatch.
    /// </summary>
    /// <returns><see langword="true"/> when the claim was released; otherwise the lease was already lost.</returns>
    ValueTask<bool> ReleaseClaimAsync(Guid groupId, Guid lockId, CancellationToken ct);

    /// <summary>
    /// Marks the target group complete and clears its lease while <paramref name="lockId"/> still owns it.
    /// </summary>
    /// <remarks>
    /// The update is guarded on the caller's lease token so a worker whose lease expired and was reclaimed by another
    /// worker cannot overwrite the new owner's active lease. Returns <see langword="false"/> when no row matched
    /// (the lease was lost), so the caller can log and skip rather than assuming success.
    /// </remarks>
    /// <returns><see langword="true"/> when the row was updated; <see langword="false"/> when the lease was lost.</returns>
    ValueTask<bool> MarkProcessedAsync(Guid groupId, Guid lockId, DateTimeOffset processedOnUtc, CancellationToken ct);

    /// <summary>
    /// Records a failed attempt, stores <paramref name="error"/>, and releases the lease so the delivery
    /// becomes claimable again only after <paramref name="retryVisibleAfterUtc"/> (the backoff visibility timeout),
    /// but only while <paramref name="lockId"/> still owns the lease.
    /// </summary>
    /// <returns><see langword="true"/> when the row was updated; <see langword="false"/> when the lease was lost.</returns>
    ValueTask<bool> MarkFailedAsync(
        Guid groupId,
        Guid lockId,
        string error,
        DateTimeOffset retryVisibleAfterUtc,
        CancellationToken ct);

    /// <summary>
    /// Parks the target group as permanently failed — it is never claimed again but kept for inspection — storing
    /// <paramref name="error"/>, but only while <paramref name="lockId"/> still owns the lease.
    /// </summary>
    /// <remarks>
    /// Used for a failure that can never succeed on retry (an unresolvable event type or a payload that deserializes
    /// to <see langword="null"/>), so retrying would only spin. The delivery stays pending-but-unclaimable.
    /// </remarks>
    /// <returns><see langword="true"/> when the row was updated; <see langword="false"/> when the lease was lost.</returns>
    ValueTask<bool> MarkPermanentlyFailedAsync(Guid groupId, Guid lockId, string error, CancellationToken ct);

    /// <summary>
    /// Permanently deletes delivery groups completed before <paramref name="olderThanUtc"/>, using bounded batches.
    /// </summary>
    ValueTask<int> PurgeProcessedAsync(DateTimeOffset olderThanUtc, CancellationToken ct);
}
