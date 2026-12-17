---
type: Specification
title: "Spec 0072: a sealed audit trail"
description: "AddElarionAuditSealing makes a change to the durable audit trail show: the records written since the last seal are gathered into a signed seal chained to the one before, with a key that is not in the database; IAuditTrailVerifier finds a record or a seal that was changed, removed or added; retention on a sealed trail removes whole seals and records the purge."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-17T22:20:00Z }
status: draft
---
# Spec 0072: a sealed audit trail

## Intent

The published page [Audit trail](../docs/concepts/auditing.mdx) is the baseline: the durable audit trail is a table
the framework only inserts into, and a host that needs a trail whose alteration shows replaces `IAuditTrail`. This
change gives the durable trail on PostgreSQL an opt-in that makes alteration show. Records are gathered into audit
seals, each signed with a key the database does not hold and chained to the seal before it, and a verifier answers
whether every sealed record and every seal is as it was written. An application under a regime that asks for
tamper-evident audit records gets them on the one PostgreSQL it already runs.

## User scenarios

### A change to a sealed record shows (P1)

An operator verifies the trail and learns whether it was altered.

- Given a sealed trail, when nothing was altered and it is verified, then the verification is intact, and it answers
  how many seals and sealed records it checked and which seal is the newest.
- Given a sealed trail, when a column of a sealed record is changed in the database and the trail is verified, then
  the verification is not intact and names the seal the record belongs to.
- Given a sealed trail, when a sealed record is deleted in the database and the trail is verified, then the
  verification is not intact and names the seal.
- Given a sealed trail, when a record is inserted in the database with the number of an existing seal and the trail
  is verified, then the verification is not intact and names the seal.

### A change to a seal shows (P1)

Whoever can write the records can write the seals, and cannot sign one.

- Given a sealed trail, when a column of a seal is changed in the database and the trail is verified, then the
  verification is not intact and says that the seal's signature does not verify.
- Given a trail with three seals, when the second seal and its records are deleted and the trail is verified, then
  the verification is not intact and says that seal 2 is missing.
- Given a trail with two seals, when the second seal is deleted and its records remain, then the verification is
  not intact and says that records carry the number of a seal the trail does not have.

### Records are sealed without a call (P1)

A developer turns sealing on and writes no code for it.

- Given a host with sealing on, when audited handlers ran and the sealing interval passed, then every record
  written before the cycle belongs to a seal.
- Given records sealed in one cycle, when more records are written and the next cycle runs, then the new records
  belong to a new seal that carries the signature of the seal before it, and the earlier seal is unchanged.
- Given more unsealed records than one seal covers, when a cycle runs, then it makes as many seals as are needed.
- Given two nodes on one database, when both run a cycle at once, then each record belongs to exactly one seal.
- Given a trail with records no seal covers yet, when it is verified, then the verification is intact and answers
  how many records are not sealed.

### The key is the host's, and not in the database (P1)

- Given a host that turns sealing on without a key and without a signer of its own, when it starts, then it refuses
  to start with a sentence that names `SignWith`.
- Given a key shorter than 32 bytes, when it is passed to `SignWith`, then the call throws.
- Given a host that registered an `IAuditSealSigner` before turning sealing on, when seals are made, then they are
  signed by that signer and no configured key is needed.
- Given seals signed with one key, when the host signs with a new key and names the earlier one with `VerifyWith`,
  then new seals are signed with the new key and the whole trail verifies.
- Given seals signed with a key the host no longer names, when the trail is verified, then the verification is not
  intact and names the first such seal and its key id.

### Retention keeps the trail verifiable (P2)

- Given a sealed trail with a retention window, when the purge runs, then the records of every seal whose newest
  record is older than the window are deleted, from the oldest seal on and none after a seal that must stay, and
  the trail gets an entry that records the purge.
- Given a trail purged that way, when it is verified, then the verification is intact.
- Given a seal with one record inside the window and one outside, when the purge runs, then both records stay.
- Given a record older than the window that no seal covers, when the purge runs, then the record stays.
- Given a sealed trail, when the records of a seal are deleted in the database without the purge, then the
  verification is not intact.

