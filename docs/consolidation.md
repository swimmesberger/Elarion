---
type: Concept
title: "Consolidation: persistence, data ownership, packages"
description: "Proposed direction: three places where Elarion grew two or more ways to do one thing (EF Core beside the SQL tier, three forms of data ownership, a package per store), what each costs today, how the target could look, and the order to get there."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-17T12:00:00Z }
status: draft
stale_after: 2027-03-31
---

# Consolidation: persistence, data ownership, packages

Elarion grew fast, and in three places it now has more than one way to do the same thing. This page looks at each:
what exists, what it costs, and how the target could look. It answers the question "what would you do differently
if you built this from scratch", limited to what can still be changed. Nothing here is decided. Each target becomes
an ADR and a spec when it is taken up.

| | Today | Target | Size |
|---|---|---|---|
| 1. Persistence | the SQL tier is the main path, and the two things an application needed that worked only on EF Core are built (1.2) | every feature works on the SQL session first; EF Core is an adapter with a fixed list of features | the two features are done; the rule is open |
| 2. Data ownership | three forms: shared, `[WrittenBy]`, a schema per module | every table has one writing module; a schema is for what must also be private | medium: the existing check learns to read SQL text, then the database holds it |
| 3. Packages | 87 NuGet packages, 13 more than in 0.5.2 | a package exists for a dependency or a different referencer; about 71 | small in code, but it has to happen before the next release |

Two of the targets differ from what one would first propose. "Every module owns a schema" would cost an application
its foreign keys between modules (section 2.3), and "merge the store packages" would switch stores on that nobody
uses (section 3.3).

All three targets are designed for PostgreSQL. What SQLite lacks is no argument here
([ADR-0226](decisions/0226-postgresql-first-sqlite-second.md)).

## 1. One persistence tier, with EF Core as an adapter

> Taken up since: [ADR-0303](decisions/0303-ef-core-is-an-adapter-with-a-closed-list-of-features.md) (accepted) decides the list, with
> [spec 0152](../specs/0152-ef-core-is-an-adapter.md) and its [plan](../specs/0152-ef-core-is-an-adapter.plan.md). It goes further than 1.4 in
> four points: Identity leaves EF Core, because the session has its stores since
> [ADR-0288](decisions/0288-identity-has-stores-on-the-sql-session.md); change capture is removed; the slim Designer files, which
> 1.4 does not name, are removed; and the bulk verbs are no longer extended. The text below is the proposal of 2026-12-17.

### 1.1 What is already one

The hard part is done. Both tiers share the unit of work
([ADR-0142](decisions/0142-the-sql-session-is-the-unit-of-work.md)), every framework store is written once
([ADR-0145](decisions/0145-framework-stores-are-written-once-against-the-sql-session.md)), there is one migration
plan, and the page contracts, the sort grammar and the cursor codec are shared. The published quickstart and
tutorial teach the SQL tier, and no sample uses EF Core.

What remains of EF Core is about 7,100 lines in ten packages and 2,800 lines of generators, beside about 25,400 lines
for the SQL tier. That is not a burden in itself. The cost is the question every new feature has to answer twice.

### 1.2 What still works only on EF Core

| Feature | On EF Core | On the SQL tier |
|---|---|---|
| In-process integration events | delivered after the commit | the same since 2026-12-17; dropped before (below) |
| Rules on rows: `[ResourceFilter]`, `WhereAuthorized`, the point check from the same rule | built, with composition, an inverse and analyzers | built since ([ADR-0287](decisions/0287-a-resource-filter-of-the-sql-tier-is-a-predicate.md)): the same `[ResourceFilter]`, with the inverse for rules that do not ask the caller ([ADR-0292](decisions/0292-a-sql-resource-rule-is-also-read-for-a-principal.md)) (**done**) |
| One transaction per item in a background job | `RunEachInTransactionAsync` on the context | the same on the `IUnitOfWork` (**done**, [ADR-0142](decisions/0142-the-sql-session-is-the-unit-of-work.md), point 5) |
| Queue and log tables of the application | nothing any more | `Elarion.Queues` and `Elarion.Journals`, on both (**done**, [ADR-0275](decisions/0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md)) |
| Field-level change capture | from the change tracker | `IAuditScope.AddChange` by hand; decided, stays ([The SQL tier as the main path](sql-tier.md), 5.2) |
| ASP.NET Core Identity | the Identity model | an EF Core context beside the session; stays (1.4) |

