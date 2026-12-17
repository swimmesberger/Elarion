---
okf_version: "0.2"
---
# Project knowledge

* [How this knowledge folder is kept](guide.md) - what lives where, the two kinds of pages under docs/, and the rules for the index and the log.
* [How we work with coding agents](workflow.md) - the process from idea to merge, how much of it a change needs, practices, and which skill does what.
* [Architecture](architecture.md) - how the framework is shaped and why, with the decisions behind it.
* [Packaged modules](packaged-modules.md) - proposed direction: modules that own their data and ship as NuGet and npm packages from a module suite, composed by several applications in their own look; what Elarion must add, in order.
* [Framework review, December 2026](framework-review-2026-12.md) - an outside review at 0.5.1: what to keep, nine changes with their reasons (the ninth on modules as assemblies), and what it did not verify; nothing in it is decided.
* [Next generation](next-gen.md) - proposed direction for the feat/next-gen branch: the host, module, handler and decorator an application writes afterwards, fourteen decisions, the wire in full, and eight slices in build order; backward compatibility is not a goal there.
* [Concurrency control](concurrency.md) - proposed direction: how a command behaves when another runs at the same time becomes something it declares and the framework answers, across the pipeline and both persistence tiers: default answers to a stale row, a serialization failure, a deadlock and a lock timeout, the repeated run of an aborted transaction, versions from the client to the statement, row and advisory locks on both tiers, `[Transaction]` and `[Exclusive]`.
* [The SQL tier as the main path](sql-tier.md) - proposed direction: what an application loses today when it leaves EF Core for the generated SQL tier, measured against what other frameworks chose and against a survey of nine applications built on the framework; nine gaps in build order (among them a store per tenant and archive tables in place of a deleted flag), the answers that follow, and the one invariant of ADR-0058 to reword.
* [Consolidation: persistence, data ownership, packages](consolidation.md) - proposed direction: three places with more than one way to do one thing, what each costs, and a target for each: EF Core as a closed adapter on the SQL session, one writing module per table checked in SQL text and held by PostgreSQL grants, stores that register by use in about 71 packages instead of 87; with the order and what has to happen before the next release.
* [Decisions](decisions/index.md) - the architecture decision records and their format.
* [Glossary](../GLOSSARY.md) - the framework's terms with the words to avoid; at the repository root, where the domain-modeling skills look.
* [Specifications](../specs/README.md) - the spec format; one file per feature next to it.
* [Issue tracker](agents/issue-tracker.md) - where issues, specs and tickets live, for the engineering skills.
* [Domain docs](agents/domain.md) - how the engineering skills read the glossary, the decisions and the specs.
* [Sources](sources/README.md) - raw material stored as received, with a frontmatter envelope.
* [Update log](log.md) - what changed in this folder and why, newest first.

# Research notes

