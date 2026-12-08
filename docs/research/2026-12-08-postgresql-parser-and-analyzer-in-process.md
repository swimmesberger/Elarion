---
type: Research note
title: "PostgreSQL's parser and analyzer in process: libpg_query, parser-plus-catalog checkers and embedded servers"
description: "What libpg_query extracts from PostgreSQL and what its .NET bindings ship, how sqlc and other tools check SQL without (or with) a live database, how a real PostgreSQL can run without a container (PGlite, embedded binaries, pg_tmp), and what each would buy the described statements of the SQL tier; a ranked recommendation."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-08T18:00:00Z }
status: draft
stale_after: 2027-06-30
sources:
  - https://github.com/pganalyze/libpg_query
  - https://raw.githubusercontent.com/pganalyze/libpg_query/18-latest/scripts/extract_source.rb
  - https://github.com/mysticmind/pgsqlparser-dotnet
  - https://github.com/sqlc-dev/sqlc
  - https://docs.sqlc.dev/en/latest/howto/managed-databases.html
  - https://github.com/supabase-community/postgres-language-server
  - https://github.com/electric-sql/pglite
  - https://github.com/zonkyio/embedded-postgres-binaries
  - https://github.com/mysticmind/mysticmind-postgresembed
  - https://github.com/eradman/ephemeralpg
---
# PostgreSQL's parser and analyzer in process

- Date: 2026-12-08
- Status: Research input, parked. No decision; the recommendation at the end is a ranking, not an ADR.
- Question: the SQL tier finds a wrong column name in a fixed-text statement only after `db snapshot` has asked a
  PostgreSQL server to prepare it ([ADR-0159](../decisions/0159-fixed-text-statements-are-described-in-the-schema-snapshot.md),
  [ADR-0176](../decisions/0176-a-row-record-is-written-from-its-statement-s-description.md), section 2.3 of
  [The SQL tier as the main path](../sql-tier.md)). Can PostgreSQL's own parser, extracted into a library and called
  through interop, move that check earlier: into the build, into the IDE, or into a `db snapshot` that needs no
  server? And can a real PostgreSQL run in process instead?
- Method: project READMEs, source files, release pages, package registries (NuGet, npm, Maven Central) and issue
  trackers, read on 2026-12-08. Every fact cites its URL in the section where it is used. **Inference** marks my
  reading where no source states it.

## Summary

1. **libpg_query is PostgreSQL's raw parser only.** Its extraction script copies the code reachable from
   `raw_parser` and blocks every catalog access; parse analysis (`transformStmt`, name and type resolution) is not in
   it. It tells you that a statement is syntactically PostgreSQL and which relations and column references it
   names; it cannot tell you that a column exists or what type it has.
2. **A maintained, AOT-friendly .NET binding exists** (`pgsqlparser`, libpg_query 18.1.0 / PostgreSQL 18.6, eight
   RIDs, `LibraryImport`, `IsAotCompatible`), but it targets net8.0+, ships about 3–4 MB of native code per RID, and
   a Roslyn analyzer runs on netstandard2.0 inside the compiler, where native libraries are an unsupported path.
3. **Every tool that checks names and types without a database rebuilds a catalog and re-implements PostgreSQL's
   analysis, and every one has gaps.** sqlc, the best-known, added a database-backed analyzer because its own
   inference left "a large number of issues"; its open issues are about outer joins, subqueries, `LATERAL`, `CASE`
   and extensions. Most other tools (pgtyped, Prisma TypedSQL, sqlx, pggen, SafeQL) use a live database; the
   Supabase language server uses a snapshot of a live database plus conservative resolution.
4. **A real PostgreSQL runs without Docker today** as a native child process (zonky binaries via
   `MysticMind.PostgresEmbed`, about one second warm; `pg_tmp` on Unix). PGlite (PostgreSQL 19 as WASM) is fast and
   small but needs a JS host; no .NET host exists and the WASI build that would allow one is unmerged.
