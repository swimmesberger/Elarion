---
type: Research note
title: "Tamper-evident audit logs: how ledgers, log systems and transparency logs do it, and what a sealed audit trail can learn"
description: "How SQL Server ledger, Oracle blockchain tables, immudb, journald, CloudTrail, signed syslog, Certificate Transparency, Tessera and Rekor make a log tamper-evident, what the founding papers and NIST, HIPAA and HDS ask for, which application frameworks ship it, and a ranked list of what the sealed audit trail of ADR-0229 should adopt, defer or reject."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-17T20:32:00Z }
status: draft
stale_after: 2027-12-31
---

# Tamper-evident audit logs: what other systems do, and what a sealed audit trail can learn

This note is input for [ADR-0229](../decisions/0229-a-sealed-audit-trail.md) and
[spec 0072](../../specs/0072-sealed-audit-trail.md). It asks whether sealing with a window is how tamper-evident
logs are usually built, and what the sealed audit trail should take from systems that solved the same problem.

## Direct answer

Sealing in batches, with a window before a record is protected, is the common practice for a log whose writers
must not wait for each other: CloudTrail seals every hour, journald every 15 minutes, SQL Server ledger about every
30 seconds, signed syslog and Certificate Transparency after a bounded delay. One minute is at the short end. Only
systems that own the storage engine, or that accept one writer at a time, have no window.

Where the design is weaker than common practice is not the window. It is the anchor and the audit: nearly every
surveyed system puts a digest, a tree head or a verification key outside the system as a built-in, scheduled step
and verifies on a schedule, while this design only logs the newest audit seal, verifies only when called, and
signs with one symmetric key that every node holds.

## How to read this note

Each claim carries the key of the source that owns it; the keys resolve under "Sources". "(source)" marks a
statement read from source code. "Not verified" marks a statement that no primary source confirmed; all of them
are repeated under "Could not verify". Sections 1 to 6 report. Sections 7 and 8 are this note's own assessment.

The design under review, in the terms of the glossary: audit records are inserted in the handler's transaction;
the sealing worker gathers the unsealed records every minute into an audit seal that holds their count, their
SHA-256 digest and the signature of the seal before it, signed with HMAC-SHA-256 through `IAuditSealSigner` with a
key from host configuration; retention removes the records of whole seals and appends a signed purge entry;
`IAuditTrailVerifier` walks the chain. Read from the implementation for this note: the worker makes no seal when
there are no unsealed records, `VerifyAsync` takes no expected head, and the newest seal leaves the database only
as a log line.

## 1. The five mechanisms

Every surveyed system uses one or more of these:

1. **A chain written at insert or commit.** Each record carries a hash or a MAC that depends on the one before.
   No window. The writer of record n+1 needs record n, so writers are ordered.
2. **Batch sealing.** Records are written freely; a later step hashes a batch, chains it to the batch before and
   signs or publishes the result. There is a window. This is what ADR-0229 does.
3. **A Merkle tree with signed heads.** As 2, but the batch digest is a tree root, so one record can be proven to
   be in the log with a short proof, and two heads can be proven consistent.
4. **Forward-secure key evolution.** The signing key changes with a one-way function at every record or interval
   and the old key is erased, so a key stolen now cannot forge what was sealed before.
5. **Outside the reach of the writer.** Write-once storage, a second system, or permissions only. No cryptography
   in the log itself.

Mechanisms 1 to 4 need an anchor: something the attacker cannot rewrite, against which the log is checked. It is a
secret key, a digest stored elsewhere, a verification key kept elsewhere, or a party that remembers.

## 2. Databases and ledgers

**SQL Server and Azure SQL Database ledger** (SQL Server 2022 and later, Azure SQL Database, Managed Instance).
The row hashes of a transaction are computed inside the transaction, by the statement's own plan, into a Merkle
tree per transaction and table. The transaction entries are then gathered into blocks; a block holds the Merkle
root of its transactions and the hash of the block before. A block is closed about every 30 seconds when automatic
digest storage is on, when a digest is requested, or at 100,000 transactions. Block generation is single-threaded
and asynchronous, and the page says it does not affect transaction performance [ms-ledger-db]. Nothing is signed
and there is no key. The hash of the newest block is the database digest, and the documentation states why it must
leave the database: whoever can change the digests can change the data and recompute every hash
[ms-ledger-overview]. Digests are uploaded every 30 seconds, when there were transactions, to Azure Blob Storage
with a locked immutability policy or to Azure Confidential Ledger, or are produced by hand for any write-once store
[ms-ledger-digest]. The threat model names database, system and cloud administrators, and says the feature cannot
prevent a change to the files, only show it at verification [ms-ledger-overview]. Verification is a stored
procedure that takes the outside digests as input and recomputes everything; Microsoft calls it resource-intensive
and recommends scheduling it, and tells the operator to check that nobody redirected the digest location
[ms-ledger-verify]. Append-only ledger tables additionally refuse `UPDATE` and `DELETE`. Deleting older data is not
supported. A nullable column can be added because `NULL` is left out of the row hash [ms-ledger-limits]. After a
point-in-time restore the digests continue under a new incarnation of the database, so the outside store shows that
and how far the database went back [ms-ledger-digest]. The pages do not call the 30 seconds a window; it follows
from the block and digest cadence.

