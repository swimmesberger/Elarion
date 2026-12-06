---
type: Research note
title: "What jOOQ does around its DSL: records, locking, the code generator, plain SQL, diagnostics, paging and its author's arguments"
description: "What jOOQ 3.21 offers beside its query DSL (updatable records, optimistic locking, the generator's configuration and workflow, nested collections, tenancy rewrites, plain SQL templating, help at execution time, keyset paging) and what its author argues in the manual and on the jOOQ blog, compared with ADR-0137, spec 0010 and the SQL tier page: ideas those pages lack, contradictions, and support."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-05T22:30:00Z }
status: draft
sources:
  - https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/simple-crud/
  - https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/simple-crud/crud-store/
  - https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/simple-crud/crud-insert/
  - https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/simple-crud/crud-update/
  - https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/simple-crud/crud-delete/
  - https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/simple-crud/crud-merge/
  - https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/simple-crud/crud-refresh/
  - https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/internal-flags/
  - https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/identity-values/
  - https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/non-updatable-records/
  - https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/crud-record-listener/
  - https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/batch-execution-for-crud/
  - https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/optimistic-locking/
  - https://www.jooq.org/doc/latest/manual/sql-execution/daos/
  - https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-dirty-tracking/
  - https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-unchanged-records/
  - https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-updatable-primary-keys/
  - https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-return-identity-on-store/
  - https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-return-all-on-store/
  - https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-return-default-on-store/
  - https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-return-computed-on-store/
  - https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-optimistic-locking/
  - https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-readonly-columns/
  - https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-render-mapping/
  - https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-seek-clause/
  - https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-diagnostics-connection/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-record-version-timestamp-fields/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-forced-types/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-forced-types/codegen-database-forced-types-matching/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-forced-types/codegen-database-forced-types-converter/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-forced-types/codegen-database-forced-types-enum-converter/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-forced-types/codegen-database-forced-types-jackson-converter/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-forced-types/codegen-database-forced-types-binding/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-forced-types/codegen-database-forced-types-computed/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-forced-types/codegen-database-forced-types-audit/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-embeddable-types/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-embeddable-types/codegen-embedded-keys/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-embeddable-types/codegen-embedded-domains/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-embeddable-types/codegen-embedded-columns/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-synthetic-objects/codegen-database-synthetic-pks/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-synthetic-objects/codegen-database-synthetic-uks/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-synthetic-objects/codegen-database-synthetic-fks/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-synthetic-objects/codegen-database-synthetic-ids/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-synthetic-objects/codegen-database-synthetic-enums/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-synthetic-objects/codegen-database-synthetic-readonly-columns/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-readonly-columns/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-comments/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-table-valued-functions/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-version-providers/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-feature-dependencies/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-object-types/codegen-pojos/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-object-types/codegen-daos/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-object-types/codegen-procedures/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-object-naming/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-meta-sources/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-meta-sources/codegen-ddl/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-meta-sources/codegen-jpa/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-meta-sources/codegen-xml/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-meta-sources/codegen-liquibase/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-version-control/
  - https://www.jooq.org/doc/latest/manual/code-generation/codegen-execution/codegen-gradle/codegen-gradle-data-change-management/
  - https://www.jooq.org/doc/latest/manual/getting-started/tutorials/jooq-with-flyway/
  - https://www.jooq.org/doc/latest/manual/sql-building/schema-diff/
  - https://www.jooq.org/doc/latest/manual/sql-building/sql-interpreter/
  - https://www.jooq.org/doc/latest/manual/sql-building/data-types/extended-data-types/
  - https://www.jooq.org/doc/latest/manual/sql-building/column-expressions/readonly-columns/
  - https://www.jooq.org/doc/latest/manual/sql-building/column-expressions/multiset-value-constructor/
  - https://www.jooq.org/doc/latest/manual/sql-building/column-expressions/nested-records/
  - https://www.jooq.org/doc/latest/manual/sql-execution/fetching/ad-hoc-converter/
  - https://www.jooq.org/doc/latest/manual/coming-from-jpa/from-jpa-onetomany/
  - https://www.jooq.org/doc/latest/manual/reference/dont-do-this/dont-do-this-n-plus-one/
  - https://www.jooq.org/doc/latest/manual/sql-building/queryparts/policies/
  - https://www.jooq.org/doc/latest/manual/sql-building/queryparts/policies/policies-implementation/
  - https://www.jooq.org/doc/latest/manual/sql-building/queryparts/policies/policies-inheritance/
  - https://www.jooq.org/doc/latest/manual/sql-building/queryparts/policies/policies-security/
  - https://www.jooq.org/doc/latest/manual/sql-building/model-api/model-api-replacement/replacement-table-mapping/
  - https://www.jooq.org/doc/latest/manual/sql-building/plain-sql/
  - https://www.jooq.org/doc/latest/manual/sql-building/plain-sql/plain-sql-api/
  - https://www.jooq.org/doc/latest/manual/sql-building/plain-sql/plain-sql-templating-language/
  - https://www.jooq.org/doc/latest/manual/sql-building/plain-sql/plain-sql-raw-templates/
  - https://www.jooq.org/doc/latest/manual/sql-building/bind-values/sql-injection/
  - https://www.jooq.org/doc/latest/manual/reference/security/security-sql-injection/
  - https://www.jooq.org/doc/latest/manual/sql-building/checker-framework/
  - https://www.jooq.org/doc/latest/manual/sql-building/dynamic-sql/
  - https://www.jooq.org/doc/latest/manual/sql-building/sql-parser/
  - https://www.jooq.org/doc/latest/manual/sql-building/sql-parser/sql-parser-cli/
  - https://www.jooq.org/doc/latest/manual/sql-execution/parsing-connection/
  - https://www.jooq.org/doc/latest/manual/sql-execution/execute-listeners/
  - https://www.jooq.org/doc/latest/manual/sql-execution/logging/
  - https://www.jooq.org/doc/latest/manual/sql-execution/diagnostics/
  - https://www.jooq.org/doc/latest/manual/sql-execution/diagnostics/diagnostics-too-many-rows/
  - https://www.jooq.org/doc/latest/manual/sql-execution/diagnostics/diagnostics-too-many-columns/
  - https://www.jooq.org/doc/latest/manual/sql-execution/diagnostics/diagnostics-duplicate-statements/
  - https://www.jooq.org/doc/latest/manual/sql-execution/diagnostics/diagnostics-repeated-statements/
  - https://www.jooq.org/doc/latest/manual/sql-execution/diagnostics/diagnostics-incomplete-equi-join/
  - https://www.jooq.org/doc/latest/manual/sql-execution/mocking-connection/
  - https://www.jooq.org/doc/latest/manual/sql-execution/mock-file-database/
  - https://www.jooq.org/doc/latest/manual/sql-execution/importing/
  - https://www.jooq.org/doc/latest/manual/sql-execution/importing/importing-options/import-option-duplicates/
  - https://www.jooq.org/doc/latest/manual/sql-execution/importing/importing-options/importing-option-throttling/
  - https://www.jooq.org/doc/latest/manual/sql-execution/importing/importing-options/import-option-errors/
  - https://www.jooq.org/doc/latest/manual/sql-execution/batch-execution/
  - https://www.jooq.org/doc/latest/manual/sql-execution/batched-connection/
  - https://www.jooq.org/doc/latest/manual/sql-execution/transaction-management/
  - https://www.jooq.org/doc/latest/manual/sql-building/sql-statements/select-statement/seek-clause/
  - https://www.jooq.org/doc/latest/manual/coming-from-jpa/from-jpa-database-first/
  - https://www.jooq.org/doc/latest/manual/getting-started/jooq-and-jpa/
  - https://www.jooq.org/doc/latest/manual/coming-from-jpa/from-jpa-set-based-thinking/
  - https://www.jooq.org/doc/latest/manual/coming-from-jpa/from-jpa-caches/
  - https://www.jooq.org/doc/latest/manual/coming-from-jpa/from-jpa-statelesssession/
  - https://www.jooq.org/doc/latest/manual/reference/dont-do-this/dont-do-this-schema-surrogate-keys/
  - https://www.jooq.org/doc/latest/manual/sql-execution/stored-procedures/
  - https://www.jooq.org/javadoc/latest/org.jooq/org/jooq/UpdatableRecord.html
  - https://www.jooq.org/javadoc/latest/org.jooq/org/jooq/Record.html
  - https://www.jooq.org/javadoc/latest/org.jooq/org/jooq/DAO.html
  - https://www.jooq.org/javadoc/latest/org.jooq/org/jooq/exception/DataChangedException.html
  - https://www.jooq.org/javadoc/latest/org.jooq/org/jooq/Policy.html
  - https://www.jooq.org/javadoc/latest/org.jooq/org/jooq/PlainSQL.html
  - https://www.jooq.org/javadoc/latest/org.jooq/org/jooq/Allow.PlainSQL.html
  - https://www.jooq.org/notes
  - https://raw.githubusercontent.com/jOOQ/jOOQ/main/jOOQ/src/main/java/org/jooq/impl/UpdatableRecordImpl.java
  - https://raw.githubusercontent.com/jOOQ/jOOQ/main/jOOQ/src/main/java/org/jooq/impl/DAOImpl.java
  - https://github.com/jOOQ/jOOQ/issues/5984
  - https://github.com/jOOQ/jOOQ/issues/10527
  - https://github.com/jOOQ/jOOQ/issues/12494
  - https://github.com/jOOQ/jOOQ/issues/19353
  - https://blog.jooq.org/orms-should-update-changed-values-not-just-modified-ones/
  - https://blog.jooq.org/to-dao-or-not-to-dao/
  - https://blog.jooq.org/why-you-should-use-jooq-with-code-generation/
  - https://blog.jooq.org/using-testcontainers-to-generate-jooq-code/
  - https://blog.jooq.org/truth-first-or-why-you-should-mostly-implement-database-first-designs/
  - https://blog.jooq.org/create-dynamic-views-with-jooq-3-17s-new-virtual-client-side-computed-columns/
  - https://blog.jooq.org/jooq-3-15s-new-multiset-operator-will-change-how-you-think-about-sql/
  - https://blog.jooq.org/the-performance-of-various-to-many-nesting-algorithms/
  - https://blog.jooq.org/stop-mapping-stuff-in-your-middleware-use-sqls-xml-or-json-operators-instead/
  - https://blog.jooq.org/the-cost-of-jdbc-server-roundtrips/
  - https://blog.jooq.org/implementing-client-side-row-level-security-with-jooq/
  - https://blog.jooq.org/never-concatenate-strings-with-jooq/
  - https://blog.jooq.org/when-to-use-jooq-and-when-to-use-native-sql/
  - https://blog.jooq.org/using-jooqs-diagnosticsconnection-to-detect-n1-queries/
  - https://blog.jooq.org/faster-sql-paging-with-jooq-using-the-seek-method/
  - https://blog.jooq.org/faster-sql-pagination-with-keysets-continued/
  - https://blog.jooq.org/why-most-programmers-get-pagination-wrong/
  - https://blog.jooq.org/calculating-pagination-metadata-without-extra-roundtrips-in-sql/
  - https://blog.jooq.org/jooq-vs-hibernate-when-to-choose-which/