**The first row was a defect, found while this page was written and fixed the same day**
([ADR-0223](decisions/0223-the-in-memory-integration-bus-takes-part-in-the-sql-session.md)). Only EF Core interceptors
emptied the buffer of `Elarion.Messaging.InMemory`, so a host without a context lost every event its unit of work
committed. The outbox of that time was PostgreSQL only, so a SQLite host without EF Core had no integration event bus that
delivered.
The row stays because it shows the cost of two tiers: a feature was built on one of them, nothing failed to compile on
the other, and no test covered it.

**The second row was the largest gap, and is closed.** [The SQL tier as the main path](sql-tier.md) (2.2) proposed a rule
that returns a `SqlStatement`, and left it until an application needs it, because the survey of 5 December counted no
use. [ADR-0107](decisions/0107-a-shared-entity-names-the-module-that-writes-it.md), accepted since, gives authorization
through an owner as a reason why modules join each other's tables, so the need was there: an application with such rules
could not move to the tier the framework recommends without writing each rule by hand in every list and every point
check.

### 1.3 Places that still say otherwise

- `README.md` and the website's first page (`docs/index.mdx`) open with a handler that injects `AppDbContext`.
- `.github/instructions/framework.instructions.md` tells agents that "application handlers inject the concrete
  `DbContext`", and does not say that the SQL session is the default.
- `GLOSSARY.md`, "Host tier", says the two stacks "are not mixed". Since ADR-0142 they are, by design, and
  [Migrations](capabilities/migrations.mdx) describes moving one table at a time.

### 1.4 The target

**One rule: a feature is designed and built on the SQL session. EF Core gets what it inherits by being enlisted in
that session, and nothing else is promised.**

The EF Core adapter is then a closed list:

1. a context on the session's connection and transaction;
2. EF Core migrations as steps of the one plan;
3. the generated `DbSet`s and entity configuration;
4. Identity's model;
5. paging, tenant scoping, row rules and change capture as they are today: kept working and fixed, not extended.

The bulk verbs are the exception
([ADR-0249](decisions/0249-the-bulk-verbs-use-ef-core-s-words-in-a-shape-of-their-own-in-one-package-that-stands-alone.md)): they are useful to any EF
Core application, so they stand alone in a package that needs nothing of Elarion, and are extended.

A new feature needs no EF Core version and no ADR paragraph that explains its absence. There is no removal date: eight
of the nine surveyed applications keep their data in EF Core, and the adapter is how they move, table by table.

**Integration events** already follow the rule: the in-process bus takes part in the session, and a context on the
session needs no interceptor. One interceptor, the generic `AddElarionInMemoryEventBus<TContext>()` and the package's EF
Core dependency remain for a context that runs transactions of its own, off the session. Under the closed list they can
go, and with them the EF Core assemblies in hosts that do not use EF Core. Such a context would then no longer hold its
events until it commits; that host is already outside the one unit of work. Removing them is a breaking change
(section 5).

**Row rules.** Built since
([ADR-0287](decisions/0287-a-resource-filter-of-the-sql-tier-is-a-predicate.md)): the same attribute on a SQL record generates a predicate in SQL instead of an expression tree:

```csharp
// Contact is a [SqlRecord].
[ResourceFilter<Contact>(OwnerProperty = nameof(Contact.OwnerId), BypassPermission = "contacts.manage")]
public sealed partial class ContactAccess;

// The list splices the rule; the point check runs the same rule for one key.
await db.QueryAsync<Contact>($"{Contact.Select} WHERE {ContactAccess.Allows(user, ResourceOperation.Read)} ORDER BY {Contact.SqlColumns.Name}", ct);
```

- A rule the attribute cannot express is SQL the application writes, as a method that returns a `SqlStatement`.
  Combining rules (any of, all of, for a permission) works on statements as it does on expressions.