5. **Recommendation:** no parser in the generator now. Park a conservative name check against the committed
   snapshot (b) behind a spike that proves native loading in every IDE host; document a container-free `db snapshot`
   recipe (c) as the first step, since `db snapshot` already works against any reachable server; reject PGlite via
   Wasmtime and a full sqlc-style type checker.

## 1. libpg_query

### What it extracts

The README calls it a "C library for accessing the PostgreSQL parser outside of the server" that "uses the actual
PostgreSQL server source to parse SQL queries and return the internal PostgreSQL parse tree"
(<https://github.com/pganalyze/libpg_query>). How much of the server that is follows from
`scripts/extract_source.rb` (<https://raw.githubusercontent.com/pganalyze/libpg_query/18-latest/scripts/extract_source.rb>):

- It walks the PostgreSQL source (`src/backend`, `src/common`, `src/port`, `src/timezone`, `src/pl/plpgsql/src`)
  with libclang, builds the graph of which function calls which, and copies only the code reachable from fixed root
  symbols. The one SQL root is **`raw_parser`** (the `gram.y`/`scan.l` grammar). The other roots serve PL/pgSQL
  compilation, memory contexts, deparse, normalize, fingerprint and summary.
- Catalog access is cut off: `SearchSysCache`, `heap_open`, `relation_open`, `RangeVarGetRelidExtended` and
  `object_aclcheck` are on a blocklist that aborts the extraction if reached; `SearchSysCache1` and `GetSysCacheOid`
  are mocked, and `transformExpr` is mocked to `return expr;`.
- Global variables are rewritten to thread-locals; the changelog says this makes the library thread-safe
  (<https://raw.githubusercontent.com/pganalyze/libpg_query/18-latest/CHANGELOG.md>).

So the result is the **raw parse tree**: statement kinds, `RangeVar`s (schema, relation, alias), `ColumnRef`s as
written, `TypeCast`s with type names as written, function calls by name. Nothing is resolved: `o.total` stays the
two identifiers `o` and `total`, and `count(*)` has no return type. This is what `raw_parser` produces in the server
before parse analysis looks anything up.

### Versions, licence, platforms, size

- One branch per PostgreSQL major: `18-latest` is developed, `17-latest` gets critical fixes, 16 and older are
  unsupported. Latest release **18.1.0 (2026-09-30), PostgreSQL 18.6**; 18.0.0 (2026-05-21) moved to PostgreSQL 18.
  From 18 on, tags are `18.x.y`; before, `17-6.2.5` style
  (<https://api.github.com/repos/pganalyze/libpg_query/releases?per_page=10>,
  <https://raw.githubusercontent.com/pganalyze/libpg_query/18-latest/pg_query.h>: `PG_VERSION "18.6"`). 18.1.0
  fixed a heap out-of-bounds read/write in `pg_query_normalize`, added stack-overflow protection and replaced
  protobuf-c with upb (CHANGELOG above).
- Licence: the PostgreSQL code under the PostgreSQL Licence, the rest BSD-3; vendored upb (BSD-3), utf8_range
  (MIT), xxHash (BSD-2) (README).
- Build: `make` gives `libpg_query.a`; Windows uses `nmake` with `Makefile.msvc`; no external dependency beyond libc
  and pthreads (README).
- Size: not stated upstream. The shared libraries `pgsqlparser` ships for 18.1.0 are 3.0 MB (linux-x64 `.so`),
  4.1 MB (osx-arm64 `.dylib`) and 4.2 MB (win-x64 `.dll`)
  (<https://api.github.com/repos/mysticmind/pgsqlparser-dotnet/git/trees/main?recursive=1>).
- A WASM build exists: `libpg-query` on npm, 18.3.0, `libpg-query.wasm` 1.7 MB
  (<https://github.com/constructive-io/libpg-query-node>, <https://unpkg.com/libpg-query@18.3.0/?meta>). Go runs it
  on wazero (`wasilibs/go-pgquery`), "about 4-5x slower than cgo" (<https://github.com/wasilibs/go-pgquery>).

### API

From `pg_query.h` (18-latest, URL above): `pg_query_parse` (JSON) and `pg_query_parse_protobuf`;
`pg_query_parse_plpgsql`; `pg_query_scan` and `pg_query_scan_tokens`; `pg_query_normalize` (constants to `$n`);
`pg_query_fingerprint` (a hash that ignores constants and formatting); `pg_query_split_with_scanner` /
`_with_parser`; `pg_query_deparse_protobuf` (tree back to SQL); `pg_query_is_utility_stmt`; and
`pg_query_summary`, a "fast summary" of the tables, functions and filter columns a statement touches "without
requiring Protobuf serialization". Every result has a `pg_query_free_*`.

### Who uses it

Ruby `pg_query`, `pg_query_go`, `pglast` (Python), `pg_query.rs`, pgsql-parser (Node), pganalyze, DuckDB (a bundled
copy) and the Postgres Language Server (README resources list). Two notable departures: **sqlc** replaced
`pg_query_go` on `main` with `oliphant`, "a hand-written, pure Go (no cgo, no wasm) drop-in replacement", tested
against libpg_query 18.1.0 as an oracle — the PR says "Since oliphant needs neither cgo nor wasm, the cgo/wasi
build-tag split collapses" (<https://github.com/sqlc-dev/sqlc/pull/4561>, merged 2026-08-17, unreleased;
<https://github.com/sqlc-dev/oliphant>). **Squawk** moved to its own parser "based on rust-analyzer's parser"
(<https://github.com/sbdchd/squawk>). Both left the C library to escape native-build friction.

### .NET bindings

| Package | Wraps | Native assets | Interop | TFMs | AOT | State |
| --- | --- | --- | --- | --- | --- | --- |
| [`pgsqlparser`](https://www.nuget.org/packages/pgsqlparser) ([repo](https://github.com/mysticmind/pgsqlparser-dotnet), MIT) | 18.1.0 | `runtimes/<rid>/native` for linux-x64/arm64, linux-musl-x64/arm64, osx-x64/arm64, win-x64/arm64; nupkg 9 MB | `[LibraryImport]`, UTF-8, source-generated | net8.0, net9.0, net10.0 | `IsAotCompatible=true`; AST via Google.Protobuf | 2.1.0, 2026-10-09, ~220K downloads |
| [`Npgquery`](https://www.nuget.org/packages/Npgquery) ([repo](https://github.com/JaredMSFT/Npgquery), MIT) | 18.1.0 | linux-x64/arm64, win-x64/arm64; **no macOS** | `[DllImport]` | net8–10, net472, netstandard2.1 | not declared; JSON AST via System.Text.Json plus Protobuf | 1.2.0, 2026-10-07, ~29K downloads |
| [`PostgresQuery`](https://www.nuget.org/packages/postgresquery) ([repo](https://github.com/hbirler/pgquery-sharp), BSD-3) | not stated | Windows/macOS "not tested" | — | net8.0 | — | 0.1.4, 2025-12-08 |

Sources: the csproj and interop files of each repo
(<https://raw.githubusercontent.com/mysticmind/pgsqlparser-dotnet/main/src/PgSqlParser/PgSqlParser.csproj>,
<https://raw.githubusercontent.com/mysticmind/pgsqlparser-dotnet/main/src/PgSqlParser/LibPgQuery.cs>,
<https://raw.githubusercontent.com/JaredMSFT/Npgquery/HEAD/Npgquery/Npgquery.csproj>,
<https://raw.githubusercontent.com/JaredMSFT/Npgquery/HEAD/.github/workflows/main.yml>). No pure managed C# port of
`gram.y` was found; the ANTLR grammar in `antlr/grammars-v4` (`sql/postgresql`) has a C# target but its README calls
it ambiguous (<https://github.com/antlr/grammars-v4/tree/master/sql/postgresql>), and SqlParserCS is "only a syntax
parser" with partial PostgreSQL coverage (<https://github.com/TylerBrinks/SqlParser-cs>). Go has two pure ports
(`oliphant`, and `pgplex/pgparser` via goyacc, <https://pkg.go.dev/github.com/pgplex/pgparser>), which shows such a
port is a project in its own right, not an afternoon.

## 2. What a parser cannot do, and how tools close the gap

Resolving `o.total` to `orders.total numeric NOT NULL` needs the catalog: the relations in scope, their columns and
types, the `search_path`, function signatures and overloads, operators, implicit casts, domains, and the rules of
parse analysis that combine them. Tools take one of two roads.

### Parser plus own catalog: sqlc

- **Catalog from DDL.** sqlc replays the schema files into an in-memory catalog: `CREATE SCHEMA/TABLE/VIEW/TYPE
  (enum, composite)/FUNCTION/EXTENSION`, a subset of `ALTER TABLE` (add, drop, retype a column, set/drop NOT NULL),
  renames, drops and comments; `CREATE DOMAIN`, `CREATE CAST` and `CREATE OPERATOR` have no handler (inference from a
  grep of the source) (<https://github.com/sqlc-dev/sqlc/blob/v1.31.1/internal/sql/catalog/catalog.go>,
  <https://github.com/sqlc-dev/sqlc/blob/v1.31.1/internal/sql/catalog/table.go>). View columns are inferred by its
  own output-column logic (`view.go` in the same folder).
- **Built-in functions are generated from a live server.** `pg_catalog.go` is a 40,613-line file "generated by
  sqlc-pg-gen", which reads `pg_proc` from a running PostgreSQL; 35 contrib extensions get the same treatment, PostGIS
  and pgvector do not (<https://github.com/sqlc-dev/sqlc/blob/v1.31.1/internal/engine/postgresql/pg_catalog.go>,
  <https://github.com/sqlc-dev/sqlc/blob/v1.31.1/internal/tools/sqlc-pg-gen/main.go>,
  <https://github.com/sqlc-dev/sqlc/tree/v1.31.1/internal/engine/postgresql/contrib>). Even the parser-only road
  depends on a database, once, at sqlc's build.
- **Expression typing is approximate.** In `output_columns.go`, any comparison is `bool NOT NULL`, any arithmetic
  operator is `int NOT NULL` whatever its operands, an unresolved function is `any`; outer-join nullability is a
  syntactic walk over `JoinExpr` that matches plain relations, not subqueries
  (<https://github.com/sqlc-dev/sqlc/blob/v1.31.1/internal/compiler/output_columns.go>).
- **The gaps, in its tracker:** a RIGHT or FULL JOIN not making the joins to its left nullable (#4690), `LEFT JOIN
  (SELECT …)` typed wrong (#3667, #4117), `LATERAL` not resolving outer columns (#4182), `CASE` returning
  `interface{}` (#2937), `MIN()` returning `interface{}` (#1965), PostGIS breaking (#3632)
  (<https://github.com/sqlc-dev/sqlc/issues/4690>, <https://github.com/sqlc-dev/sqlc/issues/3667>,
  <https://github.com/sqlc-dev/sqlc/issues/4117>, <https://github.com/sqlc-dev/sqlc/issues/4182>,
  <https://github.com/sqlc-dev/sqlc/issues/2937>, <https://github.com/sqlc-dev/sqlc/issues/1965>,
  <https://github.com/sqlc-dev/sqlc/issues/3632>).
- **sqlc's own answer is a database.** v1.23.0 added a database-backed analyzer: with a configured connection sqlc
  "will gather metadata from that database to support its query analysis. Turning this on resolves a large number of
  issues in the backlog related to type inference and more complex queries"
  (<https://github.com/sqlc-dev/sqlc/releases/tag/v1.23.0>); the docs say that without it "sqlc might not have
  enough information to produce good code" (<https://docs.sqlc.dev/en/latest/howto/managed-databases.html>). It
  prepares with pgx and lets the database override the types; an experimental `analyzer.database: only` skips the
  catalog (<https://github.com/sqlc-dev/sqlc/blob/v1.31.1/internal/compiler/analyze.go>,
  <https://github.com/sqlc-dev/sqlc/blob/v1.31.1/internal/compiler/engine.go>).

### The others

| Tool | Approach | Outer-join nullability | Source |
| --- | --- | --- | --- |
| sqlx `query!` (Rust) | live `DATABASE_URL`, or the `.sqlx` cache from `cargo sqlx prepare` | `attnotnull` plus a walk over `EXPLAIN (VERBOSE, FORMAT JSON)`, generic plan forced | <https://docs.rs/sqlx/latest/sqlx/macro.query.html>, <https://github.com/launchbadge/sqlx/blob/main/sqlx-postgres/src/connection/describe.rs> |
| Prisma TypedSQL | live: "requires an active database connection" | the sqlx approach ported ("All credits go to sqlx") | <https://www.prisma.io/docs/orm/prisma-client/using-raw-sql/typedsql>, <https://github.com/prisma/prisma-engines/blob/main/quaint/src/connector/postgres/native/mod.rs> |
| pgtyped | live: Parse/Describe over the wire, own ANTLR parser for the query files | `attnotnull` only; outer joins open (#551) | <https://github.com/adelsz/pgtyped>, <https://github.com/adelsz/pgtyped/issues/551> |
| SafeQL (ESLint) | live database, or a shadow database built from a migrations folder; plus a libpg_query AST | AST analysis (`isRelationNullableDueToJoin`) | <https://safeql.dev/api/>, <https://github.com/ts-safeql/safeql/blob/main/packages/generate/src/ast-describe.ts> |
| pggen (Go) | live, in Docker from the schema files: "perfect type information … If Postgres can run the query, pggen can generate Go code" | any `join` in the text makes columns nullable | <https://github.com/jschaf/pggen>, <https://github.com/jschaf/pggen/blob/main/internal/pginfer/nullability.go> |
| jOOQ DDLDatabase | own parser replays DDL into in-memory H2; the author recommends Testcontainers because connection-free modes cannot use "many vendor-specific features" | n/a (schema generation) | <https://www.jooq.org/doc/latest/manual/code-generation/codegen-ddl/>, <https://blog.jooq.org/using-testcontainers-to-generate-jooq-code/> |
| Postgres Language Server (Supabase) | libpg_query, a catalog `Snapshot` loaded from a live database (or JSON) with the file's DDL applied on top, and "conservative name resolution" that reports only "when Postgres would certainly raise the error" | n/a (diagnostics) | <https://github.com/supabase-community/postgres-language-server/blob/main/crates/pgls_catalog/src/lib.rs>, <https://github.com/supabase-community/postgres-language-server/blob/main/crates/pgls_resolve/src/lib.rs>, <https://pg-language-server.com/latest/features/type_checking/> |
| kysely-codegen, Zapatos, pg-to-ts | live introspection of table types only | n/a | <https://github.com/RobinBlomberg/kysely-codegen>, <https://jawj.github.io/zapatos/>, <https://github.com/danvk/pg-to-ts> |

The Postgres Language Server is the closest precedent for what Elarion could do: a parser, a catalog **taken from a
real database** rather than replayed DDL, and a resolver that says nothing unless it is certain. Elarion already has
the catalog half: `elarion-sql-schema.json` is written from the migrated database by `db snapshot`
([ADR-0150](../decisions/0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md)).

## 3. A real PostgreSQL without a container

`db snapshot` does not itself start a container: it creates a throwaway database **on the configured server**
through the `postgres` maintenance database, or uses the empty database `--database` names (ADR-0150). A developer
without a local server reaches for Docker. Alternatives:

### Native binaries as a child process

- **zonky `embedded-postgres-binaries`** (Apache-2.0): reduced bundles for Darwin, Windows, Linux and Alpine on
  several architectures, up to PostgreSQL 19.0.0 (2026-11-21); Maven jars for 19.0.0 are 15 MB (linux-amd64),
  26 MB (windows-amd64) and 74 MB (darwin); PostGIS only as a custom Linux build
  (<https://github.com/zonkyio/embedded-postgres-binaries>,
  <https://repo1.maven.org/maven2/io/zonky/test/postgres/embedded-postgres-binaries-bom/maven-metadata.xml>).
- **`MysticMind.PostgresEmbed`** (MIT, 5.3.0, 2026-11-08, ~825K downloads, net8.0–net11.0): downloads the zonky
  binaries, runs `initdb` and the server on localhost with trust authentication, "later starts take about a second";
  bundled contrib extensions, others as zip archives built for the same platform and major
  (<https://github.com/mysticmind/mysticmind-postgresembed>,
  <https://raw.githubusercontent.com/mysticmind/mysticmind-postgresembed/master/docs/guide/extensions.md>). Its CLI
  `pgembed` starts a server from the shell (<https://github.com/mysticmind/pgembed-cli>).
- **theseus-rs `postgresql-binaries`** (PostgreSQL Licence): PostgreSQL 15–19 for Linux gnu/musl, macOS and Windows
  on x64 and arm64, 41–90 MB archives; Go's `fergusstrange/embedded-postgres` v2 downloads these, not zonky's
  (<https://github.com/theseus-rs/postgresql-binaries>,
  <https://raw.githubusercontent.com/fergusstrange/embedded-postgres/master/internal/binaries/manifest.json>).
- **`pg_tmp` (ephemeralpg)**: a script around an installed PostgreSQL that prints a connection URL for a temporary
  instance, pre-initialises the next one in the background ("less than one second") and removes it after a timeout;
  BSD, macOS and Linux only (<https://github.com/eradman/ephemeralpg>, <https://eradman.com/ephemeralpg/>).

### PGlite: PostgreSQL as WASM

- PostgreSQL compiled with Emscripten, run in single-user mode; "PGlite is single user/connection"; Apache-2.0 /
  PostgreSQL Licence (<https://github.com/electric-sql/pglite>). 0.6.x is PostgreSQL 19.0; 0.6.3 was published
  2026-12-08, 27 MB unpacked (`pglite.wasm` 9.5 MB, `pglite.data` 6.3 MB)
  (<https://raw.githubusercontent.com/electric-sql/pglite/main/packages/pglite/CHANGELOG.md>,
  <https://registry.npmjs.org/@electric-sql/pglite>).
- `initdb` takes 886 ms on an Apple M1, 263 ms from a pre-populated file system
  (<https://raw.githubusercontent.com/electric-sql/pglite/main/docs/docs/prepopulatedfs.md>). `describeQuery`
  returns parameter and result types "without executing it", over the extended protocol
  (<https://raw.githubusercontent.com/electric-sql/pglite/main/docs/docs/api.md>). `pglite-socket` serves the wire
  protocol on TCP or a Unix socket, so Npgsql could connect to a Node child process; its multi-connection mode warns
  "not all use cases are guaranteed to work"
  (<https://raw.githubusercontent.com/electric-sql/pglite/main/docs/docs/pglite-socket.md>).
- Extensions: contrib in the package; pgvector, PostGIS, AGE and others as separate npm packages
  (<https://raw.githubusercontent.com/electric-sql/pglite/main/docs/extensions/extensions.data.ts>).
- **No .NET host.** The shipped build needs Emscripten's JS glue. A standalone WASI build "with no emscripten JS
  glue" for Wasmtime and Wasmer is an open, unmerged PR
  (<https://api.github.com/repos/electric-sql/postgres-pglite/pulls/99>); Go and Python hosts exist only as
  experiments that write their own Emscripten host layer (<https://github.com/moriyoshi/pglite-go>,
  <https://github.com/donbowman/pytest-pglite>). Wasmtime for .NET is maintained (v50.0.1, 2026-11-06, netstandard2.0
  among its targets) (<https://api.github.com/repos/bytecodealliance/wasmtime-dotnet/releases>), but it is itself a
  native library. NuGet has no PGlite package (<https://azuresearch-usnc.nuget.org/query?q=pglite>).

## 4. What each option would buy Elarion

### (a) A parser in the generator

What it would give: syntax errors (`ELSQL037`'s syntax half) as you type; the exact relations a statement reads and
writes, replacing the lexical `SqlRelationScanner` (`src/Elarion.Generators/SqlRelationScanner.cs`, which its own
remarks say "is no parser" and misreads `EXTRACT(year FROM t.at)`) for read-surface checks
([ADR-0171](../decisions/0171-modules-read-each-other-through-read-surfaces.md)); a fingerprint that keeps a
statement's description when only whitespace changes.

Constraints:

- **Target and loading.** The generators target netstandard2.0 (`src/Elarion.Sql.Generators/Elarion.Sql.Generators.csproj`).
  `pgsqlparser` targets net8.0+, so a binding would have to be re-done for netstandard2.0, without
  `NativeLibrary` and without `LibraryImport` (both .NET Core 3+/7+ APIs; inference from the TFMs). The analyzer
  package would carry eight native libraries (about 30 MB unpacked) outside the `analyzers/` folder, because the
  compiler tries to load every DLL there as an assembly and fails with CS8034
  (<https://github.com/dotnet/roslyn/issues/63396>, closed as not planned), and the generator would locate and load
  them by hand.
- **Hosts.** The same generator runs in `dotnet build` (the compiler server, .NET), in Visual Studio's out-of-process
  analyzer host and in MSBuild on .NET Framework, in Rider's and VS Code's language servers, and on CI on Linux, macOS
  and Windows, x64 and arm64. Each must find the right RID, and a native crash takes the compiler or the IDE's
  language server down with it instead of reporting a diagnostic (inference; no source tests all of these).
- **Determinism and cost.** The parser is deterministic and fast (microseconds per statement on the native path,
  inference from the wazero figure of 24.6 µs vs 6.6 µs for `SELECT 1` in <https://github.com/wasilibs/go-pgquery>),
  so neither is the problem; the incremental pipeline must cache on the statement text, which it already does.
- **Version.** It parses PostgreSQL 18 grammar whatever server the application runs on; new syntax in a later
  server is a false syntax error until the package updates.

Feasibility: possible, high effort, high operational risk for a modest gain: syntax errors are rarer than wrong
names, and the scanner's known misreading has a narrow trigger. A pure managed parser would remove the hosting risk
but is a port of `gram.y` (sqlc's `oliphant` is the measure of that work).

### (b) Name and column checking against the snapshot, without a database

What it would give: the most common mistake, a column or table that does not exist, as a build error the moment it
is written, between the edit and the next `db snapshot` (today `ELSQL041`, a warning that only says the statement is
undescribed). Built on (a)'s parser, a resolver would read the `FROM` list, map aliases to relations in
`elarion-sql-schema.json`, and check each qualified `ColumnRef` and each unqualified one against the relations in
scope.

The catalog would be better than sqlc's: the snapshot is written from the migrated database, so views, extension
types and columns added by code steps are already resolved by PostgreSQL itself. What stays out of reach without the
analyzer: expression types, function and operator overloads, implicit casts, `search_path`, CTE and subquery
columns, `LATERAL`, `USING`/`NATURAL` joins, `SELECT *` expansion and outer-join nullability — exactly sqlc's open
issues. It must therefore be conservative, as the Postgres Language Server's resolver is: report only a name that
certainly does not exist, and stay silent on anything it does not model. It never replaces the describe: it is a
fast first pass, and the described statement remains the check of record.

Feasibility: medium effort on top of (a), carrying all of (a)'s hosting risk. The value is real but bounded: the
same error already fails the build after `db snapshot`, which the workflow runs anyway before a commit.

### (c) `db snapshot` without Docker

What it would give: `db snapshot` on a machine with no PostgreSQL and no container runtime, with the exact semantics
of a real server of a chosen major version.

- **Already possible without code.** `db snapshot` uses whatever server the configured connection string reaches
  (ADR-0150). Pointing it at `pgembed`, `pg_tmp` or a Homebrew/EDB install works today; what is missing is a page that
  says so.
- **As a built-in option** (`db snapshot --embedded 17`), in an opt-in package that depends on
  `MysticMind.PostgresEmbed` or downloads theseus/zonky binaries itself: low to medium effort. Risks: a first-run
  download of 15–74 MB from Maven Central or GitHub (supply chain and offline CI), extensions limited to contrib unless
  the application supplies archives (TimescaleDB and PostGIS applications would still need a container), and the
  major version must match production, which a container tag already states plainly. The PostgreSQL 16 minimum
  ([ADR-0177](../decisions/0177-postgresql-16-is-the-minimum.md)) is met by every source above.
- **PGlite** would add a Node dependency (sidecar) or an unmerged WASI build plus a hand-written host (in process).
  Single connection and single-user mode conflict with migrations that open several connections (EF Core steps,
  module streams; inference from ADR-0150's description of the plan).

What stays better with the live describe, for every option: it is PostgreSQL's own parse analysis, on the
application's major version, with its extensions and its migrated catalog; parameter types, result types,
nullability from `pg_attribute` and outer-join nullability from `EXPLAIN (GENERIC_PLAN)` come from the server and not
from a re-implementation. (a) and (b) can only precede it; (c) changes where it runs, not what it is.

## 5. Recommendation

Ranked by value for effort:

1. **(c) Build the documentation, park the code.** Add a recipe to the database commands page: run `db snapshot`
   against a local install, `pg_tmp` or `pgembed`, with the major version of production and the note that extensions
   beyond contrib need a container. Build `--embedded` only when an application asks for container-free CI.
2. **(b) Park.** Worth building once (a)'s hosting risk is retired, and only as a conservative "this name does not
   exist" check against the snapshot. Smallest first step, before any generator change: a spike that loads
   `libpg_query` from a netstandard2.0 analyzer, packaged outside `analyzers/`, and parses one statement in `dotnet
   build`, Visual Studio, Rider and VS Code on Windows, macOS and Linux (x64 and arm64). If any host fails, stop; the
   fallback is a managed parser, which is a port and not a spike.
3. **(a) on its own: park.** Replacing `SqlRelationScanner` alone does not justify shipping native code in the
   analyzer; it rides along if (b) is built.
4. **Reject:** PGlite in process via Wasmtime (no .NET host, unmerged WASI build, single connection), and a full
   sqlc-style type checker without a database (sqlc itself added a database analyzer to escape it).

## Sources

All URLs are cited where they are used above. The primary ones:

- libpg_query: <https://github.com/pganalyze/libpg_query>, its extraction script
  <https://raw.githubusercontent.com/pganalyze/libpg_query/18-latest/scripts/extract_source.rb>, header
  <https://raw.githubusercontent.com/pganalyze/libpg_query/18-latest/pg_query.h> and changelog
  <https://raw.githubusercontent.com/pganalyze/libpg_query/18-latest/CHANGELOG.md>
- .NET bindings: <https://github.com/mysticmind/pgsqlparser-dotnet>, <https://github.com/JaredMSFT/Npgquery>,
  <https://github.com/hbirler/pgquery-sharp>
- Roslyn and native dependencies: <https://github.com/dotnet/roslyn/issues/63396>
- sqlc: <https://github.com/sqlc-dev/sqlc>, <https://github.com/sqlc-dev/sqlc/pull/4561>,
  <https://github.com/sqlc-dev/oliphant>, <https://docs.sqlc.dev/en/latest/howto/managed-databases.html>,
  <https://github.com/sqlc-dev/sqlc/releases/tag/v1.23.0>
- Other checkers: <https://docs.rs/sqlx/latest/sqlx/macro.query.html>,
  <https://www.prisma.io/docs/orm/prisma-client/using-raw-sql/typedsql>, <https://github.com/adelsz/pgtyped>,
  <https://safeql.dev/api/>, <https://github.com/jschaf/pggen>,
  <https://blog.jooq.org/using-testcontainers-to-generate-jooq-code/>,
  <https://github.com/supabase-community/postgres-language-server>
- Embedded servers: <https://github.com/electric-sql/pglite>, <https://github.com/zonkyio/embedded-postgres-binaries>,
  <https://github.com/mysticmind/mysticmind-postgresembed>, <https://github.com/theseus-rs/postgresql-binaries>,
  <https://github.com/eradman/ephemeralpg>, <https://github.com/bytecodealliance/wasmtime-dotnet>
- PostgreSQL Licence: <https://www.postgresql.org/about/licence/>
