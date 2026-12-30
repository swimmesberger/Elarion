---
type: Architecture Decision Record
title: "ADR-0303: EF Core is an adapter with a closed list of features"
description: "The SQL session is the one persistence tier. EF Core is an adapter on it whose features are a closed list: what puts a context on the session or gives a table not yet moved the guarantees of a moved one stays, the rest is removed, Identity included. A context on the session begins no transaction of its own, and a repository check and a test hold the list."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T18:00:00Z }
status: stable
---
# ADR-0303: EF Core is an adapter with a closed list of features

- Status: Accepted (implemented 2026-12-28)
- Date: 2026-12-28
- Amended by: [ADR-0327](0327-tenancy-is-a-package-over-stores.md)
  (tenant scoping leaves the list)
- Amends: [ADR-0142](0142-the-sql-session-is-the-unit-of-work.md) (a context's own transactions, one transaction per item on a
  context), [ADR-0223](0223-the-in-memory-integration-bus-takes-part-in-the-sql-session.md) (the interceptor for a context off
  the session), [ADR-0288](0288-identity-has-stores-on-the-sql-session.md) (point 9, the overload with a `DbContext`),
  [ADR-0045](0045-handler-action-audit-trail.md) (change capture),
  [ADR-0087](0087-transaction-scoped-locks-and-one-advisory-key-scheme.md) (advisory locks on a context),
  [ADR-0249](0249-the-bulk-verbs-use-ef-core-s-words-in-a-shape-of-their-own-in-one-package-that-stands-alone.md) (the bulk
  verbs are no longer extended), [ADR-0134](0134-old-migration-designer-files-carry-no-entities.md) (removed)
- Related: [Consolidation](../consolidation.md), section 1;
  [ADR-0145](0145-framework-stores-are-written-once-against-the-sql-session.md) (stores on the session),
  [ADR-0192](0192-db-status-compares-every-ef-core-model-with-the-schema-snapshot.md) (model against snapshot),
  [ADR-0226](0226-postgresql-first-sqlite-second.md) (PostgreSQL first),
  [ADR-0247](0247-ambient-state-needs-a-reason-no-object-can-meet.md) (a closed list the repository check holds), [spec
  0152](../../specs/0152-ef-core-is-an-adapter.md)

## Context

Elarion had two persistence tiers, and every feature had to answer for both. Since ADR-0142 a scope has one unit of work, the
SQL session, and a context enlists in it. Since then every framework store, the row rules, one transaction per item, in-process
events, Identity and the many-row upsert exist on the session. Nothing a usual application needs is left that only EF Core has.

The second tier still costs. About 8,600 lines are EF Core's, without the 3,500 of the bulk verbs. 36 published pages show each
example twice. The glossary says that the two tiers are not mixed, which has been wrong since ADR-0142, and a pattern rule tells
agents to inject the `DbContext`.

An intention does not stop it. The consolidation page proposed a closed list on 2026-12-17. Four days later the adapter got a
new feature, `JsonMember`, because an application asked and nothing said no.

On the other side, eight of the nine applications surveyed on 2026-12-05 keep their data in EF Core. The adapter is how they
move, and they move table by table.

## Decision

1. **The SQL session is the one persistence tier.** A feature is designed, built, tested and documented on it. EF Core is an
   adapter: a context gets what it inherits by being on the session, and the features of the list below. No feature needs an EF
   Core version, and no ADR has to explain why there is none.

2. **What stays has one of two reasons.** Either it puts EF Core on the session or in the migration plan, or it gives a table
   that has not moved yet the guarantee the session gives a table that has. The list:

   | Feature | Reason it stays |
   |---|---|
   | A context on the session: registration, the provider the host names for module contexts, saving before the commit, replay of the session's commit to the application's interceptors, the tenant's row setting, the stale-row answer | it is the adapter |
   | EF Core migrations as steps of the migration plan, the create script of a context, `db status` comparing the model with the schema snapshot | the way off EF Core's migrations, and the guard while a table has two descriptions |
   | Generated `DbSet`s and entity configurations, client-assigned keys | every application on EF Core is built on them |
   | Enums as text, protected columns | the same stored form on both sides of a move; only a `[Flags]` enum differs, which the session stores as a number |
   | Keyset and offset pages of a query, `[Keyset]`, sort maps over entities | the same page contract |
   | Tenant scoping | a table that has not moved keeps its isolation; the session's is built another way |
   | Row rules over entities: `[ResourceFilter]`, composition, the point check, grants, who may see a row | the same access rule |
   | Rules as expressions, `JsonMember` | an application is built on each, and on the session plain SQL does their work |
   | Row locks on an entity | the entity's mapping names the table and key |
   | The bulk verbs | in use, and they need nothing of Elarion |