- A forgotten rule can be reported here, which EF Core never allowed: the build reads the statement's text, so a read
  of a table that has a rule, without the rule, can be a warning.
- What is lost: evaluating a rule in memory, and deriving "who may see this row" from it
  ([ADR-0095](decisions/0095-one-resource-rule-for-list-point-check-and-complement.md)). The second becomes a second
  statement, written when an application needs it.
- Rejected: translating the existing expressions into SQL. It would serve both tiers with one rule, and it is the
  LINQ provider that the tier excludes on purpose.

**One transaction per item** is a method of the unit of work, which the session is, with the semantics
`RunEachInTransactionAsync` has on a context (**done**).
**Leased work** gets no SQL version: queues replace it, and the EF Core package is removed.

**Identity** stays on EF Core. A host that uses it has one small context beside the session. Stores of our own for
ASP.NET Core Identity would be a large surface where a mistake is a security fault, for a gain only NativeAOT hosts
with local accounts would notice.

## 2. One ownership model

### 2.1 What exists

| | Who writes | Who reads | Held by |
|---|---|---|---|
| Shared table (the default) | every module | every module | nothing |
| `[WrittenBy("Clients")]` on a shared type ([ADR-0107](decisions/0107-a-shared-entity-names-the-module-that-writes-it.md)) | one module | every module | an analyzer over C#, warnings |
| `[AppModule(…, Schema = "…")]` ([ADR-0143](decisions/0143-module-migration-streams.md), [ADR-0171](decisions/0171-modules-read-each-other-through-read-surfaces.md), [ADR-0172](decisions/0172-module-boundaries-are-enforced-by-a-role-per-module.md)) | one module | only what the read surface publishes | a scan of SQL text, errors; on PostgreSQL a role per module |

The forms answer two separate questions, who writes and who reads, and only the last one answers both. The middle one
is the weakest exactly where the framework sends people.

### 2.2 The gap in the middle form

`[WrittenBy]` sees C#: a row created or assigned, a row handed to `InsertAsync`. It does not see SQL text, nor a
delete by key. On the SQL tier that is how many writes are written: the surveyed application on the tier has about a
hundred hand-written `UPDATE`s and a hundred `DELETE`s.

The framework already reads SQL text for modules with a schema (`SqlRelationScanner`). Two things keep it from
helping here:

- It finds the owner by the **schema** in the name. A shared table has none of its own.
- It does not resolve an interpolated name. `INSERT INTO {BookedTime.Table}` reaches the scan as a hole. In the
  surveyed application 359 lines name the table that way and 64 write it as text. This weakens `ELMOD021` for modules
  with a schema too; there the PostgreSQL role refuses the write in a migration script and on a host that runs as the
  module, and the build warns `ELMOD035` where the text completes a name (ADR-0248).

### 2.3 Why "a schema for every module" is not the target

It looks like the simplest model: one form, enforced by the database. It costs too much inside one application:

- **Foreign keys.** Under the module roles another module holds only `SELECT` on a read surface, and a foreign key
  cannot use that ([Cross-module communication](concepts/cross-module-communication.mdx)). `booked_time.client_id` in
  the Billing sample references `clients`; with a schema each, the constraint goes and an event has to clean up.
  [Polymorphic references](concepts/polymorphic-references.mdx) says why that trade is bad: the database guarantees
  nothing, and cleanup is eventual.
- **Ceremony.** Every ordinary join across two modules needs a published view first.

Packaged modules pay this because a package cannot know the application's tables. Modules of one application do not
have that problem, and [Solution structure](concepts/solution-structure.mdx) already says that most of them never need
a schema.

### 2.4 The target

**Every table has one writing module. Whether others may read it is a second, separate choice: open inside an
application, published for a packaged module.**

| | Writes | Reads | Foreign keys from others |
|---|---|---|---|
| A module of the application (default) | its writing module | every module | yes |
| A module with a schema: packaged, or private by choice | its module | its read surface | no, by ID |

There is one question to answer for a new table ("who writes it"), and one more only when its data must be hidden or
the module must travel. `[WrittenBy]` stays the spelling of the first, the schema implies it, and no new term is
needed: the glossary already has *writing module*.

