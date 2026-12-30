---
type: Plan
title: "Plan 0164: reading the audit trail"
description: "How spec 0164 is built: a tenant column with two partial indexes, a second seal layout found by its signature, an application's own store for calls in no tenant, IAuditTrailReader and the opt-in module on it, a streamed CSV route, the record pages, related links and search context in the headless UI package, and the module's page; with the measurements, the test seams, the slices and every file outside this plan that changes."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T19:00:00Z }
status: stable
---
# Plan 0164: reading the audit trail

> Changed by [ADR-0327](../docs/decisions/0327-tenancy-is-a-package-over-stores.md): the tenant column, its index, `AuditRecord.TenantId`,
> the second seal layout and `TenantNotCovered` are gone. Version 4 of `Elarion.Auditing` and version 2 of `Elarion.Auditing.Catalog` drop the
> column. The tests of a changed and of an uncovered tenant went with them.

Needs the opt-in module of [plan 0165](0165-operating-workflows.plan.md), slice 1. Creates
[ADR-0318](../docs/decisions/0318-the-audit-trail-names-the-tenant-and-has-a-reader.md); relies on
[ADR-0317](../docs/decisions/0317-a-battery-s-operator-module-is-opt-in.md),
[ADR-0229](../docs/decisions/0229-a-sealed-audit-trail.md) and
[ADR-0251](../docs/decisions/0251-a-query-is-read-in-batches-through-a-cursor-in-the-callers-transaction.md).

## What was measured

PostgreSQL 17 in a container, two million entries over one year (539 MB, indexes 398 MB), 300 tenants, 5,000 people, one
connection, no parallel workers. Newest page of 51.

| Question | Indexes of today | With the two new ones |
| --- | --- | --- |
| A record, all time | 3 ms (cold) | 0.5 ms |
| A person with four entries, all time | 0.2 ms | 0.1 ms |
| A window of six hours, second page | 0.2 ms | 0.6 ms |
| The newest entries of a small tenant | 814 ms | 0.8 ms |
| A tenant without entries | 396 ms | 0.1 ms |
| A trace id, all time | 226 ms | 0.1 ms |
| The newest denied entries (2 percent of all) | 0.5 ms | not affected |
| An action that never happened, all time | 279 ms | not affected |

The last row is why FR-012 bounds a list that no index narrows. An insert writes about one more record of write-ahead log
per index. The timings of inserts varied fivefold between runs on a machine other sessions used, so they say nothing.

## Decided, and open to change

1. **Every read leaves an entry, paging included** (FR-008). "Who looked at my activity" is a question about the trail that
   only the trail can answer. *Instead:* record the detail and the export only. A list names people and what they did, so
   it is the personal data. The cost is one row per page read; FR-013 keeps them out of the way.
2. **No operation verifies the whole trail.** The verifier reads every entry, and its own remarks keep it off a user's
   request. The detail checks the one seal of its entry: at most 5,000 records by default (`AuditSealOptions.BatchSize`),
   over the index on `seal_no`.
3. **CSV, and one format.** Every tool opens it, it can be written forward-only, and `Elarion.Spreadsheets` would be a new
   dependency of the auditing package. *Instead:* newline-delimited JSON, which keeps the changes structured. An
   application that feeds another system uses `IAuditTrailReader`.
4. **The export is in `Operate`, not in `Read`.** Taking a year of personal data out of the application is another act than
   looking at a page of it.
5. **A list has no total.** Counting the matches of a filter over a year costs more than the page.
6. **Names come from the people directory, which stays optional.** `IPeopleDirectory` is a required port: a module that
   injects it is refused in a host without one. The module resolves it from the provider and shows ids without it.
7. **The defaults are thirty days for a list and 366 days for an export.** Constants, no options.
8. **The operations check `auditTrail.allTenants`, and then declare the system scope for the reader.** The reader has one rule,
   that of every other read of tenants' rows, and an application's own history view cannot answer across tenants by accident.
   *Instead:* the check alone, over a reader that answers everything in no tenant. The application's view would have the
   hole the permission closes.
9. **The permission has a set of its own, `readAllTenants`.** A module puts every permission in a set (`ELAUTH014`). In `read` or
   `operate` it would reach the people of a tenant.

## What changes

### `Elarion.Abstractions`

