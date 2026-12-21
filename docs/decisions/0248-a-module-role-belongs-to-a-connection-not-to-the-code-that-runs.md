---
type: Architecture Decision Record
title: "ADR-0248: A module role belongs to a connection, not to the code that runs"
description: "The roles a module owns its schema with stay, and db migrate keeps provisioning them; the application no longer switches roles per statement, so ModuleCode, its 25 entries, the contract forwarders and the role statement per transaction are removed. A host of several modules runs with what its modules own, a host can run as one module by a start-up parameter of its connections, and the build warns where it cannot read a relation name."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-21T09:40:00Z }
status: stable
---
# ADR-0248: A module role belongs to a connection, not to the code that runs

- Status: Accepted
- Date: 2026-12-21
- Related: [ADR-0171](0171-modules-read-each-other-through-read-surfaces.md) (read surfaces, and what the build checks),
  [ADR-0182](0182-the-read-scan-resolves-a-name-without-a-schema-as-the-application-would.md) (how the build reads a
  name without a schema),
  [ADR-0190](0190-the-sql-tier-scopes-rows-per-tenant.md) (rows per tenant, whose statement hook stays),
  [ADR-0177](0177-postgresql-16-is-the-minimum.md) (the membership options need PostgreSQL 16),
  [ADR-0226](0226-postgresql-first-sqlite-second.md) (PostgreSQL first),
  [ADR-0247](0247-ambient-state-needs-a-reason-no-object-can-meet.md) (ambient state; this decision removes one of
  the three values it keeps),
  [spec 0089](../../specs/0089-module-roles-without-a-role-switch.md) (what it must do),
  [spec 0039](../../specs/0039-module-read-surfaces.md) (the feature it changes)
- Amends: [ADR-0172](0172-module-boundaries-are-enforced-by-a-role-per-module.md): the roles, their grants and the
  streams that migrate under them stay; that every statement of the application runs under the role of the module
  whose code issues it is withdrawn.
  [ADR-0181](0181-the-module-boundary-stops-accidental-coupling.md): its line stays, the boundary stops accidental
  coupling and is no sandbox; measures 1 to 3 go with the role switch, measure 4 (`ELMOD029`) stays.

## Context

ADR-0172 decided two things, and this record tells them apart.

The first is what `db migrate` does on a host that calls `EnforceModuleBoundaries()`. Every module with a schema gets
a role that owns the module's objects. Each migration stream runs under its module's role. Every other role is granted
`SELECT` on the module's read surface and nothing else in its schema, and `db drop-stream` drops the role with the
schema. This part runs only in `db migrate`. It is four files of 664 lines, and a parameter drives it: the runner
knows which stream it applies.

The second is what the application does while it serves. Every statement runs under the role of the module whose code
issues it. The SQL session cannot know which module that is, so the answer travels on the execution flow: `ModuleCode`,
an `AsyncLocal` whose only reader is the lookup of the role. That takes all of the following.

- 25 places in 21 files enter module code: the handler and the stream pipeline, the event bus, the pump and the outbox
  dispatcher, node timers, actors, durable objects, both connection transports, the route map, the migration runner
  and the seeds. A runtime that forgets its entry runs a module's statements under the application's role, which shows
  as "permission denied" in that module only.
- Every module contract is registered behind a generated forwarder that enters the implementing module on each call.
  A sequence it returns is wrapped so that each step enters again, and a contract the generator cannot forward is a
  warning (`ELSG021`).
- A module's hosted service is wrapped so that its loop inherits the module (ADR-0181, measure 1).
- The SQL session keeps the role of the session, of the transaction and of each savepoint. It sends `SET LOCAL ROLE`
  in a transaction, or `SET ROLE` outside one, whenever the module differs from the role in force: one more round trip
  per transaction for every request of the host. One-shot sessions and transactions do the same, and EF Core commands
  do it through two interceptors.
- ADR-0181 added a warning for a connection a module opens past the session (`ELMOD028`), because that connection runs
  as the login, and a warning at start for a login that skips roles.

Thirteen source files of 1,221 lines exist only for this, next to the role code inside the session types and the
generators. Six test files of 1,673 lines test it, and little else.