**Step A: the check reads SQL.** A `[SqlRecord("clients")]` with `[WrittenBy("Clients")]` gives the build the table's
writer. The scan looks names up in that map besides the schemas, and resolves `{Record.Table}` to the record's table
at build time, since the hole is a member of a type the compiler knows. `ELMOD032` then covers text, declared queries
and deletes by key. The map needs no schema and no snapshot. Resolving the hole also closes the gap in `ELMOD021`.

**Step B: PostgreSQL holds it.** With `UseModuleRoles()`, `db migrate` today grants every module role
`INSERT, UPDATE, DELETE` on every table of the application's schema. With the map it can grant them to the writing
module alone and `SELECT, REFERENCES` to the rest. Framework stores stay writable by all, because every module's
transaction writes them.

A test against PostgreSQL 17 on 2026-12-17 (two tables, two roles, write rights only on the own table) gave:

| As the module that does not write `c` | Result |
|---|---|
| insert a row of its own with a foreign key to `c` | works |
| join `c` | works |
| update `c` | refused |
| `SELECT … FOR UPDATE` or `FOR KEY SHARE` on `c` | refused |
| the writer of `c` deletes a row, `ON DELETE CASCADE` reaches the other module's table | works |

So foreign keys and cascades survive, which is the point of this form. The cost is the fourth row: a module can no
longer lock another module's row. It asks the writer through its contract, or takes an advisory lock.

**Step C: no writer becomes visible.** A SQL record or entity under no module that names no writer is reported, first
as a suggestion, and as a warning in applications created from the template. ADR-0107 rejected a warning for
everyone because it would mark every entity of every existing application; a suggestion does not. A table that
several modules do write suppresses it, with the reason. Raising the level is a later decision, after applications
have lived with it.

The Billing sample shows what adoption costs in a small case: each of its three tables is already written by exactly
one module, so it needs three attributes and no other change. It proves little about a large application.

## 3. Fewer packages

The decision that carries this section out, and is built, is [ADR-0305](decisions/0305-a-package-is-a-battery-and-keeps-its-internals.md) for the
packages and [ADR-0306](decisions/0306-a-reference-makes-a-default-available-and-a-use-registers-it.md) for the gate. It goes
further than the target below: 96 packages, as counted on 2026-12-28, become 62, with the row of each in the
[plan of spec 0154](../specs/0154-fewer-packages-with-closed-internals.plan.md).

### 3.1 What exists

87 NuGet packages; 74 at 0.5.2. 34 of them have at most 500 lines, 58 at most 1,000. Most of the growth is not new
capability: each store moved from an EF Core package to a package named after the database.

A package has a fixed cost whatever its size: a project, a row in the package reference, a registration, a decision
for the reader of the installation page, and a name that is expensive to change after 1.0. The Billing host and its
application project reference 16 Elarion packages between them. The application project references the audit trail's
PostgreSQL package although its code uses only types from `Elarion.Abstractions`.

### 3.2 When a package is justified

1. **It carries a dependency** others should not get: Npgsql, EF Core, the ASP.NET Core framework, the Azure SDK.
   This is [ADR-0017](decisions/0017-dependency-light-core.md), and it is right.
2. **Someone else references it**: a contract assembly, a device, a test project, a library that must not see the rest.

"It is a store" is neither. Of the store packages only `Elarion.Blobs.PostgreSql` carries a dependency. The others need `Elarion.Sql` and
`Elarion.Migrations`, which bring no third-party package. (Three more did until
[ADR-0300](decisions/0300-the-nodes-of-a-host-share-one-channel.md) and [ADR-0301](decisions/0301-cached-results-leave-every-node-with-the-commit.md)
took the cache, the settings and the client events to the one channel between the nodes, which needs none.) The durable jobs branch already follows this rule:
`Elarion.Jobs` holds the battery and its store, for PostgreSQL and SQLite, in one package.

### 3.3 What has to change first: a reference must not switch a store on

Since [ADR-0152](decisions/0152-one-composition-entry-and-generation-on-reference.md) a package registers its default
because it is referenced. Some defaults also ask whether a module uses the capability. Not all do:

