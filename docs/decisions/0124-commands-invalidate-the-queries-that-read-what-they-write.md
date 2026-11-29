---
type: Architecture Decision Record
title: "ADR-0124: Commands invalidate the queries that read the resources they write"
description: "Every operation has resources, by default its name's prefix up to the last dot; [Reads] on a query and [Writes] on a command add to or replace them, the schema exports declared ones, and the generated client lists, per command, the queries that read a resource it writes, so a mutation invalidates them without a hand-kept method list."
status: draft
---
# ADR-0124: Commands invalidate the queries that read the resources they write

- Status: Proposed (implemented 2026-11-29)
- Date: 2026-11-29
- Related: [ADR-0085](0085-handler-declarations-are-projected-not-copied.md) (handler declarations projected into the
  schema), [ADR-0091](0091-query-sources-and-requery-hints.md) (re-query hints for other callers' writes),
  [ADR-0004](0004-handler-result-caching.md) (server-side cache tags), [ADR-0100](0100-the-schema-exports-constants-presets-and-limits.md)
  (values the schema exports next to a method)

## Context

After a command succeeds, the caller's screens must re-read what it changed. The schema says which methods are queries
(`readOnly`) but nothing about which reads a command makes stale, so each application keeps the lists by hand: one
consuming application has a module per area whose only content is arrays of query method names
(`OUTGOING_INVOICE_QUERIES`, `OUTGOING_INVOICE_LEDGER_QUERIES`, `…_INBOX_QUERIES`), and every mutation hook passes the
union of the ones it touches. A feature that adds a query, or a command that starts touching another area, has to find
and extend those lists; nothing reports a list that misses a query, and the screen just shows stale data.

Two shapes are common in client libraries:

- **The command names the queries it invalidates.** Simple, but it couples every command to every reader: a new query
  must be added to every command that writes what it shows, which is the hand list moved into C#.
- **Tags** (RTK Query's `providesTags`/`invalidatesTags`, TanStack Query's key prefixes used the same way). A query
  declares what it reads, a command what it writes, and the library joins them. Adding a query touches only the query.

The server-side handler cache already uses the second shape (`[Cacheable(tags)]` and `[CacheInvalidate(tags)]`,
ADR-0004). ADR-0091 proposes the server pushing re-query hints when *another* caller's transaction writes an entity a
query declares; it is about writes the caller did not make, and rejected detecting writes at the handler boundary
because many writes run outside the command pipeline. The caller's own command is exactly at that boundary, so this
decision is the complement for the caller's own writes, not an alternative to it.

## Decision

### 1. Every operation has resources

A **resource** is a plain lower-case string naming what an operation reads or writes. Without configuration it is the
operation name's prefix up to the last dot: `invoices.list` reads `invoices`, `invoices.finalise` writes `invoices`,
`invoices.catalog.save` writes `invoices.catalog`; a name without a dot has none. Because the name is usually
`{resource}.{verb}`, most applications get correct invalidation inside an area with no declaration at all, and the
resource names match the plural resource names of `[RequirePermission]`, so authorization and invalidation share one
vocabulary.

### 2. `[Reads]` and `[Writes]`

`ReadsAttribute` and `WritesAttribute` live in `Elarion.Abstractions`, next to `HandlerAttribute`:

```csharp
[Handler("notifications.list"), Reads("invoices.approvals")]         // reads notifications, invoices.approvals
[Handler("invoices.finalise"), Writes("billing.accounts", "notifications")]   // writes invoices + both
[Handler("reports.render"), Writes(IncludeNameResource = false)]     // writes nothing a client shows
```

- They **add** to the name's resource; `IncludeNameResource = false` replaces it.
- A query declares `[Reads]`, any other operation `[Writes]`. The other one on a handler is a warning (`ELRPC015`) and
  ignored: a query writes nothing, and a command's reads do not matter to invalidation.
- They are separate from the cache tags. A cache tag names server cache entries, scoped per tenant or user and
  sometimes per request value; a resource names what a client shows. One handler may declare both.

### 3. The schema exports declared resources

The exporter writes `resources` (ordinal-sorted, the name's resource included unless replaced) for a method whose
handler declares `[Reads]`/`[Writes]`. A method without a declaration exports nothing, and the generated client applies
the same default from the method name. A schema without declarations stays byte-identical, as every earlier per-method
export does.

### 4. The generated client

`rpc-client.ts` gains, for every schema:

- `type RpcResource` — the union of every resource of every method (`never` when there is none), so a resource is a
  checked string in application code;
- `rpcMethodResources` — what each method reads or writes;
- `queriesInvalidatedBy(method)` — the queries that read a resource the method writes, computed at generation time;
- `invalidationKeys(method, { invalidate?, also? })` — those queries as TanStack-shaped keys `[query]`, which match every
  cached call of the query when the application keys queries `[method, params]`; `invalidate: false` opts out, `also`
  adds narrower keys.

The generator emits no TanStack Query hook: the generated client depends on no query library today, and applications
own their hooks. A hook takes the default in one line:

```ts
useMutation({
  mutationFn: (params) => rpc(method, params),
  onSuccess: () => Promise.all(invalidationKeys(method, options).map((queryKey) => queryClient.invalidateQueries({ queryKey }))),
})
```

### 5. A written resource that no query reads is a warning

`ELRPC014` warns when a command declares `[Writes("x")]` and no query of the host reads `x` — usually a typo, since it
invalidates nothing. The check runs where the host's whole method list is known (the module discovery generator, over
the host's own handlers and every referenced module's manifest). A method from a manifest built before resources
existed counts as reading its name's resource, so an old library never causes a false warning. Only declared resources
are checked; a command whose name's resource no query reads (`mail.send`) is normal.

## Consequences

- Inside one area, invalidation works with no declaration. Across areas, the declaration sits at the end that knows
  the fact: a query states what it shows, a command what it changes; neither names the other.
- Every generated client changes once (the new exports), even for a schema without declarations; the schema does not.
- Over-invalidation is the default failure mode: a command invalidates every query of its area, including ones whose
  answer did not change. That is the same trade-off the hand lists made, and a refetch of a mounted query is cheap at
  this tier.
- Invalidation is per method, not per record: `invoices.rename` refetches every cached `invoices.get`, whatever its id.
  `also` adds a narrower key where a caller wants one; resources with parameters are left out on purpose (see below).
- Queries that ADR-0091 would watch should not also be invalidated by mutations once that ships; ADR-0091 says the hint
  is the invalidation. Until then the two do not meet.

## Rejected alternatives

- **The command names the queries (`[Invalidates("invoices.list", …)]`).** It moves the hand list into C#: every new
  reader touches every writer.
- **Reuse the cache tags.** `[Cacheable]` implies a server cache entry with a lifetime, so a query that only wants to be
  invalidated on the client would have to be cached on the server; and cache tags are scoped per tenant or user, which a
  client resource is not.
- **Export the default too.** Writing `resources` for every method makes the client a pure reader, but changes every
  existing schema for a value the client derives from the method name by the same rule.
- **Parameterised resources (`invoice:{id}`).** RTK Query supports them; they need a mapping from a command's params to
  the cached queries' params, which the schema cannot express without a new expression language, and the refetch they
  save is small at this tier.
- **Generate a TanStack Query hook.** It would add a dependency and an opinion about query keys to a client that has
  neither; the helper returns the keys, and the hook stays the application's.
- **Report every written resource no query reads, the default included.** A command in an area without queries
  (`mail.send`) would warn for no fault.

## Worked example: an outgoing-invoice area

A consuming application keeps `outgoing-invoice-queries.ts`:

```ts
export const OUTGOING_INVOICE_QUERIES = [
  'invoices.get', 'invoices.list', 'invoices.listTotals', 'portal.invoices.list',
  'invoices.billableReceivables', 'invoices.catalog.list', 'invoices.approvalHistory', 'invoices.myOpenApprovalCount',
] as const
export const OUTGOING_INVOICE_LEDGER_QUERIES = ['billing.accounts.get', 'billing.accounts.list', 'payments.getAccount', ...OPEN_ITEM_QUERIES] as const
export const OUTGOING_INVOICE_INBOX_QUERIES = ['notifications.shell', 'notifications.list'] as const
// every mutation: useRpcMutation('invoices.bookSkonto', { invalidate: withOutgoingInvoiceQueries(OUTGOING_INVOICE_LEDGER_QUERIES) })
```

With resources, the facts move onto the handlers:

| Handler | Declaration | Resources |
| --- | --- | --- |
| `invoices.get`, `invoices.list`, `invoices.listTotals`, `invoices.billableReceivables`, `invoices.approvalHistory`, `invoices.myOpenApprovalCount` | none | `invoices` |
| `invoices.catalog.list` | `[Reads("invoices")]` | `invoices`, `invoices.catalog` |
| `portal.invoices.list` | `[Reads("invoices")]` | `invoices`, `portal.invoices` |
| `notifications.shell`, `notifications.list` | `[Reads("invoices.approvals")]` | `invoices.approvals`, `notifications` |
| `billing.accounts.get/list`, `payments.getAccount`, the open-item queries | `[Reads("ledger")]` | their area, `ledger` |
| `invoices.createDraft`, `invoices.updateDraft`, `invoices.sendEmail`, `invoices.publishToPortal`, `invoices.markSentByPost`, `invoices.renderDocuments` | `[Writes("invoices.approvals")]` where it moves an approval request, else none | `invoices` (+ `invoices.approvals`) |
| `invoices.catalog.save` | `[Writes("invoices")]` | `invoices`, `invoices.catalog` |
| `invoices.finalise`, `invoices.cancel`, `invoices.correct`, `invoices.bookSkonto` | `[Writes("ledger", "invoices.approvals")]` | `invoices`, `invoices.approvals`, `ledger` |

The hooks lose their lists — `useRpcMutation('invoices.bookSkonto')` invalidates `invalidationKeys('invoices.bookSkonto')`,
which is the eight invoice queries, the two notification queries and the ledger queries — and
`outgoing-invoice-queries.ts` is deleted. A new invoice query is invalidated by every invoice command the day it is
added; a misspelt `[Writes("leger")]` is `ELRPC014` at build time.
