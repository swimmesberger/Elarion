---
type: Architecture Decision Record
title: "ADR-0318: The audit trail names the tenant and has a reader"
description: "An audit record keeps the tenant it was made in, in a column of its own that new seals cover through a second seal layout, while old seals verify with the first. IAuditTrailReader reads the trail for the tenant in scope, for the AuditTrail module and for an application's own history views; every tenant's records need the system scope in code and the permission auditTrail.allTenants for a person. Under a store per tenant, a call in no tenant is recorded in the application's own store."
status: stable
---
# ADR-0318: The audit trail names the tenant and has a reader

- Status: Accepted
- Date: 2026-12-28
- Amended by: [ADR-0327](0327-tenancy-is-a-package-over-stores.md)
  (a trail is read by its store; points 1 and 3 are gone, a record has no tenant and a seal one layout)
- Amends: [ADR-0045](0045-handler-action-audit-trail.md) (querying is the application's),
  [ADR-0229](0229-a-sealed-audit-trail.md) (the bytes a seal covers),
  [ADR-0160](0160-a-store-per-tenant-on-the-sql-tier.md) (the audit trail is the tenant's)
- Related: [ADR-0164](0164-the-framework-s-background-work-runs-in-every-store.md),
  [ADR-0224](0224-tenancy-builds-on-jobs.md) (the application's own store),
  [ADR-0317](0317-a-battery-s-operator-module-is-opt-in.md),
  [spec 0164](../../specs/0164-reading-the-audit-trail.md)

## Context

The framework writes the audit trail and never reads it. `AuditLogRow` says that querying and display are the
application's, so each application writes the same statement over a table whose layout is nobody's public contract.
[Spec 0164](../../specs/0164-reading-the-audit-trail.md) gives the trail a page, and three facts are in its way.

- **A record does not say in which tenant it was made.** On a database that several tenants share, nobody can be shown
  their tenant's part of the trail: any page would show one tenant's people to another. An application cannot add it
  either, except in the free details, which no index serves.
- **A seal covers a fixed list of columns.** The digest of ADR-0229 is defined over the columns of its day, and its
  signed content starts with the name of that layout, `elarion.audit.seal/v1`. A new column outside the digest could be
  changed without a trace. One inside it would make every existing seal fail.
- **A call in no tenant has nowhere to go under a store per tenant.** The trail writes through the scope's SQL session,
  which has no database there without a tenant. A denied call logs an error and leaves no record, and a call without a
  transaction does its work and then fails while it is being recorded. A command in a transaction fails before its handler,
  with the trail and without it, because the unit of work asks for a database as well
  ([ADR-0160](0160-a-store-per-tenant-on-the-sql-tier.md) says what it does since). That concerns exactly the operations a page
  adds: devices, releases and tenants belong to the catalog, and an operator works on them in no tenant.

## Decision

1. **An audit record keeps its tenant.** `AuditRecord.TenantId` is the tenant in force when the record is built, `null` in
   no tenant and in the system scope. The table gets the nullable column `tenant_id` and a partial index on
   `(tenant_id, occurred_at_utc)`. Records from before have none, and nobody can tell afterwards which tenant they
   belong to.
2. **A caller in a tenant reads that tenant's records and no other, and nobody reads those of all by having no tenant.** The
   reader answers every record of the store in the system scope, which code declares, and refuses to read in no tenant with
   `TenantScopeViolationException`, as the statements of tenant-scoped rows do. A person in no tenant needs the permission
   `auditTrail.allTenants` beside that of the operation; the operation then declares the system scope for them. A record without
   a tenant is seen there only. The first version answered everything in no tenant, as jobs and devices do. An independent
   review showed what that means here: a person whose sign-in names no tenant, or two, is in no tenant as well, and could read
   and export the changed values of every tenant with a role meant for one.
3. **A second seal layout covers the tenant.** A new seal is signed over `elarion.audit.seal/v2`, and its digest includes
   the tenant. The layout needs no column: its name is part of what is signed, so the verifier checks a seal's signature
   as v2 and then as v1, and the layout whose signature holds says how to digest the records. Changing the layout of a
   seal is forging a signature. The verifier counts the records with a tenant under a v1 seal apart
   (`TenantNotCovered`), which a node of the old build leaves while a deployment runs; it does not call them altered.
4. **`IAuditTrailReader` reads the trail.** It is a contract in `Elarion.Abstractions` with a list by filter and page, one
   record by id, and the state of the trail. It keeps tenants apart by rule 2 and checks no permission: whoever calls it guards their own
   handler, as with `IAppPasswords.ListAllAsync`. The module `AuditTrail` is built on it, and so is an application's
   "History" tab.
5. **The trace id gets an index**, partial on the records that have one. It is the one question the four existing indexes
   cannot answer within a page's time and that a person asks without knowing a time: they have an id from an error
   message.
6. **Under a store per tenant, a call in no tenant is recorded in the application's own store.** The trail has its tables
   there too, with names of their own, as the jobs across tenants have (`elarion_catalog_jobs`), and retention and
   sealing run there as in every store. The record joins the transaction of the catalog session where one is open and
   is written at once otherwise. A caller in no tenant reads that trail, with the permission of rule 2. A call that fails or is refused in a tenant whose
   store is not served, an unknown or a suspended one, is recorded there too, with the tenant's name: whoever tries made-up
   tenants is to be seen.

## Consequences

- What was measured, on PostgreSQL 17 with two million records of one year (539 MB) and 300 tenants: the newest records of
  a small tenant took 814 ms without an index, because the time index is walked past every other tenant's records, and
  under 1 ms with it. A trace id took 226 ms without and 0.1 ms with its index. The lists by record, by person and by
  time are served by the indexes that exist, in under 4 ms. An insert writes the row and five indexes today and seven
  afterwards, each about 40 bytes per record. The timings of inserts on the shared machine were too uneven to quote; the
  write-ahead log showed about one record more per index.
- A filter that no index serves and that matches nothing, an action that never happened, walks the whole time range. The
  operations therefore bound the range (spec 0164).
- A node of the old build that verifies the trail reports the first v2 seal as broken, in a host without tenants too, and
  after a rollback for as long as the seal is kept. No release has the old verifier, so this concerns applications that run a
  build of `main`. The changelog says to pause a scheduled verification during that deployment, and what a rollback means.
- An `IAuditTrail` of an application's own gets a member more on the record it is handed. It has no reader until it
  implements one, and the module `AuditTrail` then refuses to start with a sentence that says so.
- An application that wrote the tenant into the details can stop. Its old records keep it there.

## Rejected alternatives

- **The tenant in the details bag.** The digest covers it already, so no layout changes. It is the application's bag, no
  index serves it, and the rule "a tenant sees its own" would rest on a text inside JSON.
- **A layout column on the seal.** It is readable without trying two layouts. It would also be one more thing in the
  database that whoever forges a seal can write, and it says nothing the signature does not.
- **The second layout only for a seal that holds a record with a tenant.** A host without tenants would never see the false
  alarm of an old node. A tenant that somebody writes into a record sealed under the first layout is then no alteration but
  one more record in `TenantNotCovered`, in every trail and for good, to spare one deployment of a build no release has.
- **Sealing old records again under the new layout.** It would sign today what was written long ago, which is what a seal
  exists to show.
- **A warning on the page instead of a permission for all tenants.** Whoever misses it opens the trail of every tenant, and
  nothing shows it.
- **An empty list for a caller in no tenant.** It reads as "nothing happened", and the person looks for the fault elsewhere.
- **The permission inside `read` or `operate`.** A host would grant it to the auditors of a tenant without a word.
- **Row-level tenancy (`[TenantScoped]`) on the table.** The framework's own predicate is one line. The attribute would
  refuse a write in no tenant, and those records matter.
- **The table as public contract**, with a public record type to query. An application would have every freedom, and every
  change of the layout would break it. The closest existing block, `IAuditTrailVerifier`, reads the whole trail and
  answers one verdict.
- **Refusing audited operations outside a tenant.** It keeps ADR-0160's sentence that the trail is the tenant's, and leaves
  the work on the catalog, the most powerful there is, without a record.