---
# What jOOQ does around its DSL

Scope: Elarion's SQL tier took three things from jOOQ in [ADR-0058](../decisions/0058-aot-sql-row-mapping.md):
generation from the schema through a committed snapshot, plain SQL with templating, and no query DSL. The note
[Data-layer choices in other frameworks](2026-12-05-data-layer-choices-in-other-frameworks.md) read four jOOQ
pages. This note reads the rest of jOOQ that is neither its DSL nor its dialect layer: updatable records,
optimistic locking, the code generator's configuration and workflow, nested collections, tenancy and row rules,
what jOOQ gives to people who write SQL as text, help at execution time, paging, and what its author Lukas Eder
argues. It compares each with [ADR-0137](../decisions/0137-the-sql-tier-generates-the-statements-by-key.md), [spec
0010](../../specs/0010-sql-key-statements.md) and [The SQL tier as the main path](../sql-tier.md). It was asked to
look for contradictions and missed ideas, not for confirmation; section 11 lists them. It is input for those pages
and decides nothing.

Method: primary sources only, all read on 2026-12-05: the jOOQ manual and Javadoc on jooq.org, the release notes,
two source files and four issues of the jOOQ repository, and posts on blog.jooq.org, each of which carries the
author name `lukaseder`. The pages were downloaded and read as text, not through a summarising tool. The issues
were read through the GitHub REST API: title, state, milestone and body, not the comments. Each claim carries the
key of its source; the keys resolve to the URLs at the bottom. A sentence marked "(inferred)" is a conclusion of
this note, not a statement of a source. Quotations are short, at most one per source. Section 12 lists what could
not be verified.

Versions read: the manual's "latest" pages, which name 3.21 as the latest version and 3.22 as the development
version; the Javadoc, whose pages are titled 3.21.10; the release notes, whose newest entry is 3.21.10 of
2026-11-17 [notes]. Where a feature has a first version, it comes from the oldest version the manual page lists,
from the release notes, or from a sentence on the page. The manual lists no version below 3.12, so "3.12" below
means "3.12 or earlier". The two source files were read on the branch `main`, which names no version. A blog post
is given with its date and describes jOOQ as of that date. jOOQ has an Open Source Edition and commercial editions,
and every manual page says which editions have its feature. This note repeats that where a feature is commercial
only, because it shows what jOOQ treats as its core.

## 1. `UpdatableRecord`

The generator emits a record class "for every table that has a primary key" [m-crud]. The Javadoc widens this to a
table or view with a main unique key, which is a primary key or at least one unique key [j-updatable]. A record is
a mutable object. It holds the current values, the values as last read or stored (`original`) and a touched flag
per column [m-flags]. It is attached to the configuration that fetched it and runs its own statements through it
[m-crud]. No session tracks it [m-stateless].

| Point | jOOQ 3.21 | ADR-0137 and spec 0010 | The reason jOOQ gives |
|---|---|---|---|
| Insert or update | `store()` decides from where the record came from, not from the value of its key: "new records are always inserted, whereas records fetched from the database are always updated" [m-store]. A fetched record whose key was changed is inserted as a copy [j-updatable]. `insert()`, `update()` and `merge()` force one statement [m-insert] [m-update] [m-merge] | three calls; one `SaveAsync` is rejected because it has to guess | none on the pages read |
| Columns an update writes | the touched columns only [j-updatable] | the whole row, every column that is neither key nor generated (FR-004), or named assignments (FR-019) | Eder's post on changed values, below |
| Columns an insert writes | the touched columns only, so that the others receive their default [j-updatable] | every column except those marked `[SqlGenerated]` (FR-015) | a default, an identity or a trigger value applies only to a column the statement leaves out [b-changed] |
| Nothing was set | no statement runs and the call returns 0. `updateUnchangedRecords` can make it run, for example by assigning the key to itself, to fire triggers, to raise the version or to check that the row exists; an untouched new record is inserted with default values [s-unchanged] | a whole-row update always runs; a partial update without an assignment fails before a statement is sent (FR-021) | a value that was set counts even when it is equal to the old one; the settings page names triggers and defaults as the reason [s-dirty] |
| What comes back after a write | the identity value, by default [s-retid] [m-identity]. All columns only with `returnAllOnUpdatableRecord`, which is meant for values a trigger assigns and uses `RETURNING` or a second query [s-retall]. Defaults and computed columns by two further settings, whose pages are listed from 3.18 [s-retdefault] [s-retcomputed] | the row as stored, with `RETURNING` of all columns, whenever the record has a generated column or a version | none on the pages read |
| Changing the key | off by default: a changed key makes `store()` insert. `updatablePrimaryKeys` turns it into an update of the key [s-updpk] | no assignment exists for a key column, and the whole-row update uses the row's key as its predicate | none on the pages read |
| Zero rows affected | without optimistic locking the update returns 0 and raises nothing [src-updatable]. With it, a `DataChangedException`, which stands for a changed row, a removed row and a record that was never fetched [j-datachanged] | a result: not found, or the conflict `concurrency.conflict`, told apart by an exists query on the failure path | none on the pages read |
| Upsert | `merge()` runs `INSERT .. ON CONFLICT .. DO UPDATE`: "the decision will be made in the database, not in the client" [m-merge]. With optimistic locking active it runs an insert or an update instead, depending on whether the record carries a lock value [j-updatable] [src-updatable] | `UpsertAsync`; a call for a record with a version or a generated key fails the build (FR-024) | a comment in the source says a merge is not needed while locking is active [src-updatable] |
| Delete | `delete()` on a record, by its key, with the version check when locking is on [m-delete] [src-updatable]. The DAO adds `deleteById` [j-dao] | `DeleteAsync(row)` compares the version, `DeleteAsync(key)` does not (FR-007) | none on the pages read |
| Read again | `refresh()` selects by key and throws `NoDataFoundException` when the row is gone [m-refresh] | `FindAsync` again | none on the pages read |
| No key | a `TableRecord`, which can only be inserted [m-nonupdatable]. A view becomes updatable through a synthetic primary key in the generator configuration [g-syn-pks] | a record without `[SqlKey]` keeps `InsertAsync` only (FR-032) | none on the pages read |
| Hooks | a `RecordListener` runs before and after each record operation, for example to assign a UUID in one place. The manual says it is not a client-side trigger and does not see bulk statements [m-reclistener] | none | none on the pages read |
| Several rows | `batchStore` runs the statements of many records as one JDBC batch [m-batchcrud] | `InsertManyAsync`; several rows by key are out of scope | none on the pages read |

**Why touched columns and not the whole row.** Eder's post of 2017-06-28 separates a value that was set, which he
calls changed and jOOQ now calls touched, from a value that differs, which he calls modified. Of ORMs that update
all columns or only the modified ones he writes: "The first can be inefficient, and the latter can be wrong"
[b-changed]. His reasons against sending every column are these. A concurrent statement that changes another column
of the same row, in his example a click counter, is overwritten with a stale value. A trigger declared on a list of
columns fires for a column nobody meant to change. Undo and redo logs grow with the statement. His reason against
sending only the modified columns is that two sessions which each change one of two related columns produce a row
neither of them intended, unless a version guards the row. He also states the case for the whole row: without
optimistic locking it at least stores one of the two intended rows. His closing advice is neither of the two: most
of the time an `UPDATE` written in SQL is the best choice, and a counter is raised in the statement, as `clicks =
clicks + 1` [b-changed]. The naming followed in 3.20: `touched()` and `modified()` were added, `changed()` was
deprecated, and the setting `recordDirtyTracking` chooses which of the two decides what is written, with touched as
the default [i-12494] [j-record] [s-dirty].

