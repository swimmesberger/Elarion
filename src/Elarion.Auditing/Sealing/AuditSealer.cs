using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Coordination;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Auditing.PostgreSql;

/// <summary>
/// Seals the audit trail of one database (ADR-0229). A seal takes the records no seal covers yet, in one transaction:
/// it writes its number onto them, digests them, and appends a signed entry that carries the signature of the entry
/// before it. Retention on a sealed trail goes through here too: it removes the records of whole seals and appends a
/// signed entry that says so, so a purge is told apart from a removal nobody recorded.
/// </summary>
/// <remarks>
/// One transaction at a time appends to the chain: each takes the advisory lock
/// <see cref="AdvisoryLockKey.Scopes.AuditSeal"/> of its database, so ten nodes seal as one. A record that commits
/// while a seal is made is not in it and is in the next: membership is the number on the record, never a range of
/// times or ids, so a transaction that commits late changes no seal.
/// </remarks>
internal sealed class AuditSealer(
    IAuditSealSigner signer,
    AuditSealOptions options,
    TimeProvider timeProvider,
    ILogger<AuditSealer> logger) {
    private static readonly string LockText =
        AdvisoryLockKey.FrameworkText(AdvisoryLockKey.Scopes.AuditSeal, "chain");

    /// <summary>
    /// Seals every record of the scope's database that no seal covers, <see cref="AuditSealOptions.BatchSize"/> per
    /// seal, and answers how many it sealed. Answers zero at once when another node is sealing.
    /// </summary>
    public async Task<int> SealAsync(IServiceScopeFactory scopes, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(scopes);
        var batchSize = Math.Max(1, options.BatchSize);
        var total = 0;

        await using var scope = scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ISqlDatabase>();
        var tables = scope.ServiceProvider.GetRequiredService<AuditStores>().Current().Tables;
        // Most looks find nothing, and then this one statement is all: no transaction, no lock and no read of the chain. A record
        // that commits right after it waits for the next look, as one that commits during a seal does.
        await using (var session = await database.OpenSessionAsync(cancellationToken).ConfigureAwait(false))
            if (!await session
                    .QueryValueAsync<bool>($"SELECT EXISTS (SELECT 1 FROM {tables.Log} WHERE seal_no IS NULL)", cancellationToken)
                    .ConfigureAwait(false))
                return 0;

        while (true) {
            cancellationToken.ThrowIfCancellationRequested();
            await using var transaction = await database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (!await transaction
                    .QueryValueAsync<bool>(
                        $"SELECT pg_try_advisory_xact_lock(hashtextextended({LockText}, 0))", cancellationToken)
                    .ConfigureAwait(false))
                return total;

            var head = await HeadAsync(transaction, tables, cancellationToken).ConfigureAwait(false);
            var number = (head?.SealNo ?? 0) + 1;
            var records = await transaction.QueryAsync<AuditLogRow>(
                    $"""
                     UPDATE {tables.Log} AS log SET seal_no = {number}
                     WHERE log.id IN (
                         SELECT id FROM {tables.Log} WHERE seal_no IS NULL ORDER BY id LIMIT {batchSize})
                     RETURNING log.id, log.occurred_at_utc, log.action, log.module, log.user_id, log.tenant_id,
                               log.resource_type, log.resource_id, log.parent_resource_type, log.parent_resource_id, log.outcome,
                               log.error_kind, log.correlation_id, log.changes, log.details
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
            if (records.Count == 0) return total;

            AuditSealContent.SortById(records);
            var entry = await SignAsync(new AuditSealRow {
                SealNo = number,
                Kind = AuditSealRow.SealKind,
                SealedAtUtc = AuditSealContent.AsStored(timeProvider.GetUtcNow()),
                RecordCount = records.Count,
                LastOccurredAtUtc = records.Max(static record => record.OccurredAtUtc),
                RecordsDigest = AuditSealContent.Digest(records, AuditSealContent.Current),
                KeyId = signer.KeyId,
                PreviousSignature = head?.Signature,
                Signature = []
            }, cancellationToken).ConfigureAwait(false);
            await transaction.ExecuteAsync(tables.Append(entry), cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            total += records.Count;
            // The line is the head outside the database: a trail whose newest seal is older than one logged here
            // has lost its end.
            logger.LogInformation(
                "Audit seal {SealNo} covers {Count} record(s); signature {Signature}, key {KeyId}.",
                entry.SealNo, records.Count, Convert.ToHexStringLower(entry.Signature), entry.KeyId);
            if (records.Count < batchSize) return total;
        }
    }

    /// <summary>
    /// Removes the records of every seal whose newest record is older than <paramref name="cutoff"/>, oldest seal
    /// first and none after one that must stay, and appends the entry that says so. A record no seal covers stays
    /// until it is sealed. Answers how many records it removed.
    /// </summary>
    public async Task<int> PurgeAsync(IServiceScopeFactory scopes, DateTimeOffset cutoff, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(scopes);

        await using var scope = scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ISqlDatabase>();
        var tables = scope.ServiceProvider.GetRequiredService<AuditStores>().Current().Tables;
        await using var transaction = await database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await transaction
            .ExecuteAsync($"SELECT pg_advisory_xact_lock(hashtextextended({LockText}, 0))", cancellationToken)
            .ConfigureAwait(false);

        var floor = await PurgedThroughAsync(transaction, tables, cancellationToken).ConfigureAwait(false);
        // The first seal that must stay ends the purge: seals are removed from the oldest on, never around one.
        var through = await transaction.QueryValueAsync<long?>(
                $"""
                 SELECT max(seal_no) FROM {tables.Seals}
                 WHERE kind = {AuditSealRow.SealKind} AND seal_no > {floor}
                   AND seal_no < COALESCE(
                       (SELECT min(seal_no) FROM {tables.Seals}
                        WHERE kind = {AuditSealRow.SealKind} AND seal_no > {floor}
                          AND last_occurred_at_utc >= {cutoff}),
                       9223372036854775807)
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (through is not { } last) return 0;

        var removed = await transaction
            .ExecuteAsync($"DELETE FROM {tables.Log} WHERE seal_no <= {last}", cancellationToken)
            .ConfigureAwait(false);
        var head = await HeadAsync(transaction, tables, cancellationToken).ConfigureAwait(false);
        var entry = await SignAsync(new AuditSealRow {
            SealNo = head!.SealNo + 1,
            Kind = AuditSealRow.PurgeKind,
            SealedAtUtc = AuditSealContent.AsStored(timeProvider.GetUtcNow()),
            RecordCount = removed,
            PurgedThrough = last,
            KeyId = signer.KeyId,
            PreviousSignature = head.Signature,
            Signature = []
        }, cancellationToken).ConfigureAwait(false);
        await transaction.ExecuteAsync(tables.Append(entry), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        logger.LogInformation(
            "Audit-log retention purge deleted {Count} expired record(s) of the seals up to {SealNo}; entry {EntryNo}, "
            + "signature {Signature}.",
            removed, last, entry.SealNo, Convert.ToHexStringLower(entry.Signature));
        return removed;
    }

    /// <summary>The newest entry of the chain; <see langword="null"/> before the first seal.</summary>
    internal static Task<AuditSealRow?> HeadAsync(ISqlStatementSession session, AuditTables tables,
        CancellationToken cancellationToken) {
        return session.QueryFirstOrDefaultAsync<AuditSealRow>(
            $"SELECT * FROM {tables.Seals} ORDER BY seal_no DESC LIMIT 1", cancellationToken);
    }

    /// <summary>The number up to which retention removed the seals' records; zero when it never ran.</summary>
    internal static Task<long> PurgedThroughAsync(ISqlStatementSession session, AuditTables tables,
        CancellationToken cancellationToken) {
        return session.QueryValueAsync<long>(
            $"SELECT COALESCE(max(purged_through), 0) FROM {tables.Seals} WHERE kind = {AuditSealRow.PurgeKind}",
            cancellationToken);
    }

    private async ValueTask<AuditSealRow> SignAsync(AuditSealRow entry, CancellationToken cancellationToken) {
        var signature = await signer
            .SignAsync(AuditSealContent.Signed(entry, AuditSealContent.Current), cancellationToken).ConfigureAwait(false);
        return entry with { Signature = signature };
    }
}