- `AuditRecord.TenantId`.
- `IAuditTrailReader` with `ListAsync(AuditTrailFilter, IKeysetPageRequest, ct)`, `FindAsync(Guid, ct)` and
  `StatusAsync(ct)`; the records `AuditTrailFilter`, `AuditTrailPage`, `AuditTrailItem`, `AuditTrailEntry`,
  `AuditSealState`, `AuditTrailStatus`.
- `AuditTrailVerification.TenantNotCovered`.

### `Elarion`

- `AuditScope.BuildRecord` sets the tenant from an optional `ITenantContext`: the tenant in force, none in the system scope.

### `Elarion.Auditing`

- Stream version 2, in a transaction: `tenant_id text`, as the other stores keep a tenant. Version 3, outside a transaction:
  `ix_elarion_audit_log_tenant (tenant_id, occurred_at_utc) WHERE tenant_id IS NOT NULL` and `ix_elarion_audit_log_trace
  (correlation_id) WHERE correlation_id IS NOT NULL`, built with `CREATE INDEX CONCURRENTLY`, because the table can be large and
  every audited command writes to it. Two versions, because the runner tries a step again after a lock conflict only when it is
  transactional. Version 3 drops what a build that was cut off left, an index that is not valid, before it builds. A node that
  waited for the migration lock kept such a build from ending; the lock is polled since.
- Two catalog streams: `Elarion.Auditing.Catalog` with `elarion_catalog_audit_log`, and `Elarion.Auditing.Sealing.Catalog`
  with `elarion_catalog_audit_seals` in a host that seals. They are two because sealing may be turned on later. Both are
  registered when the host keeps a store per tenant (`JobsOwnStoreTables` is the model). The statements get their table
  names from a small `AuditTables`, as `JobTables` does.
- `AuditStores` picks the store: the scope's session with a tenant or without a store per tenant; otherwise
  `ISqlOwnStoreSession`, in its transaction where one is open. A scope whose session is on the application's own store, as
  that of a job across tenants is, records there in its own transaction. Retention and sealing run on that store too. A tenant
  whose store is refused, an unknown or a suspended one, has the record of its refused call there, with the tenant's name.
- The tests showed two failures and not one: every transactional command in no tenant was refused before the trail was
  reached, because its unit of work asked for a tenant's store. That is fixed on its own (spec 0033, FR-004).
- `AuditSealContent`: `Digest(records, layout)` and `Signed(entry, layout)`; the sealer writes v2. The verifier asks
  the signer for v2, then v1, and passes the layout to the digest. A golden test keeps the bytes of v1.
- `PostgreSqlAuditTrailReader`. The list is one statement over the filter's index. A record with an id is a `UNION ALL` of the
  resource branch and the parent branch, each with the seek and the limit inside, so both use their index; an entry that
  names itself as its parent is left out of the second. The order is `(occurred_at_utc, id)` descending, one row
  comparison in the seek.
- `Operations/AuditTrailModule.cs` with `OptIn = true` and the four handlers. The reads carry
  `[Auditable(Resource = "auditTrail")]` and put the filter into the details; `auditTrail.get` names the entry's id.
  `IAuditTrail` comes from the same package, so `RequiresTrail` stays true.
- A list row holds the number of the changes and not the changes: `json_array_length` in the statement, `0` for a text that is no
  JSON any more. The reader fills the names of people itself, from the host's `IPeopleDirectory` where there is one, so an
  application's own history has them too.
- The stored JSON keeps the kind of a change as its number, while the wire has the name (a converter of the storage context), so
  no stored or sealed byte changes.
- The export: `[HttpEndpoint("audit-trail/export")]`, `ElarionStreamedFile` over `IAuditTrailReader.ReadAsync`, which is
  `QueryUnbufferedAsync`: nothing else runs on the scope's session while the response is written, so no transaction and no batches
  are needed. One line per entry with the changes as JSON in one column. It leaves nothing out, the reads of the trail included: a
  file that leaves entries out without saying so is no evidence. A cell that starts with `=`, `+`, `-`, `@`, a
  tab or a carriage return gets a leading apostrophe. A spreadsheet in a language with a decimal comma splits at the semicolon and
  then ignores the quotes, so a text also gets an apostrophe after each semicolon, tab and line break, and the JSON columns write
  a semicolon as `\u003b`, which leaves them valid. The response is chunked, so an abort is seen by the client; the
  entry of FR-008 is written before the first byte.