What it buys is one thing: the database refuses a read or a write across a module boundary that the build did not
see. ADR-0181 says what the boundary is for. It stops accidental coupling, it is no sandbox, and whatever goes around
it is a warning. The build check has grown since ADR-0172: it reads a name without a schema the way the connection
resolves it (ADR-0182), and it reads `COPY`, triggers and function bodies. What it still does not see in a module's
SQL text is a relation name the code completes at run time, and there it says nothing.

So the purpose is that of a lint, and the mechanism is enforcement in production: a statement per transaction, a
value on the execution flow that 25 places keep right, and a wrapper around every contract. ADR-0247 keeps
`ModuleCode` as one of three ambient values only because the session has no other way to learn the module.

The refusal is needed where a module is written. A statement that crosses a boundary is a defect of the module's
code, and its author learns of it from a test that runs the statement. In production the same refusal is a failed
request for a defect that already shipped.

## Decision

1. **The roles stay.** A module with a schema has its role, the role owns the module's objects, its stream runs under
   it, and the other roles read its surface. `db migrate` provisions all of it and `db drop-stream` removes it, as
   ADR-0172 decided. The names of the roles do not change, so a migrated database keeps its roles. A migration script
   that crosses a boundary is still refused by the database when it runs, also where the build could not read the
   name.

2. **No statement of the application sets a role.** `ModuleCode` is deleted with everything that exists for it: the
   25 entries, the two pipeline stages, the contract forwarders and `ELSG021`, the wrapper around a sequence, the
   wrapper around a hosted service, the metadata on a module's routes, `ISqlSessionRoles`, the role statements and
   the role bookkeeping of the SQL session and of one-shot sessions and transactions, and the check of the login at
   start. `ELMOD028` goes too: its reason was that a connection past the session ran under another role than the
   session, and both now run under the same one. A module contract resolves to its implementation, and a hosted
   service is the service.

3. **The login inherits every role.** `db migrate` grants the login each module's role and the application's with
   `INHERIT TRUE`. A host of several modules therefore runs with what each of its modules owns, as a host without
   module roles does. Between the modules of such a host, the build check is the boundary while it serves.

4. **A host can run as one module.** `UseModuleRoles(roles => roles.RunAs = "Statistics")` gives every connection of
   the application's database that module's role as a start-up parameter of the connection. PostgreSQL then checks
   every statement as though that role had logged in, whatever the login is, and the pool's reset returns a
   connection to its start-up parameters. Nothing switches, so nothing is counted, restored or forgotten. Such a host
   is a module's own test host, the reference host of a packaged module, or a process that serves one module. It
   reads the surfaces it may read, its own schema and the application's schema with the framework's stores; anything
   else is refused with SQLSTATE `42501`. `db migrate` and `db drop-stream` connect as the login on such a host too,
   because they create and drop the roles.

5. **A stream still runs under its role, by parameter.** The migration runner sets the role on the plan's connection
   for the stream it applies, and it needs nothing from the flow for that. A code step that resolves a session of its
   own gets a connection of the application, which in a host of several modules is the login's. What such a step
   creates in the module's schema is handed to the module's role when the stream completes, before the surface is
   granted.

6. **The build says where it cannot read.** A relation name that a module's SQL text completes at run time is warned
   as `ELMOD035`, where the scan is silent today. It is a warning and stays one under `TreatWarningsAsErrors`, as
   `ELMOD029` and `ELMOD030` do: the completed name may well be one of the module's own tables.

7. **The switch is renamed.** `EnforceModuleBoundaries()` becomes `UseModuleRoles()`, because a host of several
   modules no longer enforces anything while it serves. `RolePrefix` keeps its meaning and `RunAs` is new. The old
   name is removed and the changelog says what to write instead.

8. **The statement hook of the session stays for rows per tenant.** `PrepareStatement` and the EF Core interceptors
   that call it also set `elarion.tenant` (ADR-0190). They stay for that and are attached whenever rows per tenant
   are enforced. Today they are attached only on a host that enforces module boundaries as well.

## Consequences

- A request of a host with module roles sends the database what a host without them sends.
- `ModuleCode` leaves the execution flow. Of the three values ADR-0247 keeps, two remain, and both detect a flow that
  waits for itself.
