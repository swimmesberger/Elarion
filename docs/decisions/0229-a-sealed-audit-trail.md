---
type: Architecture Decision Record
title: "ADR-0229: A sealed audit trail"
description: "AddElarionAuditSealing makes a change to the durable audit trail show: a worker gathers the records written since the last seal into a seal that holds their digest and the signature of the seal before it, signed through IAuditSealSigner with a key that is not in the database (HMAC-SHA-256 over configured keys by default); retention removes whole seals and records the purge in the chain; IAuditTrailVerifier finds a record or a seal that was changed, removed or added. Opt-in, PostgreSQL only, a migration stream of its own. A chain written at insert, an append-only trigger, pgcrypto, a signature per record and the Data Protection key ring as the key rejected."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-17T22:10:00Z }
status: draft
---
# ADR-0229: A sealed audit trail

- Status: Proposed (implemented 2026-12-17)
- Date: 2026-12-17
- Amends: [ADR-0045](0045-handler-action-audit-trail.md), where it names tamper-evidence a non-goal of the default
  trail
- Related: [ADR-0145](0145-framework-stores-on-the-sql-session.md) (the trail on the SQL session, its migration
  stream), [ADR-0164](0164-the-framework-s-background-work-runs-in-every-store.md) (background work in every tenant store),
  [ADR-0025](0025-distributed-scheduler-coordination.md) (the scale Elarion targets),
  [ADR-0226](0226-postgresql-first-sqlite-second.md) (PostgreSQL first),
  [ADR-0227](0227-a-key-ring-outside-the-file-system-is-encrypted-at-rest.md) (a key beside what it protects),
  [spec 0072](../../specs/0072-sealed-audit-trail.md),
  [research note](../research/2026-12-17-tamper-evident-audit-logs.md) (how other systems do it, and what this
  design has not adopted yet)

## Context

The durable audit trail is a table the application's own database role writes. Whoever has that role, or a
database administrator's, changes or removes a record with one statement and leaves nothing behind. The table is
called append-only because the framework only inserts; nothing enforces it and nothing shows a breach.

ADR-0045 left tamper-evidence to a replacement of `IAuditTrail`. The regimes such an application meets ask that
audit records be protected from modification and deletion, kept away from the audited system, and reviewed (NIST
SP 800-53 AU-9; HIPAA and HDS ask for recorded and examined access and name no mechanism). Cryptographic integrity
is named only as an enhancement (AU-9(3)), so sealing is one way to show the protection held, not a requirement of
its own ([research note](../research/2026-12-17-tamper-evident-audit-logs.md)). Without it the application writes
the hardest part itself, and the alternative most reach for, shipping records to a log service, is a second system
at a scale where Elarion promises one PostgreSQL.

Three things constrain a design:

- An audit record commits in the transaction of the handler it describes. Whatever makes it tamper-evident must not
  put every audited transaction of the application in one queue.
- Transactions commit in another order than they started. A record with an earlier id can become visible after one
  with a later id was already read.
- Whoever can write the table can also write any other table and run any function in that database. A secret that
  rests there protects nothing.

## Decision

1. **Sealing is an opt-in of the durable trail**: `AddElarionAuditSealing(…)` in `Elarion.Auditing.PostgreSql`. A
   host that does not call it keeps its table and its cost as they are.
2. **A worker seals, not the insert.** Every `AuditSealOptions.Interval` (one minute by default) the worker takes
   the records no seal covers, writes the seal's number onto them, digests them and appends one seal, all in one
   transaction. Audited transactions do not wait for each other; the price is the window before the next seal, in
   which a record is not yet protected.
3. **A record belongs to a seal by the number it carries**, never by a range of times or ids. A transaction that
   commits late is simply in the next seal, and a restore from a dump changes nothing.
4. **The seals form one chain.** A seal holds the count and the SHA-256 digest of its records, in the order of their
   ids, over a fixed, length-prefixed layout of every column, and the signature of the seal before it. Seals are
   numbered from 1 without gaps. Removing, reordering or replacing a seal breaks the chain behind it.
5. **A seal is signed with a key that is not in the database**, through `IAuditSealSigner`, a seam shaped for a key
   management service: it signs, it verifies, and it names its key. The default signs with HMAC-SHA-256 over a key
   the host takes from its configuration (`SignWith(keyId, key)`, at least 32 bytes). The key's id is stored with
   each seal, and `VerifyWith(keyId, key)` keeps seals of a retired key verifiable. A host that seals without a key
   and without a signer does not start.
6. **Retention on a sealed trail removes whole seals, oldest first, and says so in the chain.** The purge deletes
   the records of every seal whose newest record is older than the window, stops at the first seal that must stay,
   and appends a signed entry of the kind `purge` that names the number it purged through. Seals themselves are
   never removed. A record no seal covers is never purged.