**The variant without state.** A generated DAO works on POJOs. It offers `insert`, `update`, `merge`, `delete`,
`deleteById`, `findById` and fetch methods, and no `store` [j-dao]. It exists only for a table with a single-column
primary key, and the manual's recommendation is to "use the DAO type only sparingly" [m-daos]. The DAO builds a
record from the POJO for each call [src-dao], and a record loaded from a POJO has its columns marked as set
[b-changed], so a DAO update writes the row and not a part of it *(inferred from the two sources together)*. Eder
wrote in 2023 that the DAO was added "because it was easy to do and use" and is a popular pattern, not because it
is a good thing, and that working row by row leads to N+1 reads and to loops of single-row updates where one
statement over the set would do [b-dao]. An issue of 2017, which dates the DAO to version 2.4 of 2012, proposed to
deprecate the type because every user wanted it extended in a different direction. It was closed in 2020 under the
milestone 3.14.0, and the type is still generated and documented in 3.21 [i-5984] [m-daos].

**Where jOOQ chose differently, in short.**

- jOOQ keeps state in the record (where it came from, the original values, the touched flags) and derives from it
  what spec 0010 makes the caller say: which statement, and which columns. An immutable C# record has no place for
  that state, so the spec's explicit forms follow from the record's shape *(inferred)*. jOOQ's own surface without
  state, the DAO, has the same three calls and no `store`.
- jOOQ writes the whole row only when every column was set. The spec's first form of update always writes it.
- jOOQ's insert can leave a column to its default in one call and set it in the next. `[SqlGenerated]` decides per
  column, for every call.
- jOOQ reads back the key by default and the row on request. The spec reads back the row whenever a value can
  differ.
- jOOQ reports a lost update as one exception that also means "gone". The spec returns two results.

## 2. Optimistic locking

- **Off by default.** The setting `executeWithOptimisticLocking` turns it on for the record methods `store()`,
  `update()` and `delete()`. An insert is not affected [m-lock] [s-lock].
- **Declared in the generator configuration, not on a class.** `recordVersionFields` and `recordTimestampFields`
  are regular expressions over column names, and each may match at most one column per table [g-versionfields]. One
  rule covers every table whose column is named that way.
- **With a version or a timestamp column** jOOQ adds the column to the `WHERE` clause of the `UPDATE` or `DELETE`,
  runs no further query, and writes the next version or the new timestamp itself [m-lock]. Two settings,
  `updateRecordVersion` and `updateRecordTimestamp`, both on by default, keep those columns maintained by `store()`
  whether or not locking is on [s-lock].
- **Without either column** jOOQ first runs `SELECT .. FOR UPDATE` by key and compares every fetched value with the
  record's original values. That is one more round trip and a row lock. It throws when a value differs, when the
  row is gone, or when the record was never fetched [m-lock] [src-updatable].
  `executeWithOptimisticLockingExcludeUnversioned` restricts locking to tables that have a version or a timestamp
  [s-lock].
- **Which statements check.** Only the record methods. The Javadoc says that a caller who wants to avoid jOOQ's
  version and timestamp handling writes the statement through the DSL [j-updatable]. So a statement written through
  the DSL or as plain SQL neither compares nor raises the version *(inferred from that sentence; no page read says
  it in these words)*.
- **The exception** is `DataChangedException` in every case. In the mode without a column the message tells a
  missing row from a changed one, because the row was selected first. With a version column there is one message
  for both [src-updatable] [j-datachanged].
- **Stated limits.** The mode without a column needs `FOR UPDATE`. The source lists SQLite and Access as not
  supporting it [src-updatable], and the Javadoc says that no pessimistic locking is possible on SQLite
  [j-updatable]. So on SQLite nothing holds the row between the comparison and the write *(inferred)*.

| | jOOQ 3.21 | Spec 0010 |
|---|---|---|
| Where a version is declared | the generator configuration, by a pattern over column names | `[SqlVersion]` on one property of each record |
| On by default | no, a setting of the configuration | yes: a record with a version always compares it |
| Kinds of version | an integer, a timestamp, or none (all values compared under a row lock) | `int` or `long` incremented in the statement, or a value the database maintains (`xmin`) |
| Statements that compare | record update and record delete | update and delete of a row, and a partial update given a row |
| Statements that do not | DSL statements and plain SQL | delete by key, hand-written SQL; a partial update by key raises the version without comparing |
| Outcome of a lost update | one exception, also for a missing row | a conflict result, distinct from not found |
| Upsert of a versioned row | runs an insert or an update instead | does not build |

## 3. The generator's configuration beyond tables

Everything in this section is declared in the generator's configuration and nowhere else, because the generated
classes are never edited. The gaps named in the right column are those of [The SQL tier as the main
path](../sql-tier.md).

| Feature | The problem it solves | Since; editions | Counterpart on the SQL tier page |
|---|---|---|---|
| Forced types: rewrite the type, attach a `Converter`, attach a `Binding` [g-forced] [g-forced-conv] [g-forced-binding] | A column's database type is not the type the code wants. One rule matches columns by a regular expression over name and type, by nullability, or by an SQL query that returns the names [g-forced-match]. Eder's argument is that a rule cannot be forgotten at one query [b-codegen] | 3.12; all | 2.4: a converter is a static method pair. The page puts differences on a declared property (2.3); it has no rule that covers many columns |
| Enum converter, Jackson converter [g-forced-enum] [g-forced-jackson] | an enum by name or by ordinal without a hand-written converter; a JSON column as a typed object | 3.12, Jackson from 3.17; all | 2.4 (enum as text); `[SqlJson]` exists |
| Types of one database [m-exttypes] | `citext`, `inet`, `cidr`, the range types, `hstore` and `ltree` are not in the core library. A separate extension module carries their converters and bindings | all | 2.4 lists ranges, `citext` and `inet` and does not say in which package they live |
| Embeddable types [g-embeddable] | several columns read and written as one typed value. The manual's examples are an amount with its currency and the four audit columns | 3.14; the base feature in all editions. The manual calls it very complex, and an issue that tracked its known limitations was closed for 3.15 [i-10527] | 2.4: a value object flattened into several columns |
| Embedded keys [g-emb-keys] | one generated type for a primary or unique key and for every foreign key that references it. Only matching keys compare, and for a composite key: "You'll never forget a column again" | 3.14; commercial | the plan's key type (`OrderSqlKey`) belongs to one record. Nothing types the `order_id` of a child record |
| Embedded domains, embedded columns [g-emb-domains] [g-emb-columns] | one type per SQL `DOMAIN`; since 3.21 a pattern that wraps every matching column into a type of its own | 3.14 and 3.21; commercial | 2.4: a strongly typed id through a converter per property |
| Synthetic primary, unique and foreign keys, synthetic identities [g-syn-pks] [g-syn-uks] [g-syn-fks] [g-syn-ids] | declare what the database does not hold: a key on a view or on a legacy table, so that its record becomes updatable | 3.14; primary keys and identities in all editions, the others commercial | `[SqlKey]` is declared in code and is not bound to the database's primary key, so it already serves a view *(inferred)* |
| Synthetic enums [g-syn-enums] | an enum type for a text column, from listed literals, from a query, or from a `CHECK (col IN (...))` constraint | 3.19; commercial | 2.4 (enum as text): nothing compares the C# enum with a constraint |
| Readonly columns [g-readonly] [m-readonly] [s-readonly] [g-syn-readonly] | columns the client must not write. They are detected (computed columns, identities, columns of views) or declared, and settings choose whether a write to one is ignored (the default), sent or rejected | 3.16; commercial | `[SqlGenerated]`, declared per property; inserts leave it out and no assignment exists |
| Client-side computed columns [g-computed] [b-computed] | a column whose value jOOQ computes in every statement it renders: stored (written by each insert and update) or virtual (expanded where it is read) | 3.17; commercial | none; a view or a generated column does this in the database |
| Audit columns [g-audit] | created-at, created-by, updated-at and updated-by, filled by every statement jOOQ renders, from records and from the DSL alike | 3.17; commercial | 2.2: timestamps stamped by the key statements |
| Version and timestamp fields [g-versionfields] | optimistic locking, section 2 | 3.12; all | `[SqlVersion]` |
| Hidden columns [notes] | a column stays in the table and leaves `*`, the generated records and the POJOs, for a column that is kept while the schema evolves | 3.20; commercial | `[SqlIgnore]` on a declared property; nothing for a record generated from the schema |
| Redacted columns [notes] | the values of marked columns are redacted in debug logs | 3.21; commercial | none; "Personal data" among the open questions |
| Comments [b-codegen] [g-comments] | a `COMMENT` in the database becomes the Javadoc of the generated member, a feature Eder calls a "Totally underused SQL feature!" [b-codegen]; synthetic comments and deprecation notices can be configured | synthetic comments 3.15, commercial | 2.3 names a comment as a reason to declare a property by hand |
| POJOs [g-pojos] | plain classes, optionally immutable or as Java records, optionally with validation annotations for not-null and length taken from the schema | all | generated records; no validation attribute comes from the schema |
| DAOs [g-daos] [m-daos] | section 1 | all | the key statements |
| Naming strategies [g-naming] | the names of generated classes and members, from a programmatic strategy or from configured match rules | all | snake_case by default and `[SqlColumn]` per property |
| Views, routines, table-valued functions [g-syn-pks] [g-procedures] [m-procs] [g-tvf] | a view gets a table and a record like a table, without a key. A procedure or function gets a `Routine` class and a typed call. A table-valued function gets a table that takes arguments | all | 2.3 (records from the schema) speaks of tables. Views and functions are not named |
| Schema version provider [g-versionprov] | section 4 | 3.12; all | 2.3: the snapshot |