| Store | Registered when |
|---|---|
| Audit trail | a handler is `[Auditable]` and the database is PostgreSQL |
| Jobs | the package is referenced and a SQL database is named |
| Idempotency | the package is referenced and the database is PostgreSQL |
| Agent sessions | the same |
| Role leases, resource grants, app passwords, WebDAV, Web Push, settings | the host calls `Add…` |

The outbox, which stood in this table when the page was written, is gone. `Elarion.Messaging.Journals` keeps the events in a journal and delivers them through a queue
([ADR-0275](decisions/0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md)).

Merged as it is, idempotency would give every application a table and a purge worker it did not ask for. So the gate comes first: **a store registers when the application uses it.** The
idempotency capability exists and its default does not read it. The delivery of events needs a new one, recorded for a
type that publishes or consumes integration events, the way `ContractUseGenerator` records a type that injects
`IColumnProtector`. With the gate, a host without a bus is also refused at start with a sentence that names the
handler.

This is worth doing even if no package is ever merged.

### 3.4 The target

**A store lives with its battery. The stores of the batteries in core live in `Elarion.Sql.PostgreSql`, which naming the
database brings.**

| Move | Packages | Change |
|---|---|---|
| Idempotency, the audit trail, role leases and resource grants move into `Elarion.Sql.PostgreSql` | 4 → 0 | −4 |
| `Elarion.Messaging.Outbox` goes; `Elarion.Messaging.Journals` delivers the events on the journal and the queue (**done**, ADR-0275) | 1 → 1 | 0 |
| Agent sessions, app passwords, WebDAV, Web Push and the settings store move into `Elarion.Agents`, `Elarion.AppPasswords`, `Elarion.WebDav`, `Elarion.WebPush`, `Elarion.Settings` | 10 → 5 | −5 |
| `Elarion.EntityFrameworkCore` takes in the unit of work, migrations, change capture and row rules; all need EF Core and nothing more | 5 → 1 | −4 |
| `Elarion.BulkOperations.PostgreSql` goes into `Elarion.EntityFrameworkCore.BulkOperations` ([ADR-0249](decisions/0249-the-bulk-verbs-use-ef-core-s-words-in-a-shape-of-their-own-in-one-package-that-stands-alone.md)) | 2 → 1 | −1 |
| `Elarion.EntityFrameworkCore.LeasedWork` goes, because queues replace it (**done**, ADR-0275) | 1 → 0 | −1 |
| `Elarion.Scheduling.PostgreSql` goes and `Elarion.Jobs` comes, as the jobs branch plans | 1 → 1 | 0 |
| **Total** | 87 → 71 | **−16** |

What stays apart, and why:

- `Elarion.Devices.PostgreSql` stayed apart at first, so that a device written in .NET did not get a database layer. It moved
  into `Elarion.Devices` when devices got a package of their own
  ([ADR-0280](decisions/0280-a-device-is-told-by-rows-over-one-address.md)).
- `Elarion.Actors.PostgreSql` stayed apart at first, so that actors need no database. It went with what was in it, the
  snapshots and the home of an actor
  ([ADR-0309](decisions/0309-an-actor-is-live-memory-of-one-process.md)).
- `Elarion.EntityFrameworkCore.Identity` and `.Design`: each has a dependency of its own.
- `Elarion.EntityFrameworkCore.BulkOperations`: it references no other Elarion package, so that any EF Core
  application can use it.
- Every `*.AspNetCore` package, however small: they carry the ASP.NET Core framework.

Streams, table names, seams and namespaces do not change, so no database notices. All four stores of the first row
refuse any other database today, so their place is the PostgreSQL package.

Rejected:

- **One package for everything.** It breaks ADR-0017.
- **A neutral package for the four stores**, which both database packages reference, so that a store could move to
  SQLite later. PostgreSQL applications would carry a package for the sake of SQLite (ADR-0226).
- **A metapackage over today's packages.** It shortens the host's list and keeps every other cost.
- **One migration stream for all stores.** ADR-0145 rejected it, and the gate makes that reason stronger: an
  application has the tables of the stores it uses.
- **Leaving it.** Possible: 87 packages work. The gate, not the count, is what an application feels.

### 3.5 The timing

