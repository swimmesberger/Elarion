---
type: Specification
title: "Spec 0164: reading the audit trail"
description: "What a person needs to answer questions with the audit trail: an opt-in module that finds what happened to a record, what a person did and what happened in a time, shows one entry with its changes and its seal, and exports a range; entries that name their tenant, reads that are recorded themselves, a page, and the links and the search that lead from any page to a record's entries and back."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T19:00:00Z }
status: stable
---
# Spec 0164: reading the audit trail

## Intent

[Auditing](../docs/concepts/auditing.mdx) is the baseline: a handler marked `[Auditable]` leaves an entry with who did
what to which record, when and with what outcome, and a host can seal the trail so that a later change shows. Nothing
reads it. Each application writes a statement over the table, and on a database that tenants share none can write it
correctly, because an entry does not say in which tenant it was made. After this change a host that names the module
`AuditTrail` answers the questions the trail is kept for: what happened to this record, what did this person do, what
happened yesterday evening. An entry names its tenant, a tenant's administrator sees that tenant's entries, and whoever
reads the trail leaves an entry too. The page links to the records an entry names, and other pages link to a record's
entries. An application reads the trail through the same contract for a history tab of its own.

```csharp
[assembly: OptInModules("AuditTrail")]

elarion.UseAuthorization(grants => grants
    .Grant("auditor", ElarionPermissionSets.AuditTrail.Operate)    // look and export
    .Grant("support", AuditTrailModule.List));                     // who and when, without the changed values
```

```csharp
// The history tab of an invoice, guarded by the application's own permission.
[Operation("invoices.history")]
public sealed class InvoiceHistoryHandler(IAuditTrailReader trail) : IHandler<InvoiceHistory, Result<AuditTrailPage>> {
    public async ValueTask<Result<AuditTrailPage>> HandleAsync(InvoiceHistory query, CancellationToken ct) =>
        await trail.ListAsync(new AuditTrailFilter { Resource = "invoices", ResourceId = query.Id }, query.Page, ct);
}
```

## User scenarios

### What happened to this record (P1)

- **Given** an invoice that was created, changed twice and sent, **when** an auditor calls `auditTrail.list` with the
  resource `invoices` and its id, **then** the answer holds the four entries, newest first, each with time, action,
  person, outcome and record, whatever their age.
- **Given** a line of the invoice that was deleted with the invoice named as its parent, **when** the same call is made,
  **then** that entry is among them.
- **Given** one of the entries, **when** the auditor calls `auditTrail.get`, **then** the answer also holds each changed
  field with the value before and after, the details, and the trace id.

### What did this person do (P1)

- **Given** a person with four hundred entries, **when** an auditor lists the entries of the person, **then** they get them
  newest first, a page at a time, without a gap or a repeated entry while new ones are written.
- **Given** a person's attempts that were refused, **when** the auditor filters by the outcome "denied", **then** they see
  those alone.
- **Given** a host with a people directory, **when** the page shows an entry, **then** it shows the person's name; without
  a directory, or for a person it does not know, it shows the id.

### What happened yesterday evening (P1)

- **Given** a time from 18:00 to 23:00, **when** an auditor lists it, **then** the answer holds the entries of that time and
  no other.
- **Given** no record, person, trace or time, **when** the list is read, **then** it covers the last thirty days, and the
  answer and the page say so.
- **Given** a trace id from an error message, **when** the auditor enters it without a time, **then** they see every entry
  of that call and of the work it started.

### Who may read it (P1)

- **Given** a host that references the audit trail and does not name the module, **when** it starts, **then** it has no
  operation, permission or page for it, and recording works as before.
- **Given** a host that names it, **when** a person without a grant calls any operation, **then** the call is refused, and
  the refusal is an entry.
- **Given** a person who holds `auditTrail.list` and not `auditTrail.get`, **when** they read the trail, **then** they see
  who did what and when, and no value that was changed.
- **Given** a person who holds `auditTrail:read`, **when** they open the page, **then** no export is offered, and a call of
  the export is refused.
- **Given** an auditor who lists a colleague's entries, opens one and exports a month, **when** somebody asks who read the
  trail, **then** it holds an entry for each of the three with the filter that was used, and the page says that it hides
  such entries until they are asked for.

### Tenants (P1)

- **Given** a database that tenants share and entries of `north` and `south`, **when** an administrator in `north` lists,
  opens or exports, **then** they see the entries made in `north` alone; the id of an entry of `south` is answered as not
  found.
- **Given** entries made in no tenant and entries from before the trail kept the tenant, **when** a caller in `north`
  lists, **then** they are not in the answer; a caller in no tenant who may read all tenants sees them.
- **Given** a person who holds `auditTrail:operate` and whose sign-in names no tenant or two, **when** they list, open or
  export, **then** the call is refused with a sentence that says why, and the refusal is an entry; the same person in
  `north` sees the entries of `north`.
