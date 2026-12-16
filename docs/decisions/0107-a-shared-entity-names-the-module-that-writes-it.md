---
type: Architecture Decision Record
title: "ADR-0107: A shared entity may name the one module that writes it"
description: "A shared-kernel entity names its writing module with [WrittenBy]; an analyzer reports writes from other modules (ELMOD032) and from code under no module (ELMOD033), and lists what it cannot see. A runtime guard is not built, because a flush saves what the context tracks, whoever changed it."
status: stable
---
# ADR-0107: A shared entity may name the one module that writes it

- Status: Accepted (proposed 2026-11-23, re-evaluated and implemented 2026-12-16)
- Date: 2026-12-16
- Related: [ADR-0002](0002-cross-module-communication.md) (`ELMOD002`, the location-based boundary analyzer),
  [ADR-0007](0007-data-is-platform-module-as-plugin.md) (feature modules over a shared data layer),
  [ADR-0008](0008-bounded-contexts-and-the-graduation-path.md) (the mini bounded context),
  [ADR-0140](0140-the-module-model.md) (module membership),
  [ADR-0171](0171-modules-read-each-other-through-read-surfaces.md) and
  [ADR-0172](0172-module-boundaries-are-enforced-by-a-role-per-module.md) (the same rule for a module with a schema),
  [spec 0067](../../specs/0067-one-writer-per-shared-entity.md)

## Context

Elarion knows two kinds of entity ownership, both by location (`ELMOD002`):

- an entity **outside every module** (the shared kernel) is shared: every module may read and write it;
- an entity **inside a module** is that module's: another module may not depend on it at all, and reaches the data
  through a `[ModuleContract]` (the mini bounded context of ADR-0008).

An application with feature modules over one shared data layer wants a third: **every module may read a table, one
module writes it.** Its modules join across tables freely (an e-mail is visible through the contact it is assigned to,
which is a read of the contacts table by the mail module), but "one writer per table" keeps invariants in one place.
In a consuming application a banking module assigned properties of, and added, bank account rows that belong to the
companies module, partly through a static helper under no module, and nothing reported it. Source scans with regular
expressions, the stopgap, miss an object initializer spread over lines, a `with` expression or an `ExecuteUpdate`, and
break on formatting.

Moving the entities into their modules does not fit: every cross-module read would then need a contract, and the
queries that join tables (authorization through an owner, `WhereAuthorizedVia`, `QueryAuthorizers.Via`) would have to
be rewritten as contract calls that cannot join.

Since the proposal, a module that declares a **schema** of its own got this rule: others read its read surface, a write
to it is `ELMOD021`, and PostgreSQL refuses it under the module roles. Modules that **share** the application's schema,
the tier ADR-0007 starts everyone on, still had nothing.

## Decision

1. **`[WrittenBy("Contacts")]` on the entity** (attribute in `Elarion.Abstractions.Modules`) names the module that
   writes it, by the name its `[AppModule]` declares. A derived entity inherits it. Without the attribute nothing
   changes.
2. **`EntityWriterAnalyzer`**, beside `ModuleBoundaryAnalyzer`, with the membership rule of ADR-0140 (module parts and
   contract assemblies included). It reports as a write:
   - creating the entity (`new`, `with`), once, whatever its initializer sets or the creation is handed to;
   - assigning a property or field of it (`=`, `+=`, `??=`, `++`, a deconstruction), and changing a collection a
     member of it holds (`company.Accounts.Add(…)`);
   - `Add`, `Attach`, `Update`, `Remove` and their variants on a `DbContext` or `DbSet<T>`; setting `State` or a value
     through its `EntityEntry`;
   - `ExecuteUpdate`, `ExecuteDelete` and Elarion's `ExecuteInsertAsync` over a query or set of it;
   - the SQL session's `Insert…`, `Update…`, `Upsert…`, `Delete…` and `CopyIn…` extensions that are handed a row of it.