3. **The rest is removed**, in one release, without a deprecated form:

   | Feature | Instead |
   |---|---|
   | Identity on EF Core: the model, its generator, both directories, `AddElarionIdentity` with a `DbContext` | the stores on the session, which take the tables over in place (point 5) |
   | A context's own transactions (point 4) | `IUnitOfWork.BeginAsync` |
   | `RunEachInTransactionAsync` on a context | the same method on `IUnitOfWork`, with the context on the session |
   | Advisory locks on a context | the same methods on `ISqlSession` |
   | `UseUnenforcedElarionLocks`, which serves EF Core's in-memory provider | a test on a real database |
   | The generic event bus registrations and their interceptor | the registrations without a type argument, with the context on the session |
   | Field-level change capture, `[Audited]`, `[AuditIgnore]` | `IAuditScope.AddChange` |
   | Slim Designer files with their analyzers | schema changes as SQL scripts |
   | `HasElarionJsonStringArray`, `ElarionValueComparers` | EF Core's primitive collections on SQLite; on PostgreSQL, where those are `text[]`, a value converter and comparer of the application's own |

   The common reason is one of four: it served a context off the session, it repeats a method of the session, EF Core or
   Microsoft ships it, or it is something the session does not have. The last keeps an application on EF Core, or is lost
   without a word when its table moves. Change capture is the clearest case: a table that moves to the session stops being
   captured, nothing fails, and the audit trail has a hole. That no surveyed application uses it makes the removal cheap; it is
   not the reason, for none uses row rules over entities either, and those stay because the session has them too.

   Change capture and the slim Designer files go beyond what the consolidation page proposed. The maintainer confirmed both
   removals on 2026-12-28.

4. **A context on the session begins no transaction of its own.** An explicit begin throws and names `IUnitOfWork.BeginAsync`.
   Today it works by accident: the session's statements run in that transaction physically, but the unit of work does not know
   of it, so after-commit work runs and events are delivered before it commits, and a nested command fails with an error of the
   database driver. The transaction `SaveChanges` opens for its own statements outside a unit of work stays.

   A context registered with plain `AddDbContext`, for another database or in a tool, is EF Core's own. Elarion does not see its
   transactions and promises nothing about them.

5. **Identity leaves EF Core first, and completely.** ADR-0288 creates the tables the EF Core model created and adopts them
   where they are, so on PostgreSQL the move is a change of the registration and of the two account types. It is one step with
   the end of EF Core's migrations: on a new database the stores' stream runs before the application's scripts, so the baseline
   script that replaces the EF Core migrations must not create those tables again. An application that stays, for example on
   SQLite, uses Microsoft's `AddEntityFrameworkStores` on `AddElarionIdentity<TUser, TRole>()` with a mapping of its own. An
   entity that references a user maps that table itself, excluded from migrations.

6. **The list is closed, not frozen.** What is on it is tested, documented and fixed, and follows new versions of EF Core and
   its providers. A new member, option, attribute or diagnostic is an extension, and an extension needs a decision record that
   changes the list. When an attribute that both sides read gains a setting, the adapter implements it or refuses it at build
   time; it never ignores it. The bulk verbs follow the same rule. They go when EF Core has its own.

   There is no date for the adapter's end. An entry goes when no application needs it any more.

7. **Nothing outside the adapter knows EF Core or LINQ.** The core packages lose their EF Core references, and the contracts
   that only make sense over `IQueryable` (query authorizers, query sets, the LINQ principal directory, rules as expressions,
   sort maps over entities) belong to the adapter. Two things stay outside and know EF Core by name only: the analyzers that
   read an application's code, which may hold a `DbContext`, and the seams through which the adapter gives the migration plan a
   context's create script and its model. Which packages this makes is not decided here.