Three things the list shows.

- **The exceptions live in rules, not on classes.** The tier's page puts every difference from the schema on a
  declared property of one record (2.3). jOOQ puts it into a rule that is matched by pattern, and the classes stay
  generated. With many records the two differ in how often a converter or a version column is written down
  *(inferred)*.
- **Half of the list is rewriting, and jOOQ says where it stops.** The page "features requiring generated code"
  lists what works only in statements jOOQ renders from generated code: records, readonly, computed and audit
  columns, forced types, policies and render mapping among them [g-featuredeps]. Each of the feature pages repeats
  that a plain SQL template is not covered.
- **For audit columns jOOQ recommends the database first.** The page says the values are best maintained by a
  trigger or another feature inside the database, "to make sure no one can bypass it", and offers the client-side
  feature for where that is not possible [g-audit]. The page on computed columns adds that the moment of
  computation is not specified and that a timestamp taken once per transaction may be the more reliable value
  [g-computed].

## 4. The code generation workflow

**Sources of the schema** [g-sources]:

| Source | How it works | What the manual and Eder say about it |
|---|---|---|
| A live database | the generator connects over JDBC and reads the database's own metadata | the default; it reads the product that will run in production |
| `DDLDatabase` [g-ddl] | jOOQ's parser reads SQL scripts and replays them into an in-memory H2 | syntax the parser does not know has to be put between ignore comments |
| `JPADatabase` [g-jpa] | Hibernate builds an in-memory H2 from annotated entities | for projects whose truth is the entities |
| `XMLDatabase` [g-xml] | an XML file in the shape of the `INFORMATION_SCHEMA` | the file is meant to be checked in, and generation then needs no database |
| `LiquibaseDatabase` [g-liquibase] | Liquibase applies its change log to an in-memory H2 | deprecated in 3.21.0. The issue gives the licence of Liquibase 5 as the reason, not the approach [i-19353] |

**What Eder recommends.** His post of 2021-08-27 starts from "Database first is at the core of jOOQ's design" and
says that the three sources without a connection share one limit: they cannot use what only the real product has.
The flow he recommends is: start a container with the production database product, apply the migration scripts with
the migration tool's build plugin, generate, and reuse the same container for integration tests [b-testcontainers].
The manual's Flyway tutorial has the same order, migrate, then generate, then compile, all in the build [m-flyway].
Nothing in that flow loads the application: the inputs are the scripts and the generator's configuration
*(inferred)*.

**Checked in or not.** The manual describes both and concludes that "none of them is clearly better" [g-vcs].
Generated code that is checked in suits a team that does not control the schema and shows a change of the generator
as a diff, and it can go out of sync with the schema. Generated code that is derived in every build cannot go out
of sync, and the build then fails whenever the database is unavailable [g-vcs].

**How staleness is detected.** A schema version provider is a class, a constant or an SQL query, for example the
highest version in the migration tool's history table. The generator writes that version into the generated code
and skips generation when it has not changed [g-versionprov]. The Gradle plugin, added in 3.19 [notes], declares
the migration scripts as inputs of the generation task, so the task runs again when a script changes and not
otherwise [g-gradle-migrate].

**What a diff cannot do.** jOOQ can interpret DDL and compute the difference between two schema versions since 3.13
[m-interpreter] [m-diff]. The diff page says it cannot detect that a table or a column was renamed [m-diff].

**Database first.** Eder's post of 2018-06-06 argues that a system has one truth for its schema, that this truth is
the DDL someone wrote, and that everything else is derived from it. He names the cost of a live connection: the
truth has to be available to the build [b-truth].

What this bears on. ADR-0058 describes the snapshot as written by a design-time tool that starts a throwaway
PostgreSQL in a container, applies the scripts and introspects. That is Eder's flow. The SQL tier page later lets
`db migrate`, a command of the application, rewrite the snapshot, and its open question "Where the commands live"
names the result: a record declared before its table exists stops the build that would run the command. jOOQ has
the same order of steps and no such deadlock, because the step that brings the schema up to date depends on the
scripts alone and runs before compilation. The tier's plan also has code steps, which such a step cannot run
without the application; jOOQ's flow has no counterpart for those *(inferred)*. `XMLDatabase` is the nearest thing
in jOOQ to the committed snapshot, and the version provider is the nearest thing to a check that the snapshot is
not older than the scripts.

## 5. Nested collections and result mapping

**What jOOQ offers.** `MULTISET` nests a correlated subquery as a typed collection in each row. Since 3.15 it is
emulated with SQL/JSON or SQL/XML on databases without a native form [m-multiset] [notes]. `ROW` nests a record
[m-nested]. `Records.mapping(Ctor::new)` and ad-hoc converters (`convertFrom`) turn a nested row into the caller's
own type with the compiler checking the arity and the types, and without reflection [m-adhoc]. The mapping is
written per query and not per model [m-jpa-onetomany]. jOOQ serialises a nested row as a JSON array, not as a JSON
object, so that column names are not repeated and values are read by position [b-nesting].

**Eder's argument for aggregation in SQL.** The announcement of 2021-07-06 argues from correctness. A join
denormalises the parent, and two child collections joined to one parent give a cartesian product that has to be
removed again in the client; one query per collection needs at least two round trips and code to match the rows
[b-multiset]. A post of 2019-11-13 adds that a result which leaves the service as JSON is best produced as JSON by
the database, without a mapping step in between [b-middleware]. The manual's page on N+1 allows any way of nesting
"as long as you just don't run several roundtrips" [m-nplus1], and a post of 2017-12-18 measures a factor of about
thirty between one call and a call per row [b-roundtrips].

**What he measured.** The post of 2022-06-09 compares four ways on the Sakila sample database, on four database
products, once for one parent and once for the whole set of 200 or 1000 parents. The figures are throughput
relative to the slowest run on that product. The PostgreSQL figures [b-nesting]:

| Case | One join | `MULTISET` as JSON | `MULTISET` as JSONB | One query per level | N+1 |
|---|---|---|---|---|---|
| Two levels of nesting, one parent | 4128 | 3188 | 3065 | 2081 | 267 |
| Two levels of nesting, all parents | 276 | 54 | 45 | 306 | 1.00 |
| Two child collections, one parent | not measured | 4710 | 4392 | 2822 | 1793 |
| Two child collections, all parents | not measured | 68 | 59 | 163 | 2.71 |

**What he concludes, said plainly.** The post does not argue against loading children by keys. It splits by size
[b-nesting]:

- For one parent `MULTISET` is faster than one query per level in both cases, and it is one statement with no
  matching code. For small sets he calls its convenience and correctness worth the cost.
- For large sets a correlated subquery is, in his words, "an N+1 situation, just without the latency": the database
  runs the subquery per parent row and cannot use a hash join. One query per level is about six times faster in the
  second row of the table and two to three times in the fourth. For such sets he tells jOOQ users to keep using a
  join.
- He advises ORM vendors to prefer one query per nesting level when they control the SQL and materialise a
  predefined graph. He calls that approach easy for an ORM, hard to write by hand each time, and dependent on
  assumptions about the parent query.
- He states what the post did not measure: the server's cost of producing JSON in place of the binary protocol. On
  the client, reading the nested documents took a small part of the time, 4.7% against 92% for executing the query.
- On PostgreSQL JSON is faster than JSONB when the value is only projected.

So his evidence supports "children by keys" where a framework generates the helper for a known pair of records and
the set is large, and it supports JSON aggregation where a handler loads one parent. A page of twenty parents lies
between the two measured sizes and was not measured. The tier's page has both ways and names the first as the one
to build first.

## 6. Multi-tenancy and row-level rules

| Mechanism | Since; editions | What it rewrites | Stated limits |
|---|---|---|---|
| Render mapping [s-rendermapping] | 3.12; all | the schema and table names of generated tables at render time: the schema of development becomes the schema of one tenant, or tables get a prefix | it needs generated tables, so a plain SQL template is not mapped [g-featuredeps] |
| Policies [m-policies] [m-pol-impl] [m-pol-inherit] [j-policy] | 3.19; commercial | a condition per table, added to every `SELECT`, `UPDATE` and `DELETE` and, by rewriting to `INSERT .. SELECT .. WHERE`, to every `INSERT`. An update of the guarded column is checked too. A policy on a parent table can be inherited by its child tables along the join path | [m-pol-security], below |
| A `VisitListener` that adds predicates [b-rls] | post of 2015-06-17, now pointing to policies | the same, hand-built on the expression tree | only what jOOQ renders: not plain SQL, not JDBC, not views or procedures |
| Table mapping in the replacement API [m-tablemapping] | 3.19; commercial and marked experimental | one table for another in every statement | not examined further |

**What the security page of the policies says.** Policies do not apply to plain SQL templates, which jOOQ cannot
look into, nor to views, stored functions or statements sent past jOOQ. Whoever holds the configuration can remove
the provider. The page recommends a mechanism in the database in addition (PostgreSQL policies, Oracle's virtual
private database, views over a session variable) and says of the feature that it would be "unwise to expect it to
provide a very high level of security" [m-pol-security]. A policy never raises an error; it filters, so a forbidden
row looks like a missing row [m-pol-impl].

