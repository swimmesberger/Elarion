---
type: Architecture Decision Record
title: "ADR-0137: The SQL tier generates the statements by key"
description: "A SQL record may declare its key; the generator then writes find, update, delete, upsert and a partial update whose only predicate is that key, with the record's version when it has one, and reports a lost update as a value. A whole-row update without a version is called an overwrite. Every other statement stays hand-written."
status: stable
---
# ADR-0137: The SQL tier generates the statements by key

- Status: Accepted (implemented 2026-12-06)
- Date: 2026-12-05
- Amends: [ADR-0058](0058-aot-sql-row-mapping.md) (its sentence "nothing generated ever contains a predicate", and
  its deferral of a statement generator and of versioned concurrency)
- Related: [The SQL tier as the main path](../sql-tier.md) (gap 2.1, and the gaps that build on this one),
  [Data-layer choices in other frameworks](../research/2026-12-05-data-layer-choices-in-other-frameworks.md)
  (section 2), [Concurrency control](../concurrency.md) (sections 4.4 and 4.5),
  [What jOOQ does around its DSL](../research/2026-12-05-what-jooq-does-around-its-dsl.md) (section 11),
  [spec 0010](../../specs/0010-sql-key-statements.md)

## Context

ADR-0058 drew the line of the SQL tier at the predicate. The generator writes a row mapper, column constants, a
full-row `INSERT` and a `SELECT` list, and "nothing generated ever contains a predicate". The same ADR left a
statement generator and versioned concurrency out of its first version, each to return "only on demonstrated
consumer need, as its own decision". This is that decision.

The need has been shown in three ways.

- **A record has no identity.** `[SqlRecord]` knows a table and its columns and no key. The tier therefore cannot
  load one row, update it or delete it without the application writing the statement, cannot read back a value
  the database assigned, and cannot refuse a lost update.
- **Applications write these statements by hand, over and over.** The one surveyed application on the tier holds
  about a hundred `UPDATE` and a hundred `DELETE` statements; the ones read were by key
  ([The SQL tier as the main path](../sql-tier.md), section 5.1).
- **Everything else the tier is meant to gain stands on a key.** The framework's own stores on the SQL session
  (decision 14 of [Next generation](../next-gen.md)), archive tables, timestamps, and the store per tenant's
  catalog all need "this row" as something the generator knows.

The precedents agree that a key is not where an ORM begins. Dapper.Contrib (`Get`, `Insert`, `Update`, `Delete`
by an attributed key) and jOOQ's `UpdatableRecord` generate exactly these statements over plain SQL. Every
framework read also ships an update of some columns by key, and documents what it bypasses: callbacks and
`updated_at` in Rails, events in Laravel, signals in Django, concurrency control in EF Core.

## Decision

**The only predicate the generator writes is the key of a record, with the record's version when it has one.**
That replaces "nothing generated ever contains a predicate". What the old sentence protected stays protected: no
generated statement has a meaning that depends on a translation the developer cannot see. A key statement has
one meaning, and it is the same for every record.

1. **A record declares its key.** `[SqlKey]` marks one property or several; several form a composite key in
   declaration order. A record without a key keeps working as today and has no key statements.
2. **The generated statements are five.** Find by key; update the whole row by key; delete by key; upsert on the
   key; and a partial update, which assigns values to named columns of the row with that key. They are called
   **key statements**. They run on the SQL session and join its transaction, like the insert that exists.
3. **A key is named by the record.** The record gains a factory for its key (`Order.ByKey(id)`), and the
   statements take what it returns. The record's type and the key's shape follow from that one argument, for a
   single and for a composite key alike.
4. **A key assigned in code and a key the database assigns are equals.** `[SqlGenerated]` marks a column whose
   value the database supplies. Insert and update leave it out and read it back, and return the row as stored.
5. **A version makes a lost update visible.** `[SqlVersion]` marks one column. Update and delete of a row
   compare it; a row changed in between is reported, not overwritten. A version is either a number the
   statements increment, or a value the database maintains, which on PostgreSQL may be the system column `xmin`.
6. **A lost update and a missing row are values, not exceptions.** Update and delete of a row return a result:
   not found when no row has the key, a conflict with the code `concurrency.conflict` when the row exists with
   another version. A handler returns that result as it is. A find may name the version its caller expects and
   then returns the same result, so that an edit a person made is compared with the version their screen showed.
7. **A whole-row update needs a version, or says what it does.** The update of a whole row writes every column,
   also the ones the handler never meant to touch, with the values of its earlier read. `UpdateAsync` with a row
   therefore exists for a record with a version only. jOOQ's records avoid the problem by writing only the
   columns that were set; an immutable record does not know which were. A record without one has the partial update and
   `OverwriteAsync`, whose name says that whatever was written in between is lost.
8. **A partial update assigns values and nothing else.** The record gains one typed assignment per column
   (`Order.Set.Status(value)`). An assignment carries a value, never an expression: `count = count + 1` stays
   hand-written SQL. The partial update increments a numeric version, so a concurrent whole-row update notices
   it.