### A host that does not seal is unchanged (P2)

- Given a host that does not turn sealing on, when its migrations ran, then the audit table has no column and no
  table of the sealing, and no `IAuditTrailVerifier` is registered.

## Requirements

- FR-001: `AddElarionAuditSealing` in `Elarion.Auditing.PostgreSql` MUST turn sealing on for the durable audit
  trail, and a host that does not call it MUST keep the trail's schema and behavior unchanged.
- FR-002: With sealing on, a background worker MUST gather the records that belong to no seal into seals, every
  `AuditSealOptions.Interval`, with at most `AuditSealOptions.BatchSize` records per seal.
- FR-003: Every record MUST belong to at most one seal, with any number of nodes on one database.
- FR-004: A seal MUST be signed through `IAuditSealSigner`, over its number, its time, the count and a digest of its
  records, and the signature of the seal before it.
- FR-005: The default signer MUST sign with HMAC-SHA-256 and a key of at least 32 bytes that the host passes to
  `AuditSealOptions.SignWith`, and MUST verify seals of the keys the host passes to `VerifyWith`.
- FR-006: A host with sealing on, without a signing key and without an `IAuditSealSigner` of its own, MUST NOT
  start.
- FR-007: An `IAuditSealSigner` the host registered before `AddElarionAuditSealing` MUST be the one that signs and
  verifies.
- FR-008: `IAuditTrailVerifier.VerifyAsync` MUST answer not intact, with one sentence and the seal's number where
  one applies, when a sealed record was changed, removed or added, when a seal was changed or is missing from the
  chain, when a seal's signature does not verify, and when records carry the number of a seal the trail does not
  have.
- FR-009: The verification MUST answer the number of seals and sealed records it checked, the number of records
  that belong to no seal, and the number, time and signature of the newest seal.
- FR-010: With sealing and retention on, the purge MUST delete only the records of whole seals whose newest record
  is older than the window, oldest seal first and none after a seal that stays, MUST record the purge in the chain
  with a signed entry, and MUST NOT delete a seal or a record that belongs to no seal.
- FR-011: A trail purged by retention MUST verify as intact, and a seal's records removed any other way MUST NOT.
- FR-012: Under a store per tenant, sealing, retention and verification MUST each work on the trail of one tenant
  store, and the worker MUST seal in every tenant store the node serves.
- FR-013: Sealing MUST refuse a database other than PostgreSQL by name.
- FR-014: The worker SHOULD log the number and the signature of each seal it makes, so that the newest seal is
  known outside the database.
- FR-015: A cycle that fails MUST leave its records unsealed for the next cycle and MUST NOT stop the worker.

## Success criteria

- SC-001: An alteration of a sealed audit record through the database is found by one verification.
- SC-002: Someone with full write access to the database, and without the key, cannot alter the sealed trail so
  that it verifies.
- SC-003: Turning sealing on does not make an audited operation wait for another one.
- SC-004: A trail that retention shortened verifies, and one that was shortened by hand does not.

## Out of scope

- Records altered before their seal, within the interval: the page names the window.
- The end of the trail cut off, seals and records together: detecting it needs the newest seal kept outside the
  database, which the worker's log line provides and the application keeps.
- A node that is compromised, or a key that leaked.
- Preventing a change. Sealing shows one; database permissions prevent one.
- Sealing a trail behind a replaced `IAuditTrail`, or on SQLite.
- Reading the audit trail for display.
- A signature per record, and an asymmetric default signer.
- A built-in store for the newest seal outside the database, verification on a schedule, a seal when nothing was
  written, and a trigger that rejects a change to an audit record. The host keeps the logged seal and schedules
  the verification itself.

## Decisions

- [ADR-0229](../docs/decisions/0229-a-sealed-audit-trail.md): a sealed audit trail.
- [ADR-0045](../docs/decisions/0045-handler-action-audit-trail.md) and
  [ADR-0145](../docs/decisions/0145-framework-stores-on-the-sql-session.md): the trail this seals.