**Compared with 2.8.** jOOQ's render mapping is tenancy by schema, described for a schema or a database per
customer [s-rendermapping]. The tier's page rejects a schema per tenant because a schema cannot be moved to another
server, and chooses a database or a file per tenant, where no name has to be rewritten. jOOQ's row rules are the
third level of the page's table, and jOOQ's own limit for them is the tier's whole surface: statements written as
text.

## 7. What jOOQ offers and argues for plain SQL

**What it offers to someone who writes strings.**

- **A templating API.** `condition`, `field`, `table`, `query`, `resultQuery` and `fetch` take a string with
  numbered placeholders, and the arguments are bind values or other query parts, so that a fragment built by the
  DSL can be put into text and text into a DSL statement [m-plain-api] [m-plain-templ]. A small parser skips
  placeholders inside string literals, comments and quoted names [m-plain-templ]. `DSL.raw()` takes text without
  templating, since 3.18 [m-plain-raw] [notes]. The manual calls the cases that need plain SQL "rather rare"
  [m-plainsql].
- **A marker and a checker.** Every method that accepts SQL text carries the annotation `@PlainSQL`, since 3.6
  [notes] [j-plainsql]. The `jooq-checker` module, a Checker Framework and ErrorProne plug-in added in 3.9 [notes],
  rejects every call of such a method at compile time unless the calling scope is annotated with `@Allow.PlainSQL`
  [m-checker] [j-allow]. A team can so forbid text in general and permit it in named classes.
- **A parser and a parsing connection.** jOOQ parses SQL text into its expression tree [m-parser], also from a
  command line [m-parser-cli]. The parsing connection is a JDBC proxy that parses each statement of any client,
  applies jOOQ's transformations and caches the result per input string [m-parsingconn]. This is how text gets the
  transformations and the diagnostics of section 8.

**The strongest form of the argument against strings.** It has four parts.

1. **Safety is not enforced.** A statement built as a tree cannot inject. A statement built from text can, and
   nothing forces the writer to bind a value instead of concatenating it [m-injection] [m-sec-injection]. Eder's
   rule of 2020-03-04 is: never concatenate, always use a template, and hide each template behind a typed function
   of your own [b-concat]. The tier answers this part: an interpolated `SqlStatement` turns every value into a
   parameter, and no constructor takes a plain string.
2. **Dynamic SQL.** The manual counts dynamic composition, a `WHERE`, a `FROM`, a `JOIN` or a `WITH` decided at run
   time, among the largest advantages of a statement that exists as a model before it is text [m-dynamic].
3. **Everything that transforms.** Policies, render mapping, audit and computed columns, forced types and the
   emulation of `RETURNING` work on the tree and stop at a template [g-featuredeps].
4. **The compiler.** A renamed column breaks the build and not a request [b-codegen].

**Where Eder says the DSL gets in the way.** His post of 2022-12-08 names large static queries with many common
table expressions and queries developed in an SQL editor. For those he offers plain SQL templates and, as the
better choice in his view, a view or a table-valued function, because there "you profit from type safety as the
objects are compiled by the RDBMS", and the generator then gives the view a typed record [b-native]. The view is
checked by the database when it is created, which is a check at migration time *(inferred)*.

## 8. Help at execution time

| Feature | What it does | Since; editions | The tier today |
|---|---|---|---|
| `ExecuteListener` [m-listeners] | a callback at render, prepare, bind, execute and fetch; the base of loggers and profilers | 3.12; all | the provider's command logging |
| Debug logging [m-logging] | each statement with its bind values inlined, and the first rows of each result, at debug level | 3.12; all | the provider logs the statement text, and parameters by a development switch |
| Diagnostics [m-diag] [s-diag] | a JDBC proxy, usable without the rest of jOOQ, that reports patterns: more rows fetched than read [m-diag-rows], more columns fetched than read [m-diag-cols], statements that differ only in whitespace, inlined values or the length of an `IN` list [m-diag-dup], the same statement repeated on one connection [m-diag-rep] | the four named ones in all editions; later ones, such as the equi join that misses a column of a composite key (3.21) [m-diag-join], commercial | none |
| Mocking [m-mock] [m-mockfile] | a JDBC connection that answers from code or from a file of statements and results | 3.12; all | none |
| Loader [m-import] [m-import-dup] [m-import-throttle] [m-import-errors] | loads CSV, JSON or records with a choice per load: on a duplicate key update, ignore or fail; rows per statement, statements per batch, rows per commit; on an error abort or continue | 3.12; all | `InsertManyAsync` with a text suffix such as `ON CONFLICT DO NOTHING` |
| Batching [m-batch] [m-batchedconn] | a batch API, and a connection that collects consecutive identical statements into one batch without a change to the calling code | batched connection from 3.14; all | one command per row inside one transaction |
| Transactions [m-tx] | `transaction(lambda)`: an exception rolls back, the lambda receives the configuration to use, and a nested call becomes a savepoint where the provider supports it | 3.12; all | the session's transaction |

Eder's use of the diagnostics, in a post of 2022-01-11: switch them on in integration tests to find N+1 queries,
"not necessarily in production", because every statement is parsed. His criterion is that one transaction rarely
has a reason to run the same statement twice [b-diag].

On mocking the manual warns in capitals that it is "NOT RECOMMENDED to emulate an entire database" and sends
integration tests to a real database [m-mock].

## 9. Paging

**The seek clause.** `seek(values)` after `orderBy(...)` takes the values of the last row of the previous page and
renders the predicate, as a row value comparison `(value, id) > (2, 533)` where the database has one and as an
expanded form elsewhere. It keeps the page predicate apart from the query's own conditions and cannot be combined
with `OFFSET` [m-seek]. It was added in 3.3 [notes]. Two settings of 3.18 exist for optimisers that do worse on one
form: one expands the row comparison into `value > 2 OR value = 2 AND id > 533`, the other adds the redundant
`value >= 2` that an index on the first column can use [s-seek] [notes]. Sort columns with `NULLS FIRST` or `NULLS
LAST` were handled correctly only from 3.21 [notes].

**Eder's reasons** [b-seek] [b-pagination] [b-keysets] [b-pagemeta]:

- `OFFSET` makes the database produce and discard every skipped row, so the cost grows with the page number. A seek
  costs the same for every page when an index matches the order.
- The order has to be unambiguous. Without a unique column at its end a row with the same sort value as the page's
  last row is "lost between pages" [b-seek].
- A page reached by seek does not shift when rows are inserted before it.
- The price is that there is no page number. His position is that users need "next" and seldom page 317 or an exact
  total, and that the exact total is the hidden cost of most paging [b-pagination].
- When page numbers are needed over stable data, the boundaries of all pages can be computed once with a window
  function and each page then reached by seek [b-keysets].
- When offset paging and a total are needed, the total and the page's metadata come from the same statement through
  window functions such as `COUNT(*) OVER ()`, not from a second query [b-pagination] [b-pagemeta].

The framework's published pagination already has most of this on the EF tier: keyset as the default, a diagnostic
for a keyset without a unique last column, non-nullable sort columns only, a row value predicate on PostgreSQL with
a portable fallback. What jOOQ adds for the fragments proposed in 2.2 is the redundant leading predicate as an
option, the total from a window function in the page's own statement, and cached page boundaries as the way to
offer page numbers over a keyset.

## 10. Eder's positions that are not tied to one feature

- **The database comes first and outlives the application.** jOOQ assumes the database exists and sets no rule for
  keys, normal forms or the shape of the objects a row is read into. The manual's reason is that client
  applications are rewritten in the next language while "your database stays" [m-dbfirst]. One truth for the
  schema, written as DDL [b-truth].
- **jOOQ is not an ORM and does not want to become one.** "jOOQ is not a replacement for JPA" [m-jpa]. The manual
  says what an ORM is for: loading an object graph, changing it and storing it back, with the order of the
  statements, their batching and the locking worked out by the tool. It says jOOQ has some of those answers only,
  and that JPA is the fit when a graph is persisted [m-jpa]. The DAO issue shows the line from the other side: the
  type attracted requests that each fit a few users, and the author's answer was to keep the library to SQL and
  leave what is built on top to its users [i-5984].
- **When an ORM is right.** His post of 2015-03-24 asks two questions: does the data model drive the application,
  and are the writes complex. Storing a graph of twenty entities with optimistic locking is work for an ORM. Most
  applications read far more than they write, and their writes are simple. "Writing CRUD with SQL is boring", which
  is why jOOQ has records at all [b-hibernate].
- **Think in sets, and use both tools where both problems exist.** The manual's page for readers from JPA separates
  transitions of an entity's state, where it says JPA is strong, from transformations of sets of data, where SQL
  is, and says neither is the better one. Its advice for jOOQ is one statement over many rows, not a loop over
  single rows [m-setbased]. The round-trip post gives the measurement [b-roundtrips], and the DAO post the pattern
  to avoid [b-dao].
- **No cache in the query layer.** "the query layer is the wrong place to cache any data" [m-caches]. A record is
  not tracked by a session [m-stateless].