- **Given** a person who also holds `auditTrail.allTenants`, **when** they do the same in no tenant, **then** they see the
  entries of every tenant.
- **Given** a host without tenants, **when** a person with `auditTrail:operate` lists, **then** they see the whole trail.
- **Given** an application's handler that reads the trail in no tenant, **when** it did not declare that it spans every
  tenant, **then** the read fails and answers no entry.
- **Given** a store per tenant, **when** a caller in `north` lists, **then** they see the trail of that store.
- **Given** a store per tenant, **when** an operator in no tenant blocks a device, **then** the block succeeds and leaves
  an entry, and a caller in no tenant who lists the trail sees it.
- **Given** a store per tenant, **when** a call is refused in a tenant nobody provisioned or in a suspended one, **then** a
  caller in no tenant sees its entry, with the tenant's name.

### A trail without entries (P2)

- **Given** a new application whose trail is empty, **when** the page is opened, **then** it says that nothing has been
  recorded yet and what makes an operation leave an entry.
- **Given** a filter that nothing matches, **when** the list is shown, **then** the page names the time it looked at and
  offers to look further back.
- **Given** a tenant without entries on a shared database with millions of others, **when** its administrator opens the
  page, **then** the empty answer comes as fast as a full one.

### Whether it can be trusted (P2)

- **Given** a sealed trail, **when** an entry is opened, **then** the page says whether its seal holds, the number and the
  time of the seal, or that the entry waits for the next one.
- **Given** an entry that was changed in the database after its seal, **when** it is opened, **then** the page says that
  the seal does not hold.
- **Given** a sealed trail, **when** a caller in no tenant opens the page, **then** it shows when the last seal was made and
  how many entries wait, so that a trail that stopped sealing is noticed.
- **Given** a trail that is not sealed, **when** it is shown, **then** the page says so once and claims nothing.
- **Given** a deployment in which a node of the build before still seals entries that name a tenant, **when** a node of this
  build verifies the trail, **then** it holds, and the answer counts the entries whose tenant no seal covers.

### An auditor takes a range away (P2)

- **Given** a month with two hundred thousand entries, **when** an auditor exports it, **then** they receive one CSV file
  with an entry per line and its changes, and the application's memory does not grow with the number of entries.
- **Given** a changed value that begins with `=`, or that has a `=` after a semicolon or a line break, **when** the file is
  opened in a spreadsheet, whether it splits at the comma or at the semicolon, **then** nothing is run as a formula.
- **Given** an export without a time range, **when** it is asked for, **then** it is refused with a sentence that says so.

### From a record to its entries and back (P2)

- **Given** a job's page and a person who may read the trail, **when** they open it, **then** it links to the entries of the
  job and to the entries of the same trace.
- **Given** an entry whose resource has a page the person may open, **when** the entry is shown, **then** its record is a
  link to that page; otherwise it is the id as text.
- **Given** an application's own detail page that places the shared component, **when** a person who may read the trail
  opens it, **then** it links to the entries of that record.
- **Given** the id of a job, a workflow run or a trace, **when** a person types it into the application's search, **then**
  the hits lead to the pages that show it, and only to those the person may open.

## Requirements

### Entries

- **FR-001**: An entry MUST keep the tenant in force when it was made, and none in no tenant or in the system scope.
- **FR-002**: Under a store per tenant an audited call in no tenant MUST NOT fail for lack of a tenant's trail and MUST
  leave its entry in the application's own store, where retention and sealing MUST also run. A call that fails or is refused
  in a tenant whose store is not served MUST leave its entry there too, with the tenant.
- **FR-003**: A new seal MUST cover the tenant of its entries, and every seal made before this change MUST verify as
  before.

### The module

- **FR-004**: `Elarion.Auditing.PostgreSql` MUST declare the module `AuditTrail` as opt-in, with the operations
  `auditTrail.list`, `auditTrail.get`, `auditTrail.status` and `auditTrail.export`.
- **FR-005**: Every operation MUST require the permission of its name; the set `read` MUST hold the first three, and
  `operate` all four. Neither MUST hold `auditTrail.allTenants` (FR-023), which is in the set `readAllTenants`.
- **FR-006**: No operation MUST change or delete an entry.
- **FR-007**: The operations MUST NOT be offered to an agent of the application, and the export MUST be served as an HTTP
  route only.
- **FR-008**: A call of `auditTrail.list`, `auditTrail.get` or `auditTrail.export` MUST leave an entry that names the
  filter or the entry that was read.

### Finding

- **FR-009**: `auditTrail.list` MUST take a filter of resource and id, person, time from and before, action, outcome and
  trace id, whose parts narrow each other, and MUST answer the matching entries newest first, a page at a time.
