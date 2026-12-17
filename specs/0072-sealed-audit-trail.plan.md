---
type: Plan
title: "Plan 0072: a sealed audit trail"
description: "How spec 0072 is built: IAuditSealSigner and IAuditTrailVerifier in Elarion.Abstractions, and in Elarion.Auditing.PostgreSql the migration stream Elarion.Auditing.Sealing (seal_no on elarion_audit_log, the chain elarion_audit_seals), the sealer under an advisory lock, the HMAC signer, the verifier and the purge of whole seals."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-17T22:20:00Z }
status: draft
---
# Plan 0072: a sealed audit trail

How [spec 0072](0072-sealed-audit-trail.md) is built. The decision is
[ADR-0229](../docs/decisions/0229-a-sealed-audit-trail.md).

## Contract (`Elarion.Abstractions`, namespace `Elarion.Abstractions.Auditing`)

- `IAuditSealSigner`: `string KeyId`, `SignAsync(content, ct)`, `VerifyAsync(keyId, content, signature, ct)`.
  Singleton, asynchronous because a key service is a network call. FR-004, FR-007.
- `IAuditTrailVerifier.VerifyAsync(ct)` answers an `AuditTrailVerification` (`Intact`, `Finding`, `BrokenSeal`,
  `Seals`, `SealedRecords`, `UnsealedRecords`, `Head`); `AuditSealHead` is number, time and signature in
  hexadecimal. Scoped, so it reads the store of the tenant in scope. FR-008, FR-009, FR-012.
- `AdvisoryLockKey.Scopes.AuditSeal` (`elarion.auditing.seal`), the lock one sealing or purging transaction holds.

## Storage (`Elarion.Auditing.PostgreSql/Sealing`)

A migration stream of its own, `Elarion.Auditing.Sealing`, history `elarion_audit_seal_schema_history`, depending on
`Elarion.Auditing`, registered only by `AddElarionAuditSealing` (FR-001). Its namespace is not under the trail's
`Migrations` namespace: a stream's scope matches by namespace prefix. Version 1:

- `elarion_audit_log.seal_no bigint`, null until sealed; a partial index on `(id) WHERE seal_no IS NULL` for the
  sealer and one on `(seal_no) WHERE seal_no IS NOT NULL` for verification and the purge.
- `elarion_audit_seals`: `seal_no` (key, from 1 without gaps), `kind` (`seal` or `purge`), `sealed_at_utc`,
  `record_count`, `last_occurred_at_utc`, `records_digest`, `purged_through`, `key_id`, `previous_signature`,
  `signature`. Rows are inserted and never changed.

The step refuses another database than PostgreSQL by name (FR-013).

## Sealing (`AuditSealer`, `AuditSealService`)

One transaction per seal: `pg_try_advisory_xact_lock` on the scope's lock (a node that does not get it ends its
cycle, FR-003); read the newest chain entry; `UPDATE elarion_audit_log SET seal_no = next WHERE id IN (SELECT id …
WHERE seal_no IS NULL ORDER BY id LIMIT batch) RETURNING` the columns; sort by id as PostgreSQL compares a `uuid`;
digest; sign; insert the seal; commit. The loop repeats while a seal was full (FR-002). A record that commits while
the statement runs is not in its snapshot and stays for the next seal, which is why membership is the number on the
record.

`AuditSealContent` holds the two byte layouts, version 1: the digest of a seal's records (per record the id, the
time in ticks as read back from the database, and every text column with a null marker and a length prefix) and the
signed content of a chain entry (a version tag, then every column but the signature). Times are truncated to the
microsecond before signing so that what is signed equals what is read back.

`AuditSealService` is a `BackgroundService` on a `PeriodicTimer`, running the sealer through `EveryStore.RunAsync`
(FR-012); a failed cycle is logged and the next tick tries again (FR-015). Each seal is logged with its number and
signature (FR-014).

## Signing (`AuditSealOptions`, `HmacAuditSealSigner`)

`SignWith(keyId, key)` and `VerifyWith(keyId, key)` check the id and the key's length at the call (FR-005). The
signer is registered with `TryAdd`, so one the host registered first wins (FR-007). It throws when it is built
without a signing key, and the hosted worker depends on it, so the host fails as it starts (FR-006).

## Retention (`AuditRetentionService`, `AuditSealer.PurgeAsync`)

`AuditRetentionService` takes the sealer as an optional dependency and hands the purge to it when it is registered.
The purge takes the same advisory lock (waiting), finds the highest seal below the first one whose
`last_occurred_at_utc` is inside the window, deletes the records of the seals up to it, and appends a `purge` entry
with `purged_through` (FR-010). Verification skips the record check of seals at or below the highest
`purged_through` and reports records that still carry such a number (FR-011).

## Verification (`PostgreSqlAuditTrailVerifier`)

Pages through the chain in order; per entry: the expected number, the link to the previous signature, the
signature, and for a seal above the purge mark the count and the digest of its records. Afterwards one count of
records whose number is at or below the purge mark or above the newest entry. Stops at the first finding (FR-008).

## Tests (`tests/Elarion.Tests/Auditing/AuditSealingTests.cs`)

Integration tests on PostgreSQL through `AuditTrailFixture`, one per acceptance scenario: sealing and chaining on
both host kinds, the unsealed count, a changed, removed and added record, a changed seal, a seal missing from the
middle and from the end, the batch size, the advisory lock held by another session, retention with a clock, removal
by hand, key rotation with and without the earlier key, a host without sealing, and the registration (no key, a
short key, a signer of the host's).
