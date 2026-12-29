---
description: 'Rules for tests and benchmarks'
applyTo: 'tests/**'
---

# Testing

The rules for everything under `tests/`. This file is their source; `AGENTS.md` points here.

- A test that needs code the generators write for an application (a module's registration, a durable object's handle)
  puts that module in `tests/Elarion.Tests.Fixtures`, which `Elarion.Generators` builds as an application's assembly.
  `Elarion.Tests` itself is no application: running the generators on it would report its hand-written registrations.
- Add a regression test for every bug fix. Follow nearby naming/capitalization and avoid
  `Arrange`/`Act`/`Assert` comments.
- Keep tests deterministic. Timing-sensitive tests are appropriate only when concurrency, scheduling, or a
  timing contract is itself under test.
- `ActivityCollector` and `MeterCollector` listen process-wide, and test classes run in parallel: an assertion that
  something is absent, single or counted names what only this test emits (its own handler tag, or a root
  `Activity` it starts and the collected spans' `TraceId`).
- A zero-allocation test measures enough operations and asserts less than one byte per operation, not exactly zero
  bytes: the runtime charges occasional one-off work (tiering, GC bookkeeping) to the measuring thread.
- Generator changes require generator tests, inspectable deterministic output, and the incremental cache test
  described above. Run the affected generator suite after each change.
- Test database behavior against **real PostgreSQL through Testcontainers**, on the SQL session first; a kept feature of
  the EF Core adapter (ADR-0303) is tested on a context that is on the session. Never use EF Core InMemory: it
  diverges from PostgreSQL semantics and produces false confidence. Use Docker-gated fixtures: start a real
  container when Docker is available and **skip**, rather than fail, when it is not. Tag integration tests
  `[Trait("Category", "Integration")]`. `Microsoft.EntityFrameworkCore.InMemory` is deliberately absent from
  `Directory.Packages.props`; do not add it.
- A PostgreSQL fixture takes its databases from `PostgreSqlTestDatabases`, on the one server the fixtures of a run share: a
  container per class costs seconds each, and there are over 200 such classes. A role needs a name of its own there, and a
  query of `pg_stat_activity`, `pg_locks` or `pg_database` asks for `current_database()`. Only a test that stops or
  configures its server, or needs another version, starts a container of its own through `TestContainerLifecycle`.
- Hot-path changes need the relevant benchmark in `tests/Elarion.Benchmarks`; connection, actor, SQL-mapping,
  and bulk-operation claims require measured evidence, not an allocation intuition. TypeScript generator
  changes also require generating a representative schema and NodeNext type-checking emitted client files.