9. **Every other statement stays hand-written.** A predicate other than the key, a join, an ordering, a set-based
   update, and loading several rows by their keys are not generated by this decision. (Amended by
   [ADR-0155](0155-a-deleted-row-moves-to-an-archive-table.md): a set-based move into an archive table with the
   caller's predicate, and the purge of an archive by its own `archived_at`. Amended by
   [ADR-0157](0157-rows-and-children-are-loaded-by-keys.md): loading several rows by their keys, and the children of
   a set of parents by a declared foreign key. Amended by
   [ADR-0250](0250-a-sql-record-inserts-the-rows-of-a-query-by-column-name.md): the insert from a query, the caller's
   query between the record's column lists, with the conflict clause from the key.)

The rule in `.github/instructions/framework.instructions.md` ("not an ORM: no change tracking, LINQ, reflection
fallback, or query-builder DSL") is unchanged and still holds. When this ADR is accepted, the rule gains the
sentence of this decision, so that the next generated statement is measured against it.

## Consequences

- `InsertAsync` returns the row as stored and no longer the number of affected rows. This breaks callers; the
  branch this is built on does not keep backward compatibility.
- A handler that loads a row, changes it and saves it needs no SQL of its own, and a handler that sets one column
  needs none either. Both forms keep the version true, which a hand-written `UPDATE` does not.
- The generator emits more per record. The benchmark gate of ADR-0058 applies to the key statements as it does to
  the read path: no reflection, no boxing of key values, one statement text per record and shape.
- Two more names are reserved on a record (`ByKey`, `Set`), beside `SqlMapper`, `Table` and `Select`.
- Reading a generated column back needs `RETURNING`, which both providers have (SQLite since 3.35).
- `xmin` exists on PostgreSQL only. A record that uses it does not run on SQLite; a numeric version runs on both.
- A table whose rows are loaded, changed and saved whole needs a version: a column, or `xmin`. That is a cost on
  every such table and the point of the decision. A lookup table that is written by upsert or overwrite needs
  none.
- A partial update by key checks nothing. A value computed from an earlier read and assigned through it can be
  stale; the form that takes the row compares its version.
- The line is now a sentence that needs judgement where the old one needed none. "By key" is easy to check;
  the pressure will be for "by key and one more condition". That is a hand-written statement.

## Decided while building

Recorded in full in the [plan](../../specs/0010-sql-key-statements.plan.md#decisions-taken-while-building); these
are the ones that are hard to reverse.

- The key statements are generated extension methods on `ISqlSession`, one class per record
  (`OrderSqlKeyStatements`), each a one-line call of a shared generic helper over static abstract members the record
  implements explicitly. A method a record may not have does not exist, so its misuse is a compile error without an
  analyzer, and a key is never boxed.
- A form that checks nothing answers a missing row as a value of its own (`T?`, `bool`); the forms that compare a
  version, and the overwrite, answer with `Result`.
- An assignment names its column by an index the generated `Set` method fixes; no caller string reaches a
  statement.
- `ByKey` and `Set` are reserved on every record, keyed or not.
- A `uint` column binds as PostgreSQL's `xid` under the Npgsql provider attribute, which an `xmin` version therefore
  needs.

## Rejected alternatives

- **Keep every statement hand-written.** It keeps the old invariant literally. Rejected: it leaves a hundred
  near-identical statements to each application, leaves the version check to memory, and gives the framework's
  own stores nothing to stand on.
- **Statement text as constants only** (`Order.UpdateByKey`, to pass to `ExecuteAsync`), in the spirit of the
  existing `Insert` constant. Rejected: the text is the small part. The binding of the key, the version
  comparison, the read-back and the meaning of zero affected rows would still be written at every call.
- **A query builder for other predicates**, however small. Rejected in ADR-0058 and again here; this decision is
  the answer to "why no builder", not a first step towards one.
- **Assignments as a lambda** (`set => set.Status = value`). It reads well. Rejected: it needs an expression tree
  or an interceptor to learn which columns were assigned, and both are what ADR-0058 excludes.
- **One `SaveAsync` that inserts or updates.** Rejected: it has to guess which, and the guess is the documented
  trap of the designs that have it (Django's `save`, EF Core's generated-key heuristic, which one surveyed
  application met in production). Insert, update and upsert are three calls.
- **A whole-row update without a version, under the same name.** It is what Dapper.Contrib's `Update` does, it is
  the default of every SQL framework read
  ([Concurrency control in other frameworks](../research/2026-12-05-concurrency-control-in-other-frameworks.md),
  section 8), and it is the shortest call. Rejected: the tier has no change tracker, so
  the call overwrites every column, and nothing at the call or in a single-request test shows it. Seven of the
  nine surveyed applications have no version on any entity ([Concurrency control](../concurrency.md), section 1).
  Also rejected: a setting on the record that declares it unversioned once. It is said in one place and read in
  none of the calls it affects.
- **An exception for a lost update**, as Rails, EF Core and jOOQ raise by default. Rejected: in this framework a
  conflict is an outcome a handler returns to its caller, and Ecto's `:stale_error_field` is the precedent for a
  conflict as a value.
- **Not telling a missing row from a changed one.** One affected-rows check would be cheaper. Rejected: the two
  are different answers to the caller (`404` and `409`), and the extra lookup runs on the failure path only.
- **The key as a second type argument** (`FindAsync<Order, Guid>(id)`), or statements as static methods of the
  record (`Order.FindAsync(sql, id)`). Rejected: the first makes every call name two types, the second turns the
  session-first shape of the tier around for these calls alone.