3. **Two diagnostics for the two places.** `ELMOD032` (warning): the code is in another module. `ELMOD033` (warning):
   the code is under no module. The proposal left the second out, "consistent with `ELMOD002`'s location rule". That
   was wrong here: a helper under no module is callable from every module, so leaving it out leaves the rule with a
   door, and it is the door the motivating application used. It has an id of its own, so an application can turn it off.
4. **What counts as the writer's code.** The named module, and the methods of any type whose own `[WrittenBy]` names
   the same module: an entity changes itself and an aggregate its children. Not reported at all: EF Core contexts and
   `IEntityTypeConfiguration<T>` classes under no module (`HasData` creates rows as model data), a query that projects
   into the entity, generated code, and test projects (`IsTestProject`), which arrange rows.
5. **`ELMOD034` (warning)** reports an attribute that names no writer: on a static class, on a type internal to a
   module, on a published type of another module than the named one, or with a name no module carries. The last only
   where modules are visible, in the host and in an assembly that declares modules.
6. **No runtime guard.** See below.

`ELMOD008`, the id the proposal used, was released and retired by ADR-0140, so the ids are new.

## Consequences

- A shared data layer gets "one writer per table" from the framework, at build time, entity by entity.
- The fix of a report is a `[ModuleContract]` of the writer, or an event it reacts to. A deliberate write is suppressed
  where it stands, with a reason.
- **The analyzer is incomplete, and does not claim otherwise.** It does not see:
  - a call to a method of the entity that changes it (`contact.Rename(…)`, `Contact.Open(…)`): it cannot tell it from
    a query method. An entity whose state changes only through its own methods is protected only where it is added or
    removed. The public methods are then the surface its owner offers;
  - SQL text (`ExecuteSql`, `FromSql`, a statement of the SQL session), and a SQL-tier delete by key, which is handed
    no row;
  - `ExecuteUpdate` over a projection to another type, a write through an interface the entity implements, an untyped
    `EntityEntry`, reflection, or a mapper's generated code;
  - an owned or complex type of the entity, unless it carries the attribute itself;
  - an assembly that does not run Elarion's analyzers, such as a kernel project that references only
    `Elarion.Abstractions`.
- The analyzer looks at every creation, assignment and call of the compilation. The answer per type is cached, so a
  compilation in which nothing carries the attribute pays a dictionary lookup each.

## Why there is no runtime guard

The proposal's guard was an EF Core `SaveChanges` interceptor that compares what the change tracker holds as changed
with the module of the running handler. It lacked an ambient "module that runs now", which exists today
(`ModuleCode.Current`, ADR-0172). It still does not fit, for a better reason: **the moment of saving is not the moment
of changing.** One scoped context is shared by everything in the unit of work. When the companies module calls a
contract of the banking module after changing its own row, the callee's joined unit of work flushes the context before
it releases its savepoint, so the companies module's legitimate change is saved while the banking module runs, and the
guard would report it. The reverse hides a real violation: an assignment by the callee that the caller's flush saves.
A guard that blames the wrong module is worse than none. Recording the module at each change would need a hook in the
change tracker's property-level detection, which for plain properties runs only at the save.

What catches the unseen writes at run time is the next step of the model, not a guard: a module that declares its
schema has its tables protected by PostgreSQL itself (ADR-0172).

## Alternatives

- **Keep it in the application** (source-scan tests). Brittle, and each application re-derives it.
- **Module-internal entities with contracts for reads** (ADR-0008's mini bounded context). The sanctioned way to own
  data, but it gives up cross-module joins, which authorization rules over a shared data layer rely on.
- **Widen `ELMOD002`** so module-internal entities may be read across modules but not written. It changes the meaning
  of an existing diagnostic for every application, and "may another module read this" would no longer have one answer.
- **Every shared entity must name a writer** (the [framework review](../framework-review-2026-12.md), point 7). It may
  become the default once applications have lived with the opt-in; it would warn on every entity of every existing one.
- **Report every method call on the entity from outside its writer.** It would report each query method, and the
  entity's public methods are the part its owner chose to offer.
- **Several writers per entity.** Two writers are what the rule removes; what a second module must change goes through
  the first.