- **Views, functions and procedures are an API.** A complex static query belongs into a view or a table-valued
  function, where the database checks it and the generator types it [b-native]. Stored procedures get generated
  typed calls [m-procs]. Eder recommends them, if only for performance [b-codegen], and argues that logic which
  touches many rows belongs next to the data [b-roundtrips].
- **Natural keys where they are the row's identity.** The manual lists a surrogate key on a relationship table
  among the things not to do: the two foreign keys are the key [m-surrogate].

## 11. What this says about the SQL tier

### (a) Ideas the tier's pages do not have and that need no DSL

Each with what it would cost.

1. **A version stamp in the snapshot** [g-versionprov]. The snapshot records the newest migration it was written
   from, and the generator reports a diagnostic when the project holds a newer script. That is a staleness check
   without a database. Cost: small. The generator must see the script names, and a code step or an EF step of the
   plan needs an identifier of its own.
2. **The snapshot tool of ADR-0058 run by the build when a script changed** [g-gradle-migrate] [m-flyway]
   [b-testcontainers]. jOOQ's Gradle plugin declares the migration scripts as inputs of the generation task. A
   build target with the scripts as inputs and the snapshot as output would run the tool before the generator, and
   only then. It removes the deadlock of the open question "Where the commands live" for SQL steps. Cost: a
   container at build time on every developer machine and in CI, and code steps and EF steps stay with the
   application, so the plan has to say which steps the snapshot depends on.
3. **Views and set-returning functions as records from the schema** [b-native] [g-tvf]. A projection of a joined
   query, which 5.2 leaves hand-written "until the described queries can write it", gets a generated record today
   if the query is a view. The database checks the view when the migration creates it. Cost: views become migration
   objects that must be dropped and created in order, and the snapshot must carry views and the nullability of
   their columns, which PostgreSQL does not report for a view *(from memory, not verified)*.
4. **Rules that cover many columns** [g-forced-match]. A converter, a version column or a generated column declared
   once for every column of a database type, a domain or a name pattern, at assembly level. Cost: a second place
   where mapping is declared, and a precedence rule against a declared property.
5. **A key type that foreign keys share** [g-emb-keys]. The generated key of `Order` also types `order_id` on its
   child records, so `Order.ByKey` cannot be given the key of another record. Cost: the snapshot must carry foreign
   keys, a typed key in a DTO needs a converter for JSON, and it interacts with the strongly typed id of 2.4.
6. **An enum checked against its constraint** [g-syn-enums]. With an enum stored as text, the drift check compares
   the C# enum's names with the column's `CHECK (col IN (...))` or with a PostgreSQL enum type. Cost: the snapshot
   carries check constraints, and parsing a check expression is only reliable for the simple `IN` form.
7. **`[SqlGenerated]`, the key and nullability derived or verified from the schema** [g-readonly] [g-syn-pks].
   Identity columns, generated columns and the columns of a view are known to the snapshot. The drift check can
   report a property that should be marked, and should accept a declared key that matches any unique constraint,
   not only the primary key [j-updatable]. Cost: rules in the drift check; a column with a default is not the same
   as a generated column, so a default alone must not imply the attribute.
8. **A column left to its default for one insert** [j-updatable] [b-changed]. jOOQ decides per call whether a
   column is sent. On the tier a column with a default is either always sent or, marked `[SqlGenerated]`, never.
   Cost: an insert form that names the columns to leave out, or the decision that this stays hand-written SQL.
9. **Database comments as XML documentation of generated properties** [b-codegen]. Cost: a comment column in the
   snapshot; trivial once records come from the schema.
10. **A way to leave a column out of a generated record** [notes]. jOOQ's hidden columns serve the phase in which a
    column is still in the table and no longer used. A rolling deployment on several nodes has that phase for every
    dropped column. Cost: an exclusion list on the record attribute.
11. **A marker for columns whose values must not be logged** [notes]. jOOQ 3.21 redacts marked columns in debug
    output. It is one concrete use for the "Personal data" marker of the open questions. Cost: the marker, and a
    parameter logger of the tier's own, since the provider's logger knows no columns.
12. **Diagnostics on the session, in tests** [m-diag-rep] [m-diag-cols] [m-diag-rows] [b-diag]. Count identical
    command texts per session and report a repetition above a threshold as an N+1; report a result column that no
    mapper read; report a reader that was closed before its end. The tier's statements are parameterised, so equal
    text means equal statement without a parser. Cost: counters in the session behind a switch the test fixture of
    2.6 sets; false positives for a deliberate loop need an opt-out.
13. **Nested rows as JSON arrays** [b-nesting]. For the JSON aggregation of 2.5, a JSON array per row with a
    generated positional reader avoids repeated column names. Cost: a second generated reader per record, and the
    SQL a developer writes must list the columns in the generated order, which a generated fragment like
    `Order.Select` would have to supply.
14. **The size rule for related rows in the documentation** [b-nesting]. One parent: aggregation in the statement.
    A whole set: one query per level. Cost: a paragraph, and a measurement of the tier's own for a page of parents,
    which Eder's post does not have.
15. **An analyzer in the role of `@PlainSQL` and `@Allow.PlainSQL`** [m-checker]. `SqlStatement.Verbatim` is where
    text that is not a compile-time literal can enter a statement. An analyzer that reports such a call outside an
    allowed scope gives a team the same switch. Cost: one analyzer and one attribute.
16. **Options of the pagination fragments** [s-seek] [b-pagemeta] [b-keysets]. The redundant leading predicate, the
    total as `count(*) over ()` in the page's statement, and cached boundaries for page numbers. Cost: small each;
    the window count changes the shape of the row that is read.
17. **Loader options for `InsertManyAsync`** [m-import-dup] [m-import-throttle] [m-import-errors]. On a duplicate
    key update, ignore or fail as a typed option in place of a text suffix; rows per statement; rows per commit.
    Cost: the upsert text exists from spec 0010; multi-row statements need a generated text per batch size.
18. **One timestamp per transaction** [g-computed]. If the key statements stamp created and updated columns, the
    value should be taken once per transaction and not per statement, so that rows written together carry the same
    time. Cost: a field on the session.

### (b) Where jOOQ contradicts ADR-0137, spec 0010 or the SQL tier page

1. **The whole-row update.** FR-004 writes every column. Eder calls that inefficient and shows where it does harm:
   next to any column that another statement maintains, such as a counter, a column a trigger watches or a column a
   set-based update writes [b-changed]. jOOQ never writes a column that was not set. On the tier the partial update
   is the form that matches his reasoning, and the whole-row form writes back values that were loaded earlier,
   which is safe only with a version or when nothing else writes the row *(inferred)*. Spec 0010 ranks the
   whole-row form first (P1) and the partial form second (P2).
2. **Timestamps stamped by the key statements (2.2).** jOOQ's own page for the same feature recommends a trigger or
   a database feature so that no statement can bypass it [g-audit]. On jOOQ the client-side feature at least covers
   DSL statements. On the tier every statement that is not a key statement is hand-written, so an `UPDATE` with
   another predicate leaves `updated_at` stale. The page uses exactly this argument against a tenant predicate and
   a deleted flag (2.2, 2.8, 2.9) and does not apply it to timestamps. Its section 5.2 rejects audit triggers for
   field-level capture, which is a different question.
3. **Attributes on each record as the place for key, version and generated columns.** jOOQ takes all three from the
   schema or from one rule in the generator's configuration [g-versionfields] [g-readonly] [g-syn-pks]. Spec 0010
   makes each record repeat what the snapshot will know, and puts the comparison out of scope. Once records are
   generated from the schema (2.3) the attributes have no property to sit on unless the property is declared by
   hand, which the page calls the exception *(inferred)*.
4. **A record with a version cannot be upserted (FR-024).** jOOQ's `merge()` does not refuse; it runs an insert or
   an update [j-updatable] [src-updatable]. jOOQ can do so because the record knows whether it was fetched. The
   contradiction is in the outcome, not in the reasoning.
5. **Locking is always on for a versioned record.** In jOOQ it is a setting that is off by default, and the version
   column is still maintained when it is off [s-lock]. The pages read give no reason. The spec's choice is the
   stricter one.
6. **A conflict told from a missing row at the cost of a second query.** jOOQ reports both as one exception on the
   versioned path and does not ask [src-updatable] [j-datachanged]. ADR-0137 rejected exactly that, knowingly.
7. **Children by keys first (2.5).** For one parent, which is what a handler that loads an order with its lines
   does, Eder's measurements put aggregation in the statement ahead, with less code and one round trip, and his
   manual accepts any nesting that is one round trip [b-nesting] [m-nplus1]. For whole sets and for a tool that
   generates the queries he recommends what the page builds first. So the order of 2.5 is contradicted for the
   small case and supported for the large one.
8. **Key statements as a habit.** The manual recommends sparing use of its nearest counterpart, the DAO, and Eder's
   post shows the row-by-row style it leads to [m-daos] [b-dao]. Spec 0010's success criterion is a handler without
   statement text. Eder's criterion is the number of statements and round trips. The common shape the survey found
   in 5.1, load, change, save, is the row-by-row habit his post warns about *(inferred)*.
9. **A committed snapshot with nothing that checks its age.** The manual treats checked-in and derived generation
   as equal choices and names the cost of the first: it can go out of sync with the schema [g-vcs]. Neither the
   snapshot paragraph of ADR-0058 nor section 2.3 names a check that the committed snapshot is as new as the
   scripts. Idea 1 of list (a) is jOOQ's answer.