- A runtime that runs a module's code has nothing to remember for the boundary, and a missing entry can no longer
  show as "permission denied" in one module.
- A contract call is a plain call. The instance a consumer resolves is the implementation, and a sequence, a delegate
  or another deferred value no longer runs as whoever calls it later.
- Thirteen source files go, with the role code in the session types and the generators and the tests of both.

What gets weaker, written down:

- **A host of several modules is no longer refused by the database.** A statement that crosses a boundary there is
  found by `ELMOD020` to `ELMOD027` where the build reads the name, by `ELMOD035` where the text shows that it cannot,
  and by a test on a host that runs as the module. SQL that is assembled outside the text the build reads, and that
  no such test runs, is not found.
- **A code migration step with a session of its own is not held to its stream's role** in a host of several modules.
  A statement on the step's own connection is, and so is every script.
- **On a host that runs as a module, a connection that code builds from the connection string is the login's** and
  holds every module's rights. That goes around the framework on purpose, which ADR-0181 leaves open.
- **A test on a host that runs as a module arranges another module's data elsewhere**: through a second host, or
  through a connection of the test's own.
- **A host that runs as a module cannot connect before `db migrate` has created the role.**

An application renames the call, deletes the `ModuleCode.Enter` in a hosted service it registered by hand, and runs
`db migrate` before the new version serves, so that the login inherits the roles; a database with the old memberships
refuses the application its modules' tables.

The decision rests on behaviour of PostgreSQL that its documentation describes: `RESET ROLE` and `RESET ALL`, and
with them the `DISCARD ALL` of the pool's reset, return to a `role` given when the connection started; a statement
is checked "as though the named role were the one that had logged in originally"; and granting a membership again
changes its `INHERIT` option. Before this record was accepted, all three were run with `psql` on PostgreSQL 18.7 and
held, for a superuser login too. The minimum version and the pool of the driver are covered by the tests the plan
names.

Spec 0039 holds the requirements of the feature. Its requirements for the role switch go and those for the roles are
reworded in the change that builds this decision; the plan lists them. If ADR-0247 is accepted as well, its point 5
counts two values, not three.

## Rejected alternatives

- **Keep the role switch.** It buys a refusal in production for a boundary that ADR-0181 calls a guard against
  accidents, and it costs a round trip per transaction, a value on the flow and an entry in every runtime. The
  refusal is kept where it helps, on a host that runs as the module.
- **A session bound to its module, `ISqlSession<TModule>`.** It makes the role explicit and removes the value from
  the flow, and it was the alternative ADR-0247 names. It keeps the statement per transaction and the bookkeeping of
  roles in the session. Every handler and service that takes a session would name its module, a store of the
  framework inside a module's transaction would switch away and back, and code that several modules share would have
  no module to name. It can be added on top of the roles later, should a host of several modules need the refusal.
- **Drop the roles too, and keep the build check alone.** The roles cost little and are driven by a parameter. They
  record in the database which module owns an object, they refuse a migration that crosses a boundary by a name the
  build could not read, they are what `db drop-stream` cleans up by, and a host can only run as a module because the
  role exists.
- **A pool of connections per module in a host of several modules.** Each module's statements would come from a
  connection of its own role. A unit of work is one connection: a contract call inside a transaction would leave the
  transaction, and the framework's stores would not be written with the module's change.
- **Set the role by a statement when a connection is taken.** That is the round trip this decision removes, moved
  from the transaction to the rent, and the session would have to know again when to send it.
- **`ALTER ROLE … SET role` on the login.** It changes the login for every program that uses it, `db migrate` and a
  person's console included. A host option changes one host.
- **A login per module.** Each module would need a password to store and rotate. ADR-0172 rejected it for the roles,
  and nothing here changes that.
- **Keep the role switch as an option beside this.** While one host can turn it on, `ModuleCode`, its entries and the
  forwarders stay for every host, and a new runtime still has to remember its entry.
- **Report `ELMOD035` as an error.** A name completed at run time is legitimate for a module's own tables, a
  partition or a table per period. The build cannot tell those from another module's, so it says what it cannot read
  and leaves the answer to the author.
- **Keep `ELMOD028`.** It warned that a connection past the session ran as the login while the session ran as the
  module. With no switch, both run under the same role.