* [Research notes](research/README.md) - syntheses of outside material, each citing its URLs.
* [Change detection for live queries](research/2026-10-25-change-detection-for-live-queries.md) - where frameworks detect that data changed, what each layer misses, and when it publishes; input for ADR-0091.
* [Live dashboards and fan-out](research/2026-10-25-live-dashboards-and-fan-out.md) - how other systems deliver, fan out and throttle live updates over a relational database; input for ADR-0091.
* [Typst in-process concurrency](research/2026-11-18-typst-in-process-concurrency.md) - profiling of Typst compiled in-process under concurrent load, and the upstream fix; input for ADR-0094.
* [XLSX libraries for NativeAOT](research/2026-11-24-xlsx-libraries-for-native-aot.md) - which .NET spreadsheet readers and writers are AOT-compatible and maintained, and where typed row mapping breaks under AOT; input for ADR-0108.
* [CalDAV clients and .NET libraries](research/2026-11-26-caldav-servers-clients-and-dotnet.md) - what iOS, macOS, Thunderbird, DAVx5 and Outlook require of a CalDAV server, the quirks of the servers a client meets, and which .NET libraries fit NativeAOT; input for ADR-0111.
* [iCalendar in .NET](research/2026-11-26-icalendar-libraries-and-producers.md) - which .NET iCalendar libraries work under NativeAOT, how .NET resolves time zones, and what Google, Outlook, Apple and municipal calendars publish; input for ADR-0109.
* [Ical.Net's API evolution](research/2026-11-27-icalnet-api-evolution-lessons.md) - why Ical.Net broke its API in v5 and v6, the bug classes it keeps fixing, and where Elarion.Calendars avoids or is exposed to them.
* [vCard libraries and producers](research/2026-11-26-vcard-libraries-and-producers.md) - which .NET vCard libraries are AOT-safe and safe against hostile uploads, and what Android, Google, Apple, Outlook, Thunderbird and Nextcloud write into .vcf files; input for ADR-0110.
* [CardDAV clients](research/2026-11-27-carddav-clients.md) - how iOS, macOS, Thunderbird, DAVx5 and Evolution discover, sync and present CardDAV address books, which vCard version each asks for and how each treats a read-only address book; input for ADR-0113.
* [DAV conformance suites](research/2026-11-27-dav-conformance-suites.md) - the edge cases of Apple's CalDAVTester, litmus, sabre, Radicale, Xandikos, Cyrus and the DAV clients, ported as Elarion's tests; the faults they found and the answers Elarion pins where those projects disagree.
* [RPC over HTTP, one URL per operation](research/2026-12-05-rpc-over-http-one-url-per-operation.md) - how gRPC, Connect, Twirp, tRPC, Smithy, AIP-136, Slack, Dropbox and Telegram shape URLs, methods, errors, safe calls and batching, the status of the HTTP QUERY method (RFC 10008) and its .NET support, and what MCP requires of its transport; input for decision 13 of the next-generation concept.
* [Concurrency control in other frameworks](research/2026-12-05-concurrency-control-in-other-frameworks.md) - what Rails, Laravel, Django, Ecto, Spring, Hibernate, jOOQ and EF Core and the manuals of PostgreSQL and SQLite document about row and advisory locks, isolation levels, automatic retry, optimistic versions and writes that must name their expected state; input for [Concurrency control](concurrency.md).
* [What jOOQ does around its DSL](research/2026-12-05-what-jooq-does-around-its-dsl.md) - what jOOQ 3.21 offers beside its query DSL (updatable records, optimistic locking, the generator's configuration and workflow, nested collections, plain SQL templating, diagnostics, keyset paging) and what its author argues, with where each contradicts or supports [The SQL tier as the main path](sql-tier.md), ADR-0137 and spec 0010.
* [Schema migration workflows](research/2026-12-06-schema-migration-workflows.md) - what Flyway, Rails, Laravel, Prisma Migrate, Drizzle Kit and EF Core ship for each step from writing a migration to running it in production, how an existing database adopts a tool or leaves an ORM's migrations, which checks run before a migration and where the command runs; input for section 2.6 of [The SQL tier as the main path](sql-tier.md).
* [What a query method answers](research/2026-12-12-what-a-query-method-answers.md) - how Micronaut Data, Room, sqlx, Spring Data and Dapper decide between the rows a statement changed and a value it selects (Micronaut and Room by the SQL's verb), what a single answer does with no row, NULL or several rows, and how projections map by column name and are checked; for the answers of declared queries.
* [PostgreSQL's parser and analyzer in process](research/2026-12-08-postgresql-parser-and-analyzer-in-process.md) - what libpg_query extracts (the raw parser, no analysis) and what its .NET bindings ship, how sqlc and other tools check SQL with their own catalog or a live database, how a real PostgreSQL runs without a container (embedded binaries, pg_tmp, PGlite), and a ranked recommendation for checking described statements earlier; parked, for section 2.3 of [The SQL tier as the main path](sql-tier.md).
* [Data-layer choices in other frameworks](research/2026-12-05-data-layer-choices-in-other-frameworks.md) - what Rails, Laravel, Django, EF Core, Ecto, sqlc, sqlx, Dapper, jOOQ, Prisma and Drizzle chose for schema direction, key statements, related rows, test databases, seeds, SQLite, query files, auditing and the command line, with their reasons; says per decision of the SQL tier page whether the precedents support it.
* [Tenant scoping, authorization defaults, module hooks and declared errors in other frameworks](research/2026-12-05-tenancy-authorization-and-module-hooks-in-other-frameworks.md) - where Rails, Laravel, Django, EF Core and PostgreSQL row-level security enforce a tenant scope, what a fresh application allows without authorization configured, which frameworks keep a per-module registration hook, how a module is switched off, and how typed RPC stacks declare errors; says per decision of the next-generation concept whether the precedents support it.
* [Tamper-evident audit logs](research/2026-12-17-tamper-evident-audit-logs.md) - how SQL Server ledger, Oracle blockchain tables, immudb, journald, CloudTrail, signed syslog, Certificate Transparency, Tessera and Rekor make a log tamper-evident, what the founding papers and NIST, HIPAA and HDS ask for, which application frameworks ship it, and a ranked list of what the sealed audit trail should adopt, defer or reject; input for [ADR-0229](decisions/0229-a-sealed-audit-trail.md).

# Published documentation

* [Introduction](index.mdx) - what Elarion is; the landing page of the documentation website.
* [Why Elarion](why-elarion.mdx) - the problems the framework takes on and the bets it makes.
* [Getting started](getting-started/index.mdx) - installation, quickstart and project structure.
* [Tutorial](tutorial/index.mdx) - one application built step by step.
* [Concepts](concepts/index.mdx) - current behavior and public API of the application model: handlers, modules, authorization, validation, actors.
* [Capabilities](capabilities/index.mdx) - current behavior of the opt-in subsystems: transports, events, persistence, blobs, connections, scheduling.
* [Reference](reference/index.mdx) - attributes, diagnostics, configuration and conventions.
* [Packages](reference/packages.mdx) - the canonical grouped reference of every public package and its dependencies.
