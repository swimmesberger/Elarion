---
type: Architecture Decision Record
title: "ADR-0226: PostgreSQL first, SQLite second"
description: "Elarion is designed for PostgreSQL and uses what it offers; SQLite is a supported second-class database that gets the closest semantics where they are cheap, goes without where they are not, and never shapes, weakens or delays a feature."
status: stable
---
# ADR-0226: PostgreSQL first, SQLite second

- Status: Accepted
- Date: 2026-12-17
- Related: [ADR-0025](0025-distributed-scheduler-coordination.md) (one to ten nodes on one PostgreSQL),
  [ADR-0056](0056-postgres-extensions-posture.md) (extensions are composition),
  [ADR-0060](0060-database-neutral-migration-core.md) (the SQLite provider),
  [ADR-0151](0151-locks-on-the-sql-session-and-on-sqlite.md) (what a lock is on SQLite),
  [ADR-0209](0209-a-module-targets-one-database-or-one-per-part.md) (a module's part per database)

## Context

Elarion supports two databases. The positioning names one, "the one PostgreSQL the application already runs", and
`AGENTS.md` says to design every seam for its strongest intended implementation. Neither says what that means when a
design works on PostgreSQL and not on SQLite.

Without an answer, SQLite turns into an argument. "It has no schemas", "it has no roles" and "this form works on both"
then count against a better design, and the framework drifts towards what both databases can do. That is the lowest
common denominator: PostgreSQL applications, which the framework is for, would pay for a database they do not use.

## Decision

**Elarion is designed for PostgreSQL. SQLite is a second-class database: supported, and never the measure.**

1. **Design for PostgreSQL and use what it has**: schemas and roles, row-level security, triggers, advisory and row
   locks, `SKIP LOCKED`, `LISTEN`/`NOTIFY`, `COPY`, arrays and `jsonb`. The bar is PostgreSQL without extensions
   (ADR-0056).
2. **SQLite never shapes a design.** That SQLite lacks something is no reason to reject, weaken, delay or generalize a
   feature, or to give PostgreSQL applications a setting, an abstraction or a package they would not need otherwise.
3. **A feature ships when it works on PostgreSQL.** Support for SQLite is a separate question, asked afterwards. It is
   added when it is cheap or an application needs it, with the closest semantics SQLite allows, and the page of the
   feature documents the difference. Nobody tracks parity.
4. **Where no close equivalent exists, SQLite goes without**, and the host or the build says so by name. A guarantee is
   never weakened silently: a feature that protects data or access refuses SQLite rather than pretend.
5. **What SQLite does support has to be correct.** Second class means fewer features, not lost data. A bug there is a
   bug.

## Consequences

- A design review asks "is this the best answer on PostgreSQL?". "Does it work on SQLite?" comes later and cannot
  change the first answer.
- The gap between the two databases will grow, and a feature's page has to say so. An application on SQLite gives up
  features, or moves to PostgreSQL when it needs them.
- SQLite keeps its place: one node, edge hosts, a file per tenant, small applications.
- Existing SQLite support stays. Nothing is removed by this decision, and existing features are not reworked for it;
  it applies to new designs and to open proposals. [Consolidation](../consolidation.md) follows it.

## Rejected alternatives

- **Parity: a feature ships when it works on both.** It is the simplest promise to explain, and it makes the weaker
  database the author of every design.
- **Leave it to each feature, as until now.** Each ADR then argues the question again, and the outcome depends on who
  writes it.
- **Drop SQLite.** It would end the question for good. But the provider exists, applications run on it, and under this
  rule it costs little.