**Oracle blockchain tables** (read from the 19c administrator's guide; the pages of later releases were not read).
Each row is chained to the row before by a SHA2-512 hash over its data and the previous hash, and joins the chain
when its transaction commits. A table has 32 chains per database instance, which is how the engine keeps
committing transactions from queueing on one chain; many rows in one transaction raise the commit latency. A row
signature with the user's certificate is optional. A signed digest over the last row of every chain is made on
request with the table owner's key, and the guide says to keep it outside the database. Retention is a table
clause: rows cannot be deleted until n days after insert (at least 16), and a procedure removes expired rows.
Procedures verify rows, or the rows between two signed digests. **Immutable tables** are the same without the
chain: the engine refuses changes, and nothing shows a change made around it [oracle-19c-tables].

**immudb.** A database built for this purpose: data is only added, the commit log has a Merkle tree beside it, and
clients verify proofs so that they need not trust the server [immudb-site] [immudb-readme]. The anchor is the last
state a client or an auditor verified. The auditor is a separate process that checks the server in a loop (one
minute in the page's example), stores the verified roots outside the server, and can check the server's signature
on the state [immudb-auditor]. Its licence is the Business Source License 1.1 [immudb-readme].

**Azure Confidential Ledger.** A ledger service: three or more replicas in hardware-attested enclaves, consensus
between them, and a receipt with a Merkle proof per transaction. Microsoft offers it as the outside digest store
for SQL ledger [acl-overview]. It is an anchor to buy, not a design to copy.

**Amazon QLDB.** Retired. Its developer guide no longer resolves (HTTP 404 on 2026-12-17), and an AWS blog post is
titled as its end of support [aws-qldb-eos-blog]. The date, 31 July 2025, and its journal and digest design are
not verified from an AWS page.

**PostgreSQL.** There is no maintained extension for a tamper-evident table. `pg_credereum` (Postgres
Professional) keeps a Merkle tree over tracked tables, packs transactions into blocks with a background worker and
publishes block hashes to an outside store; its README calls it not production-ready and it targets PostgreSQL 10
[pg-credereum]. pgAudit writes to the server log, has no integrity feature and says it cannot reliably audit
superusers [pgaudit]. `pgcrypto` has `hmac()`, but its functions run in the server and keys travel to it in clear
text, which supports ADR-0229's rejection of signing in the database [pg-pgcrypto]. PostgreSQL grants `UPDATE` per
column, the owner's right to alter or drop a table cannot be revoked, and the owner can disable a trigger
[pg-privileges] [pg-alter-table].

## 3. Log systems

**journald Forward Secure Sealing.** Batch sealing with key evolution. A tag is an HMAC-SHA-256 over the objects
written since the tag before; its key comes from a forward-secure generator for the current epoch
[journal-format]. When an epoch ends the daemon appends a tag and evolves the key state, which is mapped from the key file
(source) [journal-auth-src]. Key setup produces a sealing key that stays on the host and a verification key to be stored
elsewhere; the default interval is 15 minutes, and the manual says a shorter one costs CPU and shortens the time in
which a change goes unnoticed [journalctl-man]. An article written at its introduction (secondary) adds what the
manual leaves out: entries after a compromise can be forged, whole files can be deleted, and the scheme rests on
the old key really being erased, which a file system may not do [lwn-fss].

**AWS CloudTrail log file integrity validation.** Batch sealing with an asymmetric key. Every hour the service
delivers a digest file with the SHA-256 hash of each log file of that hour and the signature of the digest file
before, signed with RSA by a key AWS holds per region; the customer fetches the public keys [ct-intro]
[ct-digest]. Digest files go to the same bucket, in another folder, and the page suggests MFA delete for them
[ct-intro]. A digest file is delivered for an hour without activity too, so that an hour without logs can be told
from an hour whose logs are gone [ct-digest]. The customer runs validation; it walks back from the newest digest,
reports a missing or invalid digest file and the time range that cannot be validated, and checks only log files a
digest references, so the newest files are not covered yet [ct-cli].

**Signed syslog (RFC 5848).** The originator sends signature blocks that carry the hashes of up to 99 earlier
messages, signed with its private key; a block normally arrives after the messages it covers, and an optional
maximum delay bounds that. A reviewer can find missing, reordered and replayed messages [rfc5848].

**rsyslog with KSI.** Records are hashed into a tree per block and the block is signed by an outside signing
service. The block size limit is mandatory, the time limit is off by default, and in the default synchronous mode
signing blocks the writing of the log [rsyslog-ksi].

**Linux auditd, HashiCorp Vault, Kubernetes.** None protects the log cryptographically. auditd's configuration
has no signing or sealing option; it has transport security for remote logging, and the rule set can be locked
until reboot [auditd-conf] [auditctl]. Vault's audit devices hash sensitive values with HMAC-SHA-256 for
confidentiality, not for integrity; Vault refuses a request it cannot log to at least one device and recommends two
devices [vault-audit]. Kubernetes writes audit events to a file or a webhook; the part of the page read names no
integrity feature [k8s-audit]. Their answer is mechanism 5: send the log somewhere else. Write-once object storage
is that somewhere: S3 Object Lock in compliance mode cannot be overwritten or deleted by any user, the account's
root user included [s3-object-lock], and Azure Blob Storage has locked retention policies
[azure-immutable].

## 4. Transparency logs

**Certificate Transparency (RFC 6962; RFC 9162 is Experimental and obsoletes it).** A Merkle tree with signed tree
heads. The log answers a submission at once with a signed promise to include it, and must include it within the
Maximum Merge Delay, a value each log commits to. A tree head must never be older than that delay; with no new
entries the log signs the same root with a new time. An audit path proves one entry is in the tree, a consistency
proof that an older tree is a prefix of a newer one. Monitors and auditors check this continuously and exchange
tree heads; two conflicting heads are proof of misbehavior [rfc6962] [rfc9162].

**Trillian and Tessera.** Trillian is in maintenance mode; a signer periodically adds pending entries to the tree
and signs a new head [trillian]. Tessera, its successor, separates an entry being sequenced (it has an index) from
being integrated (the tree commits to it), which happens in the background; a caller that needs a proof waits for
the next published checkpoint. It collects witness cosignatures before publishing and publishes nothing when the
witness policy cannot be met. Its drivers are for Google Cloud, for AWS (also usable with MySQL and an
S3-compatible store) and for POSIX files; the README names none for PostgreSQL [tessera].

**Sigstore Rekor.** Version 1 returned an inclusion promise beside the proof; the format defines it as showing
that "the log has promised to include the entry" [rekor-proto]. Version 2 (general availability announced
2025-10-10) is tile-based, returns the inclusion proof at upload, signs no timestamps (time comes from a timestamp
authority) and plans built-in witnessing [rekor-v2-blog].

**Witnesses.** A witness keeps, per log, the last checkpoint it verified, and cosigns a new one only with a valid
consistency proof from exactly that size; it answers a conflict otherwise. The stated purpose is that a log cannot
show clients a split or stale tree [c2sp-witness]. A checkpoint is a small signed text: origin, size, root hash
[c2sp-checkpoint].

## 5. The research, and outside anchoring

**Schneier and Kelsey (1999).** Each entry has a link in a hash chain and a MAC under a key that is replaced by
its hash after every entry, the old key destroyed. An attacker who takes the machine at entry t cannot read or
alter earlier entries. The paper is plain about the rest: the attacker can delete a block of entries or the whole
log, which is noticed only when the trusted machine that received the first key next looks; the entry being
written at the moment of compromise is not protected; and its "primary limitation" is that the attacker can simply
go on writing entries [sk99].

**Bellare and Yee (1997), forward integrity.** Not read directly. Crosby and Wallach describe its model: a logger
is honest until compromised, must not be able to change what it logged before, and may change what comes after
[cw09].

**Crosby and Wallach (2009).** They treat the logger as untrusted from the start and move the weight to auditing:
a log that is never examined is not tamper-evident, whatever its data structure. Their history tree gives proofs
of logarithmic size that an event is in the log and that two commitments agree about the past, where a hash chain
needs every entry in between. Commitments must reach auditors (gossip, or publication) so that the logger cannot
show different histories. Signing every commitment was the bottleneck of their prototype, and their answer is to
sign batches, which brings a window back. Their related work names round-based timestamping services that publish
the round's commitment in a newspaper, and they show deletion of expired events with a proof that nothing else
was removed [cw09].

**Ma and Tsudik; Marson and Poettering.** Not read directly (publishers refused the fetch). Crosby and Wallach
describe the first as round-based logs with forward-secure sequential aggregate signatures [cw09]. The second is
cited as the scheme behind journald's key generator; this note did not verify that.

**RFC 3161 and OpenTimestamps.** A timestamp authority signs a hash and a time, never the data; the token proves
the hash existed at that time, under a key outside the system [rfc3161]. OpenTimestamps does the same against the
Bitcoin chain, through free calendar servers [ots]. Both are anchors for a seal's signature.

## 6. Application frameworks, and what the standards ask

### Frameworks and audit libraries

No mainstream web framework checked ships a tamper-evident audit trail. Checked, and found without a hash chain,
signature or checksum of the audit records: PaperTrail and Audited for Rails [paper-trail] [audited] (the Rails
security guide names no audit trail in the part read [rails-security]); django-auditlog [django-auditlog];
Laravel Auditing and spatie/laravel-activitylog [laravel-auditing] [spatie-activitylog]; ABP's audit logging
[abp-audit]; Spring Boot Actuator's audit events [spring-actuator-audit]; Carbonite for Ecto [carbonite];
Audit.NET, whose only step in this direction is a data provider for immudb [audit-net]. Several document how to
delete audit rows.

Two exceptions, both outside the mainstream of web frameworks:

- **Odoo** hashes posted accounting entries with SHA-256, each hash including the one before, per journal
  sequence, because tax authorities ask for proof that posted entries are unaltered; a report checks the chain
  [odoo-inalterability]. It is a chain per document sequence, which is already ordered.
- **Chronicle**, a small third-party Laravel package, chains every entry at insert and serializes the writers of
  a stream for it, on PostgreSQL with a transaction-level advisory lock. It signs checkpoints of the chain head
  with an asymmetric key and publishes them to an outside sink (an RFC 3161 authority, S3 Object Lock)
  [chronicle]. It confirms both halves of the picture: a chain at insert costs one lock per stream, and the
  outside checkpoint is treated as part of the feature.

### Standards

| Text | What it asks | Tamper-evidence named? |
|---|---|---|
| NIST SP 800-53 Rev. 5, AU-9 [nist-800-53r5] | protect audit information from unauthorized access, modification and deletion, and alert on detecting them | no: protection and alerting |
| AU-9(1), AU-9(2) | write-once media; store audit records on a physically different system, at a defined frequency | no: off the system |
| AU-9(3) | cryptographic mechanisms for the integrity of audit information; the discussion gives signed hashes with asymmetric keys as the example, so the verifier needs only the public key | yes, as an enhancement |
| AU-9(4), AU-9(6) | only a subset of privileged users manages audit functions; read-only access for the others | no: role separation |
| AU-10 | irrefutable evidence that an individual performed an action (non-repudiation) | of the actor, not of the log |
| NIST SP 800-92 (2006), sections 3.2 and 5.1.3 [nist-800-92] | a message digest per log file, stored where it cannot be altered; append-only privileges for writers; protected archives | yes, at file level |
| NIST SP 800-92 Rev. 1 [nist-800-92r1] | initial public draft of October 2023, a planning guide; its abstract does not mention integrity | not read beyond the abstract |
| HIPAA, 45 CFR 164.312(b) [hipaa-312] | mechanisms that record and examine activity in systems with protected health information | no |
| HIPAA, 45 CFR 164.312(c)(1) and (c)(2) | protect protected health information from improper alteration or destruction; an addressable mechanism to corroborate that it was not altered | for the health data, not for the log |
| HDS certification referential, draft of version 2 as notified to the European Commission [hds-tris] | ISO/IEC 27001 certification plus added requirements: traceability and accountability of access in the risk assessment (EXI 05), access traces the client can consult (EXI 15), an internal audit of access traces (EXI 16) | no; its annex maps ISO control 8.15 to SecNumCloud's requirements on logging events and on protecting what was logged |
| PCI DSS 4.0.1, requirement 10.3 | not verified: the standard could not be fetched | not verified |
| ISO/IEC 27001:2022, Annex A 8.15 | not verified: the standard is sold, not published; only its title, "Logging", was read, in the HDS annex | not verified |

Read narrowly, the texts that could be opened ask that audit records be protected, kept away from the audited
system and reviewed. Only NIST names cryptographic integrity, as an enhancement of AU-9 and as file digests in
SP 800-92. None prescribes a chain. ADR-0229's context says these regimes ask for records "whose alteration is
detectable"; for HIPAA and HDS this note could not find that wording in the primary text, and for ISO/IEC 27001 it
could not check.

## 7. Comparison

Mechanism, window and anchor:

| System | Mechanism | Window before a record is protected | Secret or anchor, and how it leaves the system |
|---|---|---|---|
| ADR-0229 | batch sealing: a signed, chained digest per batch, made by a worker | the sealing interval, one minute by default; documented | HMAC key in host configuration, on every node; the newest seal only as a log line |
| SQL Server ledger | row hashes in the transaction; chained blocks with a Merkle root, made in the background | a block about every 30 seconds; not described as a window | no key; the digest of the newest block uploaded every 30 seconds to immutable blob storage or a confidential ledger |
| Oracle blockchain table | hash chain per row, linked at commit; optional row signature | none after commit | signed digest of the chain ends, on request, to be kept outside the database |
| Oracle immutable table | permissions only, enforced by the engine | none | none |
| immudb | Merkle tree in the commit path of its own engine | none after commit, by its description | the last state a client or auditor verified, kept outside the server |
| pg_credereum (prototype) | Merkle tree over tracked tables; blocks by a worker | the block period | block hashes published to an outside store |
| journald FSS | batch sealing, HMAC tag per interval, key evolves | 15 minutes by default; the manual names it | sealing key on the host, erased forward; verification key kept elsewhere |
| CloudTrail | batch sealing: hourly signed digest file, chained by the previous signature | up to an hour; validation covers only files a digest references | RSA key the service holds; public keys from an API; digests in another folder of the same bucket |
| RFC 5848 | signature blocks over the hashes of earlier messages | until the next block; an optional maximum delay | the originator's private key; certificates sent in the stream |
| rsyslog KSI | hash tree per block, signed by an outside service | until the block closes; no time limit by default | the outside signing service |
| auditd, Vault, Kubernetes | none; ship the log elsewhere | not applicable | the other system, or write-once storage |
| Certificate Transparency | Merkle tree, signed tree heads | the Maximum Merge Delay, covered by a signed promise | the log's key; tree heads watched by monitors and exchanged by clients |
| Tessera | Merkle tree; sequenced first, integrated in the background | until integrated and a checkpoint is published; configurable | signed checkpoint, cosigned by witnesses |
| Rekor v1, v2 | v1: promise, then proof; v2: proof at upload | v1: until integrated; v2: none for the caller | the log's key; witnesses planned |
| Schneier and Kelsey | MAC and hash chain per record, key evolves per record | none before the compromise; the record being written is exposed | the first key, committed to a trusted machine |
| Crosby and Wallach | history tree, a signed commitment per event or per batch | none; one per batch when batches are signed | commitments spread to auditors |

Writers, retention, rotation, verification and the end of the log:

| System | Concurrent writers and commit order | Retention | Key rotation | Verification | End of the log cut off |
|---|---|---|---|---|---|
| ADR-0229 | records insert freely; one sealer under an advisory lock writes the seal number onto them | whole seals; a signed purge entry | key id per seal; old keys kept for verifying | on call; reads the whole trail; first finding | not shown unless the newest seal was kept elsewhere |
| SQL Server ledger | hash per transaction; block generation single-threaded | deleting old data not supported | no key | stored procedure against the outside digests; the operator schedules it | the outside digests; a restore shows as a new incarnation |
| Oracle blockchain table | 32 chains per instance; commit latency grows with the rows of a transaction | rows deletable n days after insert, 16 at least | certificates | procedures over rows, or between two signed digests | the signed digest kept outside |
| immudb | its engine orders commits | none: data is never removed | not verified | every verified client operation; an auditor loop | the client's or auditor's state |
| journald FSS | one writer | not verified | the key evolves every interval | `journalctl --verify` with the verification key | not in the manual; files can be deleted [lwn-fss] |
| CloudTrail | not applicable: a service writes | none by the feature | key pair per region; fingerprint in each digest | the customer runs a command; missing and invalid files reported | a digest every hour even without activity; a missing one is reported |
| Certificate Transparency | the log orders entries | none | not read | monitors and auditors, continuously | consistency proofs; a head never older than the merge delay |
| Tessera with witnesses | batches are sequenced | none | not read | a witness checks consistency before it cosigns | a witness never accepts a smaller tree than it saw |
| Schneier and Kelsey | one writer | the log is closed and sent | per record | the trusted machine | noticed at its next contact; a closed log has an end record |

## 8. Assessment

### Where the design matches common practice

- **Batch sealing with a stated window.** The same shape as CloudTrail's digest files, SQL Server ledger's blocks,
  journald's tags and RFC 5848's signature blocks. SQL Server ledger made the same split for the same reason:
  hashing may run in the transaction, chaining runs in one background thread.
- **The window is short.** One minute against 30 seconds (SQL Server ledger), 15 minutes (journald) and an hour
  (CloudTrail).
- **The key is not where the records are.** CloudTrail signs with a key the bucket's owner does not hold; this
  design signs with a key the database does not hold. ADR-0229's rejection of pgcrypto agrees with pgcrypto's own
  documented limits.
- **Membership by seal number, not by a range.** Tessera separates sequenced from integrated for the same reason;
  CloudTrail needs "backfill" digests for log files that arrived late.
- **Retention that stays verifiable.** A signed purge entry is more than most have: SQL Server ledger cannot
  delete, CloudTrail's chain says nothing about deleted old files, and only Oracle and Crosby and Wallach treat
  deletion as part of the scheme.
- **Key id per seal, old keys for verification.** CloudTrail records a key fingerprint per digest in the same way.
- **The rejected chain at insert.** Confirmed as expensive outside an engine: Oracle spreads it over 32 chains per
  instance inside the commit path, and an application-level library takes a lock per stream.

### Where it is weaker than common practice

1. **The outside anchor is a log line.** SQL Server ledger uploads a digest every 30 seconds to immutable storage
   and says why nothing less holds. Oracle tells the operator to keep signed digests outside. immudb ships an
   auditor that keeps the state outside. Certificate Transparency and Tessera have monitors and witnesses.
   Schneier and Kelsey need a trusted machine. Here, the end of the trail can be cut off, or the database rolled
   back to a backup, and verification answers intact unless someone kept a log line and compares by hand.
2. **Verification is a call, not a running check.** Crosby and Wallach's main point is that tamper-evidence is a
   property of the auditing, not of the data structure. Microsoft recommends a schedule, immudb ships a loop,
   AU-9 asks for an alert. The framework ships the verifier and leaves the schedule and the alert to the host.
3. **One symmetric key, on every node.** Whoever can verify can forge. AU-9(3)'s discussion names asymmetric
   signatures because the verifier then needs no secret; CloudTrail, signed syslog and Certificate Transparency
   use them. The seam allows it; the default does not.
4. **Sealing widens what the application's database role may do.** The role needs `UPDATE` on the audit table (to
   write the seal number) and retention needs `DELETE`. SQL Server's append-only ledger tables and Oracle's
   immutable tables refuse both in the engine, and SP 800-92 asks for append-only privileges. Prevention and
   evidence are two layers, and the design currently trades a little of the first for the second.
5. **No heartbeat.** With no records there is no seal, so a quiet hour and an hour whose seals were removed look
   the same. CloudTrail delivers empty digests and Certificate Transparency re-signs its head for this reason.
6. **No forward security.** A key stolen today can re-sign the whole chain. Only journald and the research
   prototypes have this, so it is a gap against the literature more than against products.

### Where the alternatives cost more than they are worth at this scale

- **A chain at insert.** One lock for every audited transaction of the application, to close a window of a
  minute against an attacker who must already be in the database during that minute.
- **A Merkle tree with inclusion proofs.** It pays when a third party must check one record without the others,
  or when a log has millions of entries per head. A seal covers a bounded batch and the verifier reads the
  database.
- **Witnesses, gossip, consensus, enclaves.** They defend against an operator who shows different logs to
  different parties. An application with one operator and one database has no second party to split from; a
  write-once copy of the head gives what matters here.
- **Forward-secure key evolution on a shared database.** See lesson 8.

## 9. What this design can learn

Ranked by value for an application on one PostgreSQL with one to ten nodes. Verdicts are this note's, for the ADR
to accept or refuse.

1. **Publish the newest seal outside the database, and verify against it. Adopt.**
   A seam beside `IAuditSealSigner` (for example `IAuditSealAnchor`) that receives the head (number, time,
   signature) after each seal and returns the newest one it holds; the verifier reports a trail whose head is
   behind the anchor or differs from it. The first implementation writes one small object per seal to the
   application's blob store; the documentation names write-once settings (S3 Object Lock in compliance mode, a
   locked Azure retention policy). Shown by SQL Server ledger, Oracle, immudb's auditor and Chronicle. It closes
   the cut-off end and the rollback to a backup, and it bounds a stolen key: seals already anchored cannot be
   re-signed unnoticed. Cost: one seam, one write per seal that must not block sealing when the store is down
   (report the lag instead), and a documented procedure for a legitimate restore, which will look like a cut
   trail (SQL Server ledger records restores as incarnations for this reason).