10. **`db migrate` as the writer of the snapshot (2.6 and the open question).** jOOQ writes the generator's input
    from the scripts and a throwaway database, before compilation and without the application [b-testcontainers]
    [m-flyway]. ADR-0058 describes the same. The page's later wording, in which the application's own command
    rewrites the snapshot, is what creates the ordering problem its open question names *(inferred)*.
11. **Converters and differences declared per property (2.3, 2.4).** jOOQ's argument for a rule in the generator is
    that one query cannot forget it [b-codegen]. A converter on a property of one record can be missing on the same
    column type in the next record.
12. **Plain SQL as the normal case.** The manual calls it rare, marks every such method and ships a checker that
    forbids it [m-plainsql] [m-checker]. This is the known difference of ADR-0058 and is listed for completeness.
    The part of the argument the tier has not answered is the fourth of section 7, the compiler: a renamed column
    in a composed statement is found at run time, and the described queries of 2.3 cover fixed text only.

### (c) Where jOOQ supports them

1. **A store per tenant, and no predicate to forget (2.8, 2.9).** Every rewriting feature of jOOQ, policies, render
   mapping, audit and computed columns, is documented as not reaching plain SQL [g-featuredeps] [m-pol-security],
   and the policies' own page advises a mechanism in the database in addition. A tier of hand-written statements
   cannot have such a feature at all, which is the page's reasoning.
2. **The live database as the source of the schema, and no parsing of migration scripts.** Eder recommends the real
   product in a container over every source without a connection, which is the tool ADR-0058 describes
   [b-testcontainers]. `LiquibaseDatabase` is deprecated in 3.21, though for a licence reason [i-19353].
3. **A committed description of the schema that generation reads without a database.** `XMLDatabase` is that
   [g-xml].
4. **Insert, update and upsert as separate calls, with the upsert decided in the database** [m-insert] [m-update]
   [m-merge]. The DAO has no `store` [j-dao].
5. **A partial update that writes named columns** is what jOOQ's records do by default [j-updatable] [b-changed].
6. **An assignment carries a value, and an expression stays SQL (FR-022).** Eder's own advice for a counter is the
   hand-written `UPDATE` with the expression [b-changed].
7. **Reading back through `RETURNING`** [s-retall] [m-identity].
8. **Composite keys from the first version.** jOOQ's records have them and its DAOs still do not [m-daos], and the
   manual argues for natural composite keys on relationship tables [m-surrogate].
9. **No change of the key through the statements.** jOOQ's default is the same [s-updpk].
10. **`DeleteAsync(key)` without a version and `DeleteAsync(row)` with it.** jOOQ has the same split between a
    statement and a record [m-delete] [j-dao].
11. **On SQLite a version needs a column.** jOOQ's mode without a column depends on a row lock SQLite does not have
    [src-updatable] [j-updatable].
12. **No session, no cache, no change tracking** [m-stateless] [m-caches].
13. **A real database in tests and no mock** [m-mock].
14. **No migration drafted by comparing two models.** jOOQ's own schema diff cannot detect a rename [m-diff].
15. **The script as the one truth** [b-truth] [m-dbfirst].
16. **Keyset paging as the default, with a unique last column** [b-seek] [m-seek].
17. **Provider types outside the core.** jOOQ keeps the PostgreSQL types in a module of their own [m-exttypes].
18. **Stopping short of an ORM.** jOOQ draws the same line and gives the same reason: persisting a graph is another
    tool's work [m-jpa].

## 12. What could not be verified

- **How the DAO deprecation issue was resolved.** Its body proposes the deprecation, its state is closed with the
  milestone 3.14.0, and the type exists in 3.21. The comments were not read [i-5984].
- **Exactly which columns a DAO `update` writes.** The source builds a record from the POJO and then resets flags
  for some not-null columns; that rule was not followed into the helper it calls [src-dao]. The sentence in section
  1 rests on Eder's post of 2017.
- **Whether jOOQ computes the next version in the client or in the statement.** The manual says jOOQ increments it
  [m-lock]; the method that does it is in a superclass that was not read.
- **Whether a DSL statement leaves a version column alone.** Concluded from one sentence of the Javadoc
  [j-updatable]; no page says it outright.
- **The version of the two source files.** They were read on `main`, which is presumably the development version
  3.22 *(inferred)*.
- **First versions below 3.12.** The manual lists no older version, so the age of render mapping, forced types,
  DAOs, mocking, the loader and optimistic locking is "3.12 or earlier".
- **Edition of the basic comment-to-Javadoc generation and of hidden and redacted columns in detail.** The comments
  page read is the one for synthetic comments. Hidden and redacted columns were taken from the release notes; their
  manual pages were downloaded and not read in full.
- **The measurements.** The benchmark figures are Eder's, on his machine, on a small sample database, relative per
  product. No independent measurement was looked for.
- **Eder's reasons for several defaults.** The pages read give no reason for optimistic locking being off by
  default, for reading back only the identity, or for `store()` deciding by origin. Those cells say "none on the
  pages read".
- **How the tier's own pagination counts for an offset page**, and so whether the window count of idea 16 would
  save a round trip there, was not checked in the source.
- **Whether PostgreSQL reports nullability for the columns of a view.** Idea 3 names this as a cost *(from memory,
  not verified)*.
- **Which limitations of embeddable types remain in 3.21.** The manual calls the feature very complex
  [g-embeddable]; this note checked only that the issue tracking the known limitations is closed [i-10527].

## Sources

All accessed 2026-12-05.

