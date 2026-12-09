---
type: Architecture Decision Record
title: "ADR-0182: The read scan resolves a name without a schema as the application would"
description: "The module read scan reports a relation named without a schema too, and resolves it as PostgreSQL resolves it on the application's connection: along a search path the text sets, else in the application's schema the schema snapshot records, else in the one schema of the snapshot that holds a relation of that name; several such schemas are the warning ELMOD030; COPY and the target of a trigger are reads and writes; a name the code completes at run time is never reported."
status: stable
---
# ADR-0182: The read scan resolves a name without a schema as the application would

- Status: Accepted (implemented 2026-12-09)
- Date: 2026-12-09
- Amends: [ADR-0171](0171-modules-read-each-other-through-read-surfaces.md) (what the scan sees)
- Related: [ADR-0172](0172-module-boundaries-are-enforced-by-a-role-per-module.md) (the roles that guard what the scan
  cannot see), [ADR-0150](0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md) (the schema
  snapshot), [spec 0039](../../specs/0039-module-read-surfaces.md)

## Context

ADR-0171 derives what a module reads of another module's schema from its SQL text, and reported only names written
`schema.name`. A statement that names `payments` instead of `billing.payments`, a `COPY billing.payments FROM STDIN`, a
trigger a module's migration script creates on another module's table, all went unreported: the build passed, and
only module roles (ADR-0172), opt-in and PostgreSQL-only, refused them at run time.

A name without a schema means what the connection's `search_path` makes it mean. The framework sets that path only
from the application's `schema:` (the connection string's `Search Path`), never per module: a module's code and its
migration scripts run on the application's one connection. The build does not know the connection string, but the
schema snapshot it reads records the application's schema (`defaultSchema`, the first schema of the path when `db
snapshot` ran) and every table and view of the database.

## Decision

1. **The scan reports names without a schema** after the same keywords as before, when they read like a relation of
   the statement: no keyword, no common table expression or transition table the text declares, no function call
   (`FROM unnest($1)`), and followed by what may follow a relation there (`UPDATE name [alias] SET`, `INSERT INTO name
   (`, `FROM name [alias] WHERE`, a comma, the end). Prose that starts like SQL ("Update payments for the customer")
   names none.
2. **It resolves each as PostgreSQL would for the application,** against the schema snapshot:
   1. along the search path a `SET [LOCAL] search_path`, a `RESET search_path` or a `set_config('search_path', …)`
      earlier in the same text left, else the application's schema (`defaultSchema`, `public` without one); the
      first schema that holds a relation of that name wins;
   2. where none does, the one schema of the snapshot that holds it: the statement can only mean that relation, and
      only a search path the build cannot see (a role's, the connection string's) makes it resolve;
   3. where several do, the name is ambiguous.
   A name the snapshot does not list, a `pg_*` name, and every name in a project without a PostgreSQL snapshot resolve
   to nothing and are not reported. A name that resolves to the application's schema is no module's relation. Any
   other resolved name is checked like the qualified name (`ELMOD020`, `ELMOD021`, `ELMOD022`) and recorded in the
   manifest with its schema, so the host's build checks it as well.
3. **An ambiguous name is the warning `ELMOD030`** when one of the schemas is another module's: the build cannot say
   which relation the statement reads, so it says so and asks for the schema, and attributes the name to no module.
   It stays a warning under `TreatWarningsAsErrors` (`WarningsNotAsErrors` in the package's build file).
4. **`COPY` and triggers are reads and writes.** `COPY name [(columns)] FROM` writes the relation, `COPY name TO` reads
   it; `CREATE`, `DROP` or `ALTER TRIGGER … ON name` writes it, since the trigger hooks its writes. The body of a
   function or a `DO` block is scanned whether dollar-quoted or a string literal.
5. **A name the code completes at run time is never reported.** A name next to a value the code computes (an
   interpolation hole, a concatenated expression, a `{0}` or `%I` placeholder) or with a dot that leads nowhere
   (`billing.` before a computed table) is only part of a name. Dynamic SQL in PL/pgSQL (`EXECUTE format(…)`) is not
   read. Module roles refuse such a read at run time (SQLSTATE `42501`) where the host calls
   `EnforceModuleBoundaries()`.

## Rejected alternatives

- **The module's own schema first.** The framework puts no module's schema on the path, so PostgreSQL never resolves
  there first; a build that did would call a statement that fails at run time correct.
- **Every name without a schema is the application's** (the status quo): misses exactly the read a module makes by
  leaving the schema out.
- **An ambiguous name as an error.** A path the build cannot see may make it correct, and the roles still guard it at
  run time; a warning, which `TreatWarningsAsErrors` makes an error where a project wants that, tells the author
  without blocking a correct build.
- **An ambiguous name attributed to every candidate:** would report reads and writes the statement may not make.
- **Recording names without a schema in the manifest for the host to resolve:** a manifest's reads are qualified, and
  a packaged module that reads another module points `ElarionSqlSchemaSnapshot` at the application's snapshot already
  (ADR-0171), so its own build resolves them.
- **A real SQL parser** ([research](../research/2026-12-08-postgresql-parser-and-analyzer-in-process.md)): native
  code in a generator, and it would not know the search path either.
- **Reading names built at run time** from constants and `nameof`: a value is only known where the build can fold it,
  and a partial answer would read as a complete one.

## Consequences

- A module that reads another module's private table without naming the schema fails its build like one that names
  it, once its project has the application's PostgreSQL snapshot.
- Prose that reads like a statement and names a relation of another module still counts; reword it or qualify the
  name.
- What the scan still does not see: names built at run time, dynamic SQL, DDL on another module's relation other than
  a trigger (`ALTER TABLE`, `CREATE INDEX … ON`), a `.sql` file embedded under a custom `LogicalName`, and a
  name without a schema in a project without a PostgreSQL snapshot. Module roles are the guard for those.