- **FR-010**: A filter by resource and id MUST also match the entries that name the record as their parent.
- **FR-011**: The action MUST match one operation, or with a trailing dot every operation that begins with it.
- **FR-012**: A list without a time that names neither a resource with an id nor a person nor a trace MUST cover the last
  thirty days, and every answer MUST say from when on it looked.
- **FR-013**: The list MUST leave out the entries that reading the trail made, unless the filter asks for them, and the
  answer MUST say that it did.
- **FR-014**: An item of the list MUST hold no changed value and no detail, and MUST say how many fields were changed.
- **FR-015**: `auditTrail.get` MUST answer one entry with its changes, details, trace id, outcome with error kind, and
  the state of its seal.
- **FR-016**: Two pages of one list MUST neither repeat nor skip an entry that existed when the first was read.

### Trust

- **FR-017**: The state of a seal MUST be one of: the trail is not sealed, the entry waits for a seal, the seal holds, the
  seal does not hold.
- **FR-018**: `auditTrail.status` MUST answer whether the trail is sealed, how long entries are kept, and, for a caller
  who sees the whole trail, the time of the oldest entry, the number and time of the newest seal, and the number and age
  of the entries that wait.

### Export

- **FR-019**: `auditTrail.export` MUST take the list's filter with a time range of at most 366 days and answer one CSV
  file, oldest first, with the changes and details of each entry. It leaves nothing out: the entries that reading the trail made
  are in it.
- **FR-020**: The export MUST be written as it is read, and a failure on the way MUST NOT look like a complete file.
- **FR-021**: A text that a spreadsheet would run as a formula MUST be written so that it does not, also in a spreadsheet
  that splits the file at the semicolon. The changes and the details MUST stay JSON that a parser reads as the same values.

### Tenants

- **FR-022**: A caller in a tenant MUST see the entries of that tenant and no other in every operation, and
  `auditTrail.get` MUST answer the id of another entry as not found.
- **FR-023**: In a host with tenants, a caller in no tenant MUST see every entry of the store they are on when they hold
  `auditTrail.allTenants`, and MUST be refused by the list, the entry and the export otherwise; the state of the trail is then
  the one a tenant gets. The system scope, which code declares, sees every entry of the store. A host without tenants MUST
  NOT ask for the permission.

### Reading in code

- **FR-024**: `IAuditTrailReader` MUST let an application's handler list entries, read one and read the status, with the
  filter of the operations, and MUST check no permission. It MUST answer the entries of the tenant in a tenant and every
  entry in the system scope, and MUST answer no entry in no tenant.
- **FR-025**: A call through `IAuditTrailReader` MUST NOT leave an entry of its own.

### What pages share

- **FR-026**: A user interface module MUST be able to say which of its pages shows a record of a resource, and a shared
  component MUST show a record as a link where such a page exists that the person may open, and as text otherwise.
- **FR-027**: A user interface module MUST be able to say which of its pages shows something about any record or trace, and a
  shared component MUST show those links for a record, an application's own included.
- **FR-028**: A search provider of a module MUST be able to call its module's operations and to name pages relative to
  where the application mounted the module.
- **FR-029**: The operator modules MUST answer the application's search for an exact id, key or trace id, and MUST NOT ask
  the server for a text that cannot be one.
- **FR-030**: The items of all operator modules MUST name one section of the navigation, which the application places and
  names; an item MUST still be shown where the application has no such section.

### The page

- **FR-031**: The module MUST ship a UI package whose page offers the filters of FR-009, presets for the last hour, today,
  yesterday and the last thirty days, an entry's detail, and the export where the person may use it.
- **FR-032**: The filter MUST be part of the page's address, so that a link to a finding can be sent.
- **FR-033**: The page MUST show names of people where the host has a people directory, and labels of an application for
  resources, actions and fields where it provides them.

## Success criteria

- **SC-001**: On a trail with two million entries, each of the three questions of the first stories is answered in under a
  second.
- **SC-002**: No scenario shows a caller in a tenant anything that was recorded in another.
- **SC-003**: An export of a million entries needs no more memory than one of a thousand.
- **SC-004**: From a failed operation's trace id a person reaches the record it concerned in three steps or fewer.

## Out of scope

- Verifying the whole trail on a person's click. It reads every entry; it stays a scheduled job of the application, and
  the page shows the seal of the entry that is open.
- Changing, annotating or deleting an entry, and changing the retention on the page.
- Full-text search in changes and details.
- Alerts on patterns in the trail.
- Hiding single fields from some readers. The page can be split by permission between who and what (FR-014); a field that
  nobody may see is not audited in the first place.
- A trail on another database than PostgreSQL.

## Decisions

- [ADR-0318](../docs/decisions/0318-the-audit-trail-names-the-tenant-and-has-a-reader.md): the tenant, the seal's second
  layout, the reader, and the entry of a call in no tenant.
- [ADR-0317](../docs/decisions/0317-a-battery-s-operator-module-is-opt-in.md): the module is opt-in, and what pages share.