Of the packages named in the first two rows and of the outbox, all but `Elarion.Messaging.Outbox` and
`Elarion.Coordination.PostgreSql` were added after 0.5.2 and have never been released. An application changes its references for the next
release in any case, because the EF Core store packages are gone. Merged before it, the change happens once. Merged
after it, it happens twice.

## 4. The order

| | Step | Section | Before the next release? |
|---|---|---|---|
| 1 | README, framework rule, glossary | 1.3 | yes: small, and they teach the wrong default |
| 2 | Stores register by use | 3.3 | yes: step 3 needs it |
| 3 | Merge the packages | 3.4 | yes, or not for a long time |
| 4 | The writer check reads SQL text | 2.4, A | no: additive |
| 5 | Row rules on the SQL tier | 1.4 | done |
| 6 | Write grants per table | 2.4, B | no: needs step 4 |
| 7 | One transaction per item on the session | 1.4 | done |
| 8 | Report a table without a writer | 2.4, C | no: last, after step 4 has been used |

Steps 1, 2 and 4 are worth doing whatever is decided about the rest. Delivery of in-process integration events without
EF Core was the first step of this list and is done (ADR-0223).

## 5. Open questions

For the author, with the answer this page would give:

- **Does EF Core become a closed list?** Yes. It is the decision that stops the double work; everything else in
  section 1 is a gap to close.
- **Does the in-process bus drop EF Core?** Yes, if EF Core becomes a closed list, and then before the next release,
  with the other breaking changes.
- **Is the package merge worth a breaking rename for `Elarion.Coordination.PostgreSql` and the EF Core packages?** Yes, if it lands before the next release. Otherwise only the gate.
- **May a module lock another module's row?** Under step B it may not. If applications need it, the alternative is to
  grant `UPDATE` on one column kept for this: in the same test PostgreSQL then allowed `FOR UPDATE` and still refused
  an update of any other column.

## 6. What this page did not verify

- The applications built on the framework were not read again. Numbers about them are those of the survey of
  5 December in [The SQL tier as the main path](sql-tier.md), section 5, and they are text matches.
- The `[ResourceFilter]` sketch in 1.4 is a shape, not a spike. How rules compose as statements, and how reliably a
  missing one can be reported, has to be shown first.
- The grants of step B were tested with two tables and plain SQL, not with Elarion's migration runner or its stores.
- The package table was derived from project references. No package was merged to see what breaks.
- The jobs branch was read while it was being written; its package layout may still change.

## Sources

- The code and project files under `src/` and `samples/` at `f656b601`, and the tag `v0.5.2`, read on 2026-12-17.
  Section 1 follows the event delivery fix in `ab784b87`. Lines are counted over `.cs` files without
  build output, comments included
- A probe run on 2026-12-17, not kept in the repository: write grants per table on PostgreSQL 17 (2.4). The loss of
  in-process events (1.2) is kept as the regression tests of ADR-0223
- [The SQL tier as the main path](sql-tier.md), sections 2.2 and 5; [Next generation](next-gen.md), decisions 7, 12
  and 14; [Packaged modules](packaged-modules.md), sections 5 and 6;
  [Framework review, December 2026](framework-review-2026-12.md), points 6 and 7
- [ADR-0007](decisions/0007-data-is-platform-module-as-plugin.md),
  [ADR-0017](decisions/0017-dependency-light-core.md),
  [ADR-0107](decisions/0107-a-shared-entity-names-the-module-that-writes-it.md),
  [ADR-0145](decisions/0145-framework-stores-are-written-once-against-the-sql-session.md),
  [ADR-0152](decisions/0152-one-composition-entry-and-generation-on-reference.md),
  [ADR-0171](decisions/0171-modules-read-each-other-through-read-surfaces.md),
  [ADR-0172](decisions/0172-module-boundaries-are-enforced-by-a-role-per-module.md),
  [ADR-0182](decisions/0182-the-read-scan-resolves-a-name-without-a-schema-as-the-application-would.md),
  [ADR-0223](decisions/0223-the-in-memory-integration-bus-takes-part-in-the-sql-session.md)
- The branch `feat/durable-jobs-store` (specs 0068 and 0069), read on 2026-12-17, not merged