2. **Verify on a schedule and raise an alert. Adopt.**
   A background verification with its own interval, a critical log entry and a health signal on a finding, on by
   default when sealing is on. Make it incremental: check the seals made since the last verified head on every
   run and the whole trail less often. Shown by Crosby and Wallach, Microsoft's recommendation, immudb's auditor
   and AU-9. Cost: one more worker per tenant store, and read load that the incremental pass keeps small.
3. **Seal on a heartbeat, and let the worker remember its head. Adopt.**
   Make an empty seal when the newest seal is older than a heartbeat interval (an hour is CloudTrail's choice),
   and have the verifier report gaps between seals longer than that. Have each sealing worker keep the newest head
   it has seen in memory and refuse to continue, with a critical log entry, when the database shows a lower number
   or another signature for the same number: a witness in the sense of the transparency logs, for the price of two
   fields. Shown by CloudTrail, RFC 6962 and the witness protocol. Cost: 24 seal rows a day per quiet tenant
   store at one hour; the memory is lost when every node restarts at once, which lesson 1 covers.
4. **Ship the prevention layer with sealing. Adopt, in part.**
   Put a trigger in the sealing migration stream that rejects an `UPDATE` of an audit record unless it only sets
   `seal_no` from `NULL`, and document the grants: `INSERT` and `UPDATE (seal_no)` for the application role,
   `DELETE` only for the role that runs retention, and a separate owner. The owner and a superuser pass a trigger,
   as ADR-0229 says, so this is prevention against the application role (an injected statement), which is the most
   likely intruder at this scale. Deletes cannot be told apart by a trigger without a flag an intruder could set
   too, so they stay with grants. Shown by SQL Server's append-only ledger tables, Oracle's immutable tables,
   SP 800-92 and AU-9(4). Cost: one trigger, one page section.
5. **A built-in asymmetric signer. Adopt as an option; decide the default after lesson 2.**
   `SignWith` an ECDSA P-256 private key and `VerifyWith` public keys (the algorithm is in the .NET base library;
   not checked against a source for this note). A host that only verifies, and an auditor, then hold no secret,
   and the public key can be published with the anchor. It does not change what a compromised signing node can do.
   Shown by CloudTrail, RFC 5848, Certificate Transparency and AU-9(3). Cost: a second signer and its tests; a
   64-byte signature per seal.
6. **A MAC per record at insert. Defer.**
   It would close the window for a changed record and not for a removed one, which is the easier attack, and a
   removal can only be closed by ordering writers. With a key service behind the signer it needs a network call
   per transaction or a derived local key. Lessons 1 to 4 shrink the same exposure for less: the trigger stops
   the application role from changing a record at all. Schneier and Kelsey and journald show the per-record
   form, both with one writer. Revisit when a host must prove that a record was not changed in its first minute.
7. **A shorter default interval. Reject.**
   One minute is already shorter than every batch-sealing default surveyed except SQL Server ledger's 30 seconds.
   Going to ten seconds costs a lock and a query per tenant store six times as often and helps only against an
   attacker who acts between ten and sixty seconds after a record is written. Keep `Interval` configurable and
   put the comparison on the published page.
8. **Forward-secure key evolution. Reject for the default; possible behind the signer seam.**
   The evolving key is state all nodes must share, so it would rest in the database, wrapped by the configured
   key. Its value depends on the old key being gone, and a database keeps old row versions, write-ahead log and
   backups; the article on journald already notes this weakness for a file system. It also needs a verification
   key kept off every node. Lesson 1 gives the property that matters (a key stolen today cannot rewrite
   yesterday's anchored seals) without erasure, and a key service that never releases its key gives the rest.
9. **A Merkle tree with inclusion proofs. Reject for now.**
   No consumer of a proof exists. The seal's content layout is versioned, so a later layout can make the digest a
   tree root in RFC 6962's form without touching the chain.
10. **An outside timestamp. Defer.**
    An RFC 3161 token over a seal's signature proves when the seal existed under a clock the host does not own.
    It fits as one more anchor implementation after lesson 1, for a host whose regime asks for trusted time.

Lessons 1 to 3 together change the documented limits of ADR-0229: the cut-off end becomes detectable by default,
and a leaked key no longer undoes seals that were anchored. The window before the seal stays, as it does in every
comparable system.

## Could not verify

- **Amazon QLDB.** The end-of-support date and the journal and digest design: AWS's guide pages return 404; only
  the title of an AWS blog post was read.
- **PCI DSS 4.0.1, requirement 10.3.** The standard's host refused the fetch. Secondary pages quote 10.3.4 as
  asking for file-integrity monitoring or change detection on audit logs; this note does not rely on it.
- **ISO/IEC 27001:2022 Annex A 8.15 and ISO/IEC 27002's guidance on it.** Sold, not published.
- **HDS.** The text read is the draft of version 2 notified to the European Commission, not the referential as
  published by decree in 2024, nor version 2.1.
- **Bellare and Yee; Ma and Tsudik; Marson and Poettering.** Papers not opened; described through Crosby and
  Wallach and through the article on journald.
- **syslog-ng secure logging.** Its manual page could not be fetched. Search results describe forward integrity
  with a host key derived from a master key and offline verification; not used above.
- **Teleport audit log.** Its pages could not be read.
- **Kubernetes auditing.** The last tenth of the page was not read.
- **Hibernate Envers.** Only the chapter's contents were read; they list no integrity section.
- **rsyslog's older Guardtime provider, immudb's key rotation, journald's file retention under sealing, Oracle's
  releases after 19c, the baselines that select AU-9(2) to AU-9(4).** Not read.
- **Laravel Chronicle** was read from its package page, not from its source. **auditrum** (a PostgreSQL audit
  package with an optional trigger-based chain) was seen only in a search result.

## Sources

All accessed 2026-12-17.

[ms-ledger-overview]: https://learn.microsoft.com/en-us/sql/relational-databases/security/ledger/ledger-overview
[ms-ledger-db]: https://learn.microsoft.com/en-us/sql/relational-databases/security/ledger/ledger-database-ledger
[ms-ledger-digest]: https://learn.microsoft.com/en-us/sql/relational-databases/security/ledger/ledger-digest-management
[ms-ledger-verify]: https://learn.microsoft.com/en-us/sql/relational-databases/security/ledger/ledger-database-verification
[ms-ledger-limits]: https://learn.microsoft.com/en-us/sql/relational-databases/security/ledger/ledger-limits
[oracle-19c-tables]: https://docs.oracle.com/en/database/oracle/oracle-database/19/admin/managing-tables.html
[immudb-site]: https://immudb.io/
[immudb-readme]: https://github.com/codenotary/immudb
[immudb-auditor]: https://immudb.io/docs/production/auditor/
[acl-overview]: https://learn.microsoft.com/en-us/azure/confidential-ledger/overview
[aws-qldb-eos-blog]: https://aws.amazon.com/jp/blogs/news/migration-from-amazon-qldb
[pg-credereum]: https://github.com/postgrespro/pg_credereum
[pgaudit]: https://github.com/pgaudit/pgaudit
[pg-pgcrypto]: https://www.postgresql.org/docs/current/pgcrypto.html
[pg-privileges]: https://www.postgresql.org/docs/current/ddl-priv.html
[pg-alter-table]: https://www.postgresql.org/docs/current/sql-altertable.html
[journalctl-man]: https://www.freedesktop.org/software/systemd/man/latest/journalctl.html
[journal-format]: https://systemd.io/JOURNAL_FILE_FORMAT/
[journal-auth-src]: https://github.com/systemd/systemd/blob/main/src/shared/journal-authenticate.c
[lwn-fss]: https://lwn.net/Articles/512895/
[ct-intro]: https://docs.aws.amazon.com/awscloudtrail/latest/userguide/cloudtrail-log-file-validation-intro.html
[ct-digest]: https://docs.aws.amazon.com/awscloudtrail/latest/userguide/cloudtrail-log-file-validation-digest-file-structure.html
[ct-cli]: https://docs.aws.amazon.com/awscloudtrail/latest/userguide/cloudtrail-log-file-validation-cli.html
[rfc5848]: https://www.rfc-editor.org/rfc/rfc5848.html
[rsyslog-ksi]: https://docs.rsyslog.com/doc/configuration/modules/sigprov_ksi12.html
[auditd-conf]: https://man7.org/linux/man-pages/man5/auditd.conf.5.html
[auditctl]: https://man7.org/linux/man-pages/man8/auditctl.8.html
[vault-audit]: https://developer.hashicorp.com/vault/docs/audit
[k8s-audit]: https://kubernetes.io/docs/tasks/debug/debug-cluster/audit/
[s3-object-lock]: https://docs.aws.amazon.com/AmazonS3/latest/userguide/object-lock.html
[azure-immutable]: https://learn.microsoft.com/en-us/azure/storage/blobs/immutable-storage-overview
[rfc6962]: https://www.rfc-editor.org/rfc/rfc6962.html
[rfc9162]: https://www.rfc-editor.org/rfc/rfc9162.html
[trillian]: https://github.com/google/trillian
[tessera]: https://github.com/transparency-dev/tessera
[rekor-proto]: https://github.com/sigstore/protobuf-specs/blob/main/protos/sigstore_rekor.proto
[rekor-v2-blog]: https://blog.sigstore.dev/rekor-v2-ga/
[c2sp-witness]: https://github.com/C2SP/C2SP/blob/main/tlog-witness.md
[c2sp-checkpoint]: https://github.com/C2SP/C2SP/blob/main/tlog-checkpoint.md
[sk99]: https://www.schneier.com/wp-content/uploads/2016/02/paper-auditlogs.pdf
[cw09]: https://www.usenix.org/legacy/event/sec09/tech/full_papers/crosby.pdf
[rfc3161]: https://www.rfc-editor.org/rfc/rfc3161.html
[ots]: https://opentimestamps.org/
[paper-trail]: https://github.com/paper-trail-gem/paper_trail
[audited]: https://github.com/collectiveidea/audited
[rails-security]: https://guides.rubyonrails.org/security.html
[django-auditlog]: https://django-auditlog.readthedocs.io/en/latest/usage.html
[laravel-auditing]: https://laravel-auditing.com/guide/audit-resolvers.html
[spatie-activitylog]: https://spatie.be/docs/laravel-activitylog/v4/introduction
[abp-audit]: https://abp.io/docs/latest/framework/infrastructure/audit-logging
[spring-actuator-audit]: https://docs.spring.io/spring-boot/reference/actuator/auditing.html
[carbonite]: https://carbonite.hexdocs.pm/Carbonite.html
[audit-net]: https://github.com/thepirat000/Audit.NET
[odoo-inalterability]: https://www.odoo.com/documentation/18.0/applications/finance/accounting/reporting/data_inalterability.html
[chronicle]: https://packagist.org/packages/laravel-chronicle/core
[nist-800-53r5]: https://nvlpubs.nist.gov/nistpubs/SpecialPublications/NIST.SP.800-53r5.pdf
[nist-800-92]: https://nvlpubs.nist.gov/nistpubs/Legacy/SP/nistspecialpublication800-92.pdf
[nist-800-92r1]: https://csrc.nist.gov/pubs/sp/800/92/r1/ipd
[hipaa-312]: https://www.govinfo.gov/link/cfr/45/164?sectionnum=312&year=mostrecent&link-type=xml
[hds-tris]: https://technical-regulation-information-system.ec.europa.eu/en/notification/25159/text/D/FR