- `AuditLogRow`'s remark that nothing reads the table goes.

### `@swimmesberger/elarion-ui-headless`

- `operationsSection` and `navigationTree(items, sections)`, which puts an item of an unknown section at the top (FR-030).
- `shellRecordPages`, `RecordLink`; `shellRelatedLinks`, `RelatedLinks`. The registry's `paths` handling resolves `to`; the
  placeholders `$resource`, `$id`, `$trace`, `$from` and `$before` are filled and encoded by the components.
- `SearchProvider.search(text, context)` with `context: {signal, transport, can}`. A hit names its module and params as a
  `ShellLink` does, so the shell's navigation resolves its `to` against the mount; the registry stays unaware of hits, which
  it never sees. `useShellSearch(text)` asks every provider, debounced and abortable, and one that fails hides no other.
- Helpers `isId(text)`, `isTraceId(text)` and `unlessMissing(call)` for FR-029, and `create<Name>Client(transport)` beside the
  generated hook, because a provider is no component.
- `createRouterNavigation` hands a query to the router as text values, so an id of digits stays the text it is.

### `src/Elarion.Auditing/web`

`@swimmesberger/elarion-audit-trail`: list with filters in the address, detail, export link, status line, empty states;
contributes the navigation item (`order: 96`), two related links (entries of this record; entries of this trace) and a
search provider for trace ids. Labels: `audit.resource.<name>`, `audit.action.<name>`, `audit.field.<name>`.

### Other modules

- The Jobs, Devices and DeviceUpdates pages name the section, contribute their record page and search provider, and place
  `RelatedLinks` on their detail pages.
- `devices.commands.cancel` names the command as its resource and the device as its parent, so a device's entries hold it.

## Test seams

- The reader and the operations on PostgreSQL through the generated pipeline: one test per acceptance scenario; tenants on
  a shared store, on a store per tenant and in no tenant.
- Sealing: a trail sealed by the build before (a stored fixture of rows and seals) verifies; a changed tenant under v2 is
  found; a v1 seal over rows with a tenant is counted and not called broken.
- A plan test: `EXPLAIN` of each indexed question on a filled table names the expected index.
- The export: a response that ends half way, the formula guard, and that lines reach the response while the trail is still being
  read, which is what keeps its memory from growing with the trail.
- The components against a fake registry and transport.
- `tests/Elarion.AotHost` lists and exports.

## Slices

1. The tenant on the record, the second seal layout, the two indexes. Ships alone, and early: every day without it is a
   day of entries that no tenant can be shown.
2. Calls in no tenant under a store per tenant. A fix; independent of 1.
3. The reader and the module without its page.
4. The shared parts of the headless package, and their use in the three existing modules.
5. The UI package, the export, the page in the Billing sample.

## Needs from others

- **`package-map`**: `Elarion.Auditing` carries a module and a UI package.
- **`ef-adapter`**: the change capture of EF Core entities is gone (ADR-0303), so an entry has the changes its handler adds to
  `IAuditScope` and no others. The page says "no changes were recorded" and never "nothing changed".
- **`mail-webhooks`**: a delivery stores its trace id and contributes a record page, so an entry leads to the mail it caused.
- **`search`**: the application's search asks these providers for exact ids. It is no text index and does not compete with
  one.

## Edits outside this change's documents

| File | Change |
| --- | --- |
| `docs/concepts/auditing.mdx` | The tenant, `IAuditTrailReader`, "the trail never reads the table" goes, the second layout, what an old build sees |
| `docs/capabilities/reading-the-audit-trail.mdx` (new), `meta.json` | The operations, the sets, the page, tenants, export |
| `docs/capabilities/tenant-stores.mdx` | Where a call in no tenant is recorded |
| `docs/concepts/frontend-modules/` | The section, record pages, related links, the search context |
| `docs/reference/packages.mdx`, `attributes.mdx` | The module and the package's new content |
| `CHANGELOG.md` | The columns, `SearchProvider.search`, pausing a scheduled verification during the deployment |
| `.agents/skills/elarion/` | A history tab through `IAuditTrailReader` |
| `samples/Billing` | The page, and the related links on the invoice page |
| `package.json` (workspaces), `ci.yml`, `publish.yml` | The new UI package |
