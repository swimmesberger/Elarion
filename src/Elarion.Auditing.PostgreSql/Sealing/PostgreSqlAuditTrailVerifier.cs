using System.Security.Cryptography;
using Elarion.Abstractions.Auditing;
using Elarion.Sql;

namespace Elarion.Auditing.PostgreSql;

/// <summary>
/// Verifies the sealed audit trail of the scope's store (ADR-0229): the chain from its first entry, each entry's
/// signature and its link to the one before, and for every seal that retention has not purged, that the records
/// carrying its number are the ones it digested.
/// </summary>
internal sealed class PostgreSqlAuditTrailVerifier(AuditStores stores, IAuditSealSigner signer) : IAuditTrailVerifier {
    private const int PageSize = 256;

    /// <inheritdoc />
    public async ValueTask<AuditTrailVerification> VerifyAsync(CancellationToken cancellationToken = default) {
        var (session, tables) = stores.Current();
        var purgedThrough = await AuditSealer.PurgedThroughAsync(session, tables, cancellationToken).ConfigureAwait(false);
        var unsealed = await session
            .QueryValueAsync<long>($"SELECT count(*) FROM {tables.Log} WHERE seal_no IS NULL", cancellationToken)
            .ConfigureAwait(false);

        long seals = 0, sealedRecords = 0, tenantNotCovered = 0, expected = 1;
        byte[]? previousSignature = null;
        AuditSealRow? head = null;

        AuditTrailVerification Broken(long? seal, string finding) {
            return new AuditTrailVerification {
                Intact = false, Finding = finding, BrokenSeal = seal, Seals = seals, SealedRecords = sealedRecords,
                UnsealedRecords = unsealed, TenantNotCovered = tenantNotCovered, Head = HeadOf(head)
            };
        }

        while (true) {
            var after = expected - 1;
            var page = await session.QueryAsync<AuditSealRow>(
                    $"SELECT * FROM {tables.Seals} WHERE seal_no > {after} ORDER BY seal_no LIMIT {PageSize}",
                    cancellationToken)
                .ConfigureAwait(false);

            foreach (var entry in page) {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.SealNo != expected)
                    return Broken(expected, $"Seal {expected} is missing: the next one in the trail is {entry.SealNo}.");

                if (!SameBytes(entry.PreviousSignature, previousSignature))
                    return Broken(entry.SealNo,
                        $"Seal {entry.SealNo} does not follow the seal before it: the chain was cut or rewritten.");

                if (await LayoutOfAsync(signer, entry, cancellationToken).ConfigureAwait(false) is not { } layout)
                    return Broken(entry.SealNo,
                        $"The signature of seal {entry.SealNo} does not verify with the key '{entry.KeyId}': the seal "
                        + "was changed, or the key is not configured.");

                if (entry.Kind == AuditSealRow.SealKind && entry.SealNo > purgedThrough) {
                    var (records, finding) = await RecordsOfAsync(session, tables, entry, layout, cancellationToken)
                        .ConfigureAwait(false);
                    if (finding is not null) return Broken(entry.SealNo, finding);

                    sealedRecords += records.Count;
                    if (layout == AuditSealLayout.V1)
                        tenantNotCovered += records.Count(static record => record.TenantId is not null);
                }
                else if (entry.Kind == AuditSealRow.PurgeKind
                         && (entry.PurgedThrough is not { } through || through >= entry.SealNo)) {
                    return Broken(entry.SealNo, $"Entry {entry.SealNo} records a purge of seals that did not exist yet.");
                }
                else if (entry.Kind is not (AuditSealRow.SealKind or AuditSealRow.PurgeKind)) {
                    return Broken(entry.SealNo, $"Entry {entry.SealNo} is of the unknown kind '{entry.Kind}'.");
                }

                seals++;
                expected++;
                previousSignature = entry.Signature;
                head = entry;
            }

            if (page.Count < PageSize) break;
        }

        // What carries the number of no seal that still has records: a seal past the head, or one retention purged.
        var last = expected - 1;
        var strays = await session.QueryValueAsync<long>(
                $"""
                 SELECT count(*) FROM {tables.Log}
                 WHERE seal_no IS NOT NULL AND (seal_no <= {purgedThrough} OR seal_no > {last})
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (strays > 0)
            return Broken(null,
                $"{strays} record(s) carry the number of a seal the trail does not have, or of one that was purged: "
                + "seals were removed from the end of the trail, or records were added.");

        return new AuditTrailVerification {
            Intact = true, Seals = seals, SealedRecords = sealedRecords, UnsealedRecords = unsealed,
            TenantNotCovered = tenantNotCovered, Head = HeadOf(head)
        };
    }

    /// <summary>The records of a seal, and what does not hold about them; <see langword="null"/> when they are the ones it sealed.</summary>
    internal static async ValueTask<(List<AuditLogRow> Records, string? Finding)> RecordsOfAsync(
        ISqlStatementSession session, AuditTables tables, AuditSealRow entry, AuditSealLayout layout,
        CancellationToken cancellationToken) {
        var records = await session.QueryAsync<AuditLogRow>(
                $"SELECT * FROM {tables.Log} WHERE seal_no = {entry.SealNo}", cancellationToken)
            .ConfigureAwait(false);
        if (records.Count != entry.RecordCount)
            return (records, $"Seal {entry.SealNo} covers {entry.RecordCount} record(s) and the trail has "
                             + $"{records.Count} of them: records were removed or added.");

        AuditSealContent.SortById(records);
        return (records, SameBytes(AuditSealContent.Digest(records, layout), entry.RecordsDigest)
            ? null
            : $"A record of seal {entry.SealNo} was changed.");
    }

    /// <summary>
    /// The layout an entry was signed under, found by its signature; <see langword="null"/> when it verifies under none.
    /// </summary>
    internal static async ValueTask<AuditSealLayout?> LayoutOfAsync(
        IAuditSealSigner signer, AuditSealRow entry, CancellationToken cancellationToken) {
        // The newest first: every seal but those of an earlier build has it.
        for (var layout = AuditSealContent.Current; layout >= AuditSealLayout.V1; layout--)
            if (await signer
                    .VerifyAsync(entry.KeyId, AuditSealContent.Signed(entry, layout), entry.Signature, cancellationToken)
                    .ConfigureAwait(false))
                return layout;

        return null;
    }

    private static AuditSealHead? HeadOf(AuditSealRow? entry) {
        return entry is null
            ? null
            : new AuditSealHead {
                Number = entry.SealNo, SealedAt = entry.SealedAtUtc, Signature = Convert.ToHexStringLower(entry.Signature)
            };
    }

    private static bool SameBytes(byte[]? left, byte[]? right) {
        if (left is null || right is null) return left is null && right is null;

        return CryptographicOperations.FixedTimeEquals(left, right);
    }
}