[m-crud]: https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/simple-crud/
[m-store]: https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/simple-crud/crud-store/
[m-insert]: https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/simple-crud/crud-insert/
[m-update]: https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/simple-crud/crud-update/
[m-delete]: https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/simple-crud/crud-delete/
[m-merge]: https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/simple-crud/crud-merge/
[m-refresh]: https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/simple-crud/crud-refresh/
[m-flags]: https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/internal-flags/
[m-identity]: https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/identity-values/
[m-nonupdatable]: https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/non-updatable-records/
[m-reclistener]: https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/crud-record-listener/
[m-batchcrud]: https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/batch-execution-for-crud/
[m-lock]: https://www.jooq.org/doc/latest/manual/sql-execution/crud-with-updatablerecords/optimistic-locking/
[m-daos]: https://www.jooq.org/doc/latest/manual/sql-execution/daos/
[s-dirty]: https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-dirty-tracking/
[s-unchanged]: https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-unchanged-records/
[s-updpk]: https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-updatable-primary-keys/
[s-retid]: https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-return-identity-on-store/
[s-retall]: https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-return-all-on-store/
[s-retdefault]: https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-return-default-on-store/
[s-retcomputed]: https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-return-computed-on-store/
[s-lock]: https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-optimistic-locking/
[s-readonly]: https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-readonly-columns/
[s-rendermapping]: https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-render-mapping/
[s-seek]: https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-seek-clause/
[s-diag]: https://www.jooq.org/doc/latest/manual/sql-building/dsl-context/custom-settings/settings-diagnostics-connection/
[g-versionfields]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-record-version-timestamp-fields/
[g-forced]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-forced-types/
[g-forced-match]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-forced-types/codegen-database-forced-types-matching/
[g-forced-conv]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-forced-types/codegen-database-forced-types-converter/
[g-forced-enum]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-forced-types/codegen-database-forced-types-enum-converter/
[g-forced-jackson]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-forced-types/codegen-database-forced-types-jackson-converter/
[g-forced-binding]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-forced-types/codegen-database-forced-types-binding/
[g-computed]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-forced-types/codegen-database-forced-types-computed/
[g-audit]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-forced-types/codegen-database-forced-types-audit/
[g-embeddable]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-embeddable-types/
[g-emb-keys]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-embeddable-types/codegen-embedded-keys/
[g-emb-domains]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-embeddable-types/codegen-embedded-domains/
[g-emb-columns]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-embeddable-types/codegen-embedded-columns/
[g-syn-pks]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-synthetic-objects/codegen-database-synthetic-pks/
[g-syn-uks]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-synthetic-objects/codegen-database-synthetic-uks/
[g-syn-fks]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-synthetic-objects/codegen-database-synthetic-fks/
[g-syn-ids]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-synthetic-objects/codegen-database-synthetic-ids/
[g-syn-enums]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-synthetic-objects/codegen-database-synthetic-enums/
[g-syn-readonly]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-synthetic-objects/codegen-database-synthetic-readonly-columns/
[g-readonly]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-readonly-columns/
[g-comments]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-comments/
[g-tvf]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-table-valued-functions/
[g-versionprov]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-advanced/codegen-config-database/codegen-database-version-providers/
[g-featuredeps]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-feature-dependencies/
[g-pojos]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-object-types/codegen-pojos/
[g-daos]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-object-types/codegen-daos/
[g-procedures]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-object-types/codegen-procedures/
[g-naming]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-object-naming/
[g-sources]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-meta-sources/
[g-ddl]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-meta-sources/codegen-ddl/
[g-jpa]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-meta-sources/codegen-jpa/
[g-xml]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-meta-sources/codegen-xml/
[g-liquibase]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-meta-sources/codegen-liquibase/
[g-vcs]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-version-control/
[g-gradle-migrate]: https://www.jooq.org/doc/latest/manual/code-generation/codegen-execution/codegen-gradle/codegen-gradle-data-change-management/
[m-flyway]: https://www.jooq.org/doc/latest/manual/getting-started/tutorials/jooq-with-flyway/
[m-diff]: https://www.jooq.org/doc/latest/manual/sql-building/schema-diff/
[m-interpreter]: https://www.jooq.org/doc/latest/manual/sql-building/sql-interpreter/
[m-exttypes]: https://www.jooq.org/doc/latest/manual/sql-building/data-types/extended-data-types/
[m-readonly]: https://www.jooq.org/doc/latest/manual/sql-building/column-expressions/readonly-columns/
[m-multiset]: https://www.jooq.org/doc/latest/manual/sql-building/column-expressions/multiset-value-constructor/
[m-nested]: https://www.jooq.org/doc/latest/manual/sql-building/column-expressions/nested-records/
[m-adhoc]: https://www.jooq.org/doc/latest/manual/sql-execution/fetching/ad-hoc-converter/
[m-jpa-onetomany]: https://www.jooq.org/doc/latest/manual/coming-from-jpa/from-jpa-onetomany/
[m-nplus1]: https://www.jooq.org/doc/latest/manual/reference/dont-do-this/dont-do-this-n-plus-one/
[m-policies]: https://www.jooq.org/doc/latest/manual/sql-building/queryparts/policies/
[m-pol-impl]: https://www.jooq.org/doc/latest/manual/sql-building/queryparts/policies/policies-implementation/
[m-pol-inherit]: https://www.jooq.org/doc/latest/manual/sql-building/queryparts/policies/policies-inheritance/
[m-pol-security]: https://www.jooq.org/doc/latest/manual/sql-building/queryparts/policies/policies-security/
[m-tablemapping]: https://www.jooq.org/doc/latest/manual/sql-building/model-api/model-api-replacement/replacement-table-mapping/
[m-plainsql]: https://www.jooq.org/doc/latest/manual/sql-building/plain-sql/
[m-plain-api]: https://www.jooq.org/doc/latest/manual/sql-building/plain-sql/plain-sql-api/
[m-plain-templ]: https://www.jooq.org/doc/latest/manual/sql-building/plain-sql/plain-sql-templating-language/
[m-plain-raw]: https://www.jooq.org/doc/latest/manual/sql-building/plain-sql/plain-sql-raw-templates/
[m-injection]: https://www.jooq.org/doc/latest/manual/sql-building/bind-values/sql-injection/
[m-sec-injection]: https://www.jooq.org/doc/latest/manual/reference/security/security-sql-injection/
[m-checker]: https://www.jooq.org/doc/latest/manual/sql-building/checker-framework/
[m-dynamic]: https://www.jooq.org/doc/latest/manual/sql-building/dynamic-sql/
[m-parser]: https://www.jooq.org/doc/latest/manual/sql-building/sql-parser/
[m-parser-cli]: https://www.jooq.org/doc/latest/manual/sql-building/sql-parser/sql-parser-cli/
[m-parsingconn]: https://www.jooq.org/doc/latest/manual/sql-execution/parsing-connection/
[m-listeners]: https://www.jooq.org/doc/latest/manual/sql-execution/execute-listeners/
[m-logging]: https://www.jooq.org/doc/latest/manual/sql-execution/logging/
[m-diag]: https://www.jooq.org/doc/latest/manual/sql-execution/diagnostics/
[m-diag-rows]: https://www.jooq.org/doc/latest/manual/sql-execution/diagnostics/diagnostics-too-many-rows/
[m-diag-cols]: https://www.jooq.org/doc/latest/manual/sql-execution/diagnostics/diagnostics-too-many-columns/
[m-diag-dup]: https://www.jooq.org/doc/latest/manual/sql-execution/diagnostics/diagnostics-duplicate-statements/
[m-diag-rep]: https://www.jooq.org/doc/latest/manual/sql-execution/diagnostics/diagnostics-repeated-statements/
[m-diag-join]: https://www.jooq.org/doc/latest/manual/sql-execution/diagnostics/diagnostics-incomplete-equi-join/
[m-mock]: https://www.jooq.org/doc/latest/manual/sql-execution/mocking-connection/
[m-mockfile]: https://www.jooq.org/doc/latest/manual/sql-execution/mock-file-database/
[m-import]: https://www.jooq.org/doc/latest/manual/sql-execution/importing/
[m-import-dup]: https://www.jooq.org/doc/latest/manual/sql-execution/importing/importing-options/import-option-duplicates/
[m-import-throttle]: https://www.jooq.org/doc/latest/manual/sql-execution/importing/importing-options/importing-option-throttling/
[m-import-errors]: https://www.jooq.org/doc/latest/manual/sql-execution/importing/importing-options/import-option-errors/
[m-batch]: https://www.jooq.org/doc/latest/manual/sql-execution/batch-execution/
[m-batchedconn]: https://www.jooq.org/doc/latest/manual/sql-execution/batched-connection/
[m-tx]: https://www.jooq.org/doc/latest/manual/sql-execution/transaction-management/
[m-seek]: https://www.jooq.org/doc/latest/manual/sql-building/sql-statements/select-statement/seek-clause/
[m-dbfirst]: https://www.jooq.org/doc/latest/manual/coming-from-jpa/from-jpa-database-first/
[m-jpa]: https://www.jooq.org/doc/latest/manual/getting-started/jooq-and-jpa/
[m-setbased]: https://www.jooq.org/doc/latest/manual/coming-from-jpa/from-jpa-set-based-thinking/
[m-caches]: https://www.jooq.org/doc/latest/manual/coming-from-jpa/from-jpa-caches/
[m-stateless]: https://www.jooq.org/doc/latest/manual/coming-from-jpa/from-jpa-statelesssession/
[m-surrogate]: https://www.jooq.org/doc/latest/manual/reference/dont-do-this/dont-do-this-schema-surrogate-keys/
[m-procs]: https://www.jooq.org/doc/latest/manual/sql-execution/stored-procedures/
[j-updatable]: https://www.jooq.org/javadoc/latest/org.jooq/org/jooq/UpdatableRecord.html
[j-record]: https://www.jooq.org/javadoc/latest/org.jooq/org/jooq/Record.html
[j-dao]: https://www.jooq.org/javadoc/latest/org.jooq/org/jooq/DAO.html
[j-datachanged]: https://www.jooq.org/javadoc/latest/org.jooq/org/jooq/exception/DataChangedException.html
[j-policy]: https://www.jooq.org/javadoc/latest/org.jooq/org/jooq/Policy.html
[j-plainsql]: https://www.jooq.org/javadoc/latest/org.jooq/org/jooq/PlainSQL.html
[j-allow]: https://www.jooq.org/javadoc/latest/org.jooq/org/jooq/Allow.PlainSQL.html
[notes]: https://www.jooq.org/notes
[src-updatable]: https://raw.githubusercontent.com/jOOQ/jOOQ/main/jOOQ/src/main/java/org/jooq/impl/UpdatableRecordImpl.java
[src-dao]: https://raw.githubusercontent.com/jOOQ/jOOQ/main/jOOQ/src/main/java/org/jooq/impl/DAOImpl.java
[i-5984]: https://github.com/jOOQ/jOOQ/issues/5984
[i-10527]: https://github.com/jOOQ/jOOQ/issues/10527
[i-12494]: https://github.com/jOOQ/jOOQ/issues/12494
[i-19353]: https://github.com/jOOQ/jOOQ/issues/19353
[b-changed]: https://blog.jooq.org/orms-should-update-changed-values-not-just-modified-ones/
[b-dao]: https://blog.jooq.org/to-dao-or-not-to-dao/
[b-codegen]: https://blog.jooq.org/why-you-should-use-jooq-with-code-generation/
[b-testcontainers]: https://blog.jooq.org/using-testcontainers-to-generate-jooq-code/
[b-truth]: https://blog.jooq.org/truth-first-or-why-you-should-mostly-implement-database-first-designs/
[b-computed]: https://blog.jooq.org/create-dynamic-views-with-jooq-3-17s-new-virtual-client-side-computed-columns/
[b-multiset]: https://blog.jooq.org/jooq-3-15s-new-multiset-operator-will-change-how-you-think-about-sql/
[b-nesting]: https://blog.jooq.org/the-performance-of-various-to-many-nesting-algorithms/
[b-middleware]: https://blog.jooq.org/stop-mapping-stuff-in-your-middleware-use-sqls-xml-or-json-operators-instead/
[b-roundtrips]: https://blog.jooq.org/the-cost-of-jdbc-server-roundtrips/
[b-rls]: https://blog.jooq.org/implementing-client-side-row-level-security-with-jooq/
[b-concat]: https://blog.jooq.org/never-concatenate-strings-with-jooq/
[b-native]: https://blog.jooq.org/when-to-use-jooq-and-when-to-use-native-sql/
[b-diag]: https://blog.jooq.org/using-jooqs-diagnosticsconnection-to-detect-n1-queries/
[b-seek]: https://blog.jooq.org/faster-sql-paging-with-jooq-using-the-seek-method/
[b-keysets]: https://blog.jooq.org/faster-sql-pagination-with-keysets-continued/
[b-pagination]: https://blog.jooq.org/why-most-programmers-get-pagination-wrong/
[b-pagemeta]: https://blog.jooq.org/calculating-pagination-metadata-without-extra-roundtrips-in-sql/
[b-hibernate]: https://blog.jooq.org/jooq-vs-hibernate-when-to-choose-which/