8. **The repository holds the rule, in three places**, because each sees what the others do not:

   - `tools/check_repo.py` keeps the list of projects that may reference EF Core or the adapter, in the style of ADR-0247's
     list. It also refuses `IQueryable` and expression trees in packages outside the adapter, and a `DbContext` in the C# code
     of a published page outside a short list of pages.
   - A test compares the adapter's public surface with a committed file. A project check would have let `JsonMember` pass, since
     it came in a project that may use EF Core. This test would have failed, naming this record.
   - `AGENTS.md` and the framework pattern rule state the rule in words. Code review reads only the second.

9. **The published pages show the session only.** The example in two tabs goes. EF Core has a page for the adapter, which opens
   with the list, a page for moving off EF Core, and the pages of the features only it has.

## Consequences

- About 2,700 of the 8,600 lines go, and 360 of the in-process bus, with four packages, four diagnostics (`ELIDN001`, `ELEFC003`
  to `ELEFC005`), and the EF Core assemblies in every host that uses the in-process bus.
- Breaking for an application on EF Core: everything in the table of point 3. Each has a replacement on the main line today,
  except automatic change capture, which becomes a call in the handler. The last release, 0.5.2, has none of these replacements,
  and no release has both sides, so an application changes everything in the table in the upgrade itself; only its tables move
  one by one.
- `Database.EnsureCreated()` and `Database.MigrateAsync()` begin a transaction through EF Core, so on a context on the session
  they are refused as well. The migration plan creates the schema. A test that wants `EnsureCreated` calls it in a unit of work
  or on a context it builds itself.
- A bulk verb outside a unit of work begins its transaction on the connection and hands it to the context, because it knows
  nothing of the session. EF Core's transaction interceptors no longer see that one begin.
- An application that keeps EF Core's migrations gets large Designer files again, until it ends them.
- An application that asks on EF Core who may see a row writes the directory of roles and claims over a mapping of its own. The
  one Elarion had goes with Identity's model.
- A context's unsaved changes are invisible to a statement of the session, as they always were. An application in the middle of
  a move meets this often, so the page about moving says it first.
- Someone who needs a feature on EF Core that is not on the list hears no, or writes the record that changes it. This is the
  intended cost.

## Rejected alternatives

- **Leave everything and stop writing about it.** The features would still have to compile, pass tests and survive a new EF Core
  version, and an application could not tell which of them it may build on.
- **Remove EF Core, or set a date.** Eight applications would have to move everything at once, which nobody does with a running
  system. The adapter is small once it is closed.
- **A release with both sides before the removal.** An application could upgrade first and replace what goes afterwards, at its
  own pace. It would be one more release to make, and one more version in which EF Core has everything. The maintainer decided
  for one release on 2026-12-28.
- **Keep parity.** It is the cost this record ends. Two features were already found built on one side only, one of them losing
  events without an error (ADR-0223).
- **Allow a context's own transaction, and document what it lacks.** What it lacks is silent: events and after-commit work of a
  transaction that then rolls back.
- **Turn a context's begin into a begin of the unit of work.** The `IDbContextTransaction` and the unit of work would both own
  the commit, with different rules for nesting, savepoints and running a command again.
- **Drop the replay and only detach the context.** Shorter by 100 lines, and an application's own `DbTransactionInterceptor`
  would stop being called, with nothing to notice it by.
- **Keep Identity's model as a mapping for reading.** An application needs one or two of the seven tables, and a mapping in the
  model invites a second writer of accounts.
- **Build change capture on the session instead.** It needs the old row of every statement or a trigger per table, for no
  application that asked.
- **Keep the slim Designer files.** They extend EF Core's internal scaffolder and need a port for every major version. The
  problem they solve ends with the migrations.
- **Only a check on project references.** See point 8.
- **Microsoft's public API analyzer for the surface.** Two files per project and target framework, for what one test and one
  file show.
- **The adapter in a repository of its own.** It shares internal contracts with the session, and a change to the session could
  not be tested against it before a release.