7. **`IAuditTrailVerifier` reads the trail and answers what holds.** It walks the chain from its first entry, checks
   every signature and link, recomputes the digest of every seal above the purge mark, and reports records that
   carry the number of a seal the trail does not have. It answers the first thing that does not hold in one
   sentence, the count of records not sealed yet, and the newest seal.
8. **One node seals at a time**, under a transaction-scoped advisory lock of the database; the others skip the
   cycle. Under a store per tenant each tenant store has a chain of its own and the worker runs in every one.
9. **The worker logs each seal's number and signature.** A copy of the newest seal kept outside the database is
   what shows a trail whose end was cut off.
10. **PostgreSQL only.** The migration refuses another database by name. The schema is a migration stream of its
    own, `Elarion.Auditing.Sealing`, that runs after the trail's.

## Consequences

- What shows: a sealed record that was changed, removed or added; a seal that was changed, removed from the middle
  or forged; seals removed from the end while their records remain; a purge nobody recorded.
- What does not show, and the published page says so:
  - a record changed or removed before its seal, within the interval;
  - a record that was never written, or written with false content by the application itself;
  - seals and their records removed together from the end of the trail, unless the newest seal was kept elsewhere;
  - anything at all once the signing key is known to the attacker. A node holds the key, so sealing defends against
    whoever reaches the database and not the node: a dump, a backup, a replica, an injected statement, a database
    administrator.
- Sealing writes each audit row twice (the insert, then its seal number), which is extra write-ahead log and vacuum
  work on the audit table, and holds two partial indexes on it.
- Retention keeps a record until its whole seal is older than the window, so a record can outlive the window by the
  span of one seal, and unsealed records are never purged: a trail whose sealing stopped stops shrinking.
- A lost key does not lose records. The seals it signed stop verifying, and nothing can re-sign them without
  rewriting the chain.
- The content layout is version 1 and fixed. A new audit column needs a version 2 layout beside it, and seals keep
  the layout they were made with.
- Verification reads the whole trail. It is a maintenance operation or a scheduled job, not a request.
- The first cycle after a host turns sealing on seals every record the trail already has.

## Left out on purpose

The [research note](../research/2026-12-17-tamper-evident-audit-logs.md) compares this design with ledgers, log
systems and transparency logs. Sealing in batches with a window is what most of them do. They go further in four
places, and this decision does not follow them yet: the feature should be good enough for most applications before
it grows. Each can be added without changing a seal that exists.

- **A store for the newest seal outside the database, built in.** Today the worker logs the seal and
  `AuditTrailVerification.Head` answers it; keeping a copy and comparing is the host's.
- **Verification on a schedule, with an alert.** The host calls `IAuditTrailVerifier` from a scheduled job.
- **A seal when nothing was written**, so that a quiet hour differs from an hour whose seals were removed.
- **A trigger that rejects a change to an audit record**, other than setting its seal number, and a built-in
  signer with a public key.

## Rejected alternatives

- **A hash chain written at insert**, each record carrying the hash of the one before. It leaves no window. Rejected:
  the next record needs the previous one's hash, so every audited transaction would wait for the one before it to
  commit, and the audit table would become the application's one lock.
- **Sealing by a range of ids or times.** No write to the audit rows. Rejected: a transaction that commits after a
  seal was made, with an id or a time inside its range, would either break the seal or stay outside every seal. A
  grace period makes that rare, not impossible, and a transaction-id watermark does not survive a dump and restore.
- **A trigger that forbids `UPDATE` and `DELETE`.** Rejected as the mechanism: the role that can write the table can
  drop the trigger, and a superuser is not bound by it. It prevents mistakes, which a host may still add.
- **pgcrypto, signing in the database.** Rejected: the key would be a parameter of a statement or a value in the
  database, which is where the reader this defends against already is.
- **A signature per record.** It would close the window for changes, though not for removals. Left for later: it
  adds a key operation to every audited transaction, which with a key service is a network call inside the
  handler's transaction.
- **The Data Protection key ring as the signing key.** One key store for the host. Rejected: the key ring may rest
  in the same database (ADR-0227 then asks for an encryptor, whose key is outside), its keys rotate and are never
  meant to be named by a stable id, and its purpose is confidentiality.
- **An asymmetric signature as the default.** Verification without the secret. Left to the seam: the default has to
  work from one configured value, and `IAuditSealSigner` takes a key service that signs with a private key.
- **Shipping records to an append-only store outside the database.** The strongest answer, and the seam for it
  exists: replace `IAuditTrail`. Not the default: it is a second system at the one-PostgreSQL scale.
- **SQLite support.** Rejected by ADR-0226: the statements lean on PostgreSQL, and a weaker seal would be a
  guarantee weakened silently.
