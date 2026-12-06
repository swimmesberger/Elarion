---
type: Architecture Decision Record
title: "ADR-0144: Mapped types are generated conversions"
description: "The SQL tier maps enums, converted types, flattened value objects, arrays and PostgreSQL's own types with conversions the generator writes; an enum is stored by its name unless declared otherwise, a converter is a pair of static methods found on the property, the assembly or the type, and hand-written statements bind through a registry the generated code fills when its assembly loads."
status: stable
---
# ADR-0144: Mapped types are generated conversions

- Status: Accepted (implemented 2026-12-06)
- Date: 2026-12-06
- Related: [ADR-0058](0058-aot-sql-row-mapping.md) (no reflection; an unmapped type is a compile error),
  [ADR-0137](0137-the-sql-tier-generates-the-statements-by-key.md) (the key statements these types work with),
  [The SQL tier as the main path](../sql-tier.md) (gap 2.4), [spec 0017](../../specs/0017-sql-mapped-types.md)

## Context

A column of a `[SqlRecord]` mapped to a primitive, an enum by its number, or JSON. The first real model of an
application has more: an enum the database should read as a word, a strongly typed id, a money value of two
columns, an array of tags, and on PostgreSQL a range, an address or a case-insensitive text. Every surveyed EF
application stores its enums as text, and the EF tier does so by convention ([The SQL tier as the main
path](../sql-tier.md), section 5).

The tier's rule is that every mapping is generated code and nothing is found by reflection at run time. A second
constraint comes from the tier itself: most statements are hand-written, so a value the mapper converts must convert
the same way when the developer writes `WHERE id = {orderId}`. A conversion only the mapper knows makes every
hand-written predicate on that column a bug.

## Decision

**An enum is stored by its name.** The name written is the first declared name of the value; every declared name
reads. A name the enum does not declare fails the read; a value without a name fails the write. A `[Flags]` enum is
stored as its number, because its combinations have no name. The storage is declared, from the most specific:
`[SqlEnum]` on the property (that column only), `[SqlEnum]` on the enum type (everywhere),
`[assembly: UseElarionSql(EnumStorage = …)]` (the assembly's default).

**A converter is a pair of static methods.** `ISqlConverter<TValue, TProvider>` declares `static abstract`
`ToProvider` and `FromProvider`; the generator calls them directly. It is found on the property
(`[SqlConverter(typeof(…))]`), then on the assembly (`[assembly: SqlConverter(typeof(…))]`, once for every record),
then on the type itself when it implements the interface for itself. The provider type is a built-in column type.
An assembly converter for a built-in column type is refused: it would change every column and every statement of
that type without saying so.

**Hand-written statements bind through a registry the generated code fills.** Each assembly gets one generated
values class whose module initializer registers, per type, the conversion its records use: converted types, enums
by name or number. The interpolation handler reads a static generic slot per type; boxed values (`IN` list items,
nullable values) use a dictionary keyed by type; `SqlArray.Of` converts every element. An enum that nothing
registered is refused when the statement is built. Two assemblies that register one type must agree; the one loaded
last wins.

**Every instant binds as UTC**, in generated code and in hand-written statements: `timestamptz` accepts no other
offset, and SQLite compares the text it stores, which orders correctly only when every value has the same offset.

**A value object of several values is flattened.** `[SqlEmbedded]` maps each property of the value object's type to
a column named with a prefix (the property's column name and `_` by default), reads it back through the type's
constructor or initializer, and stores a null value object as nulls in every column. One level only; a value object
is never a key, a version or a generated column. `Set` assigns all of its columns at once.

**The types only PostgreSQL has need the Npgsql provider.** Arrays (`T[]`, `List<T>`, `IReadOnlyList<T>` of a
column type, an enum or a converted type), network addresses, ranges and a data type name
(`[SqlColumn(TypeName = "citext")]`) are build errors without `[assembly: UseElarionSql(Provider =
SqlProvider.Npgsql)]`. The data type name is set on the parameters of the generated statements; a hand-written
statement casts (`{email}::citext`). The Npgsql-specific parameter settings apply only when the parameter is
Npgsql's, so an assembly under that provider still runs its portable records on SQLite.

## Consequences

- A model with enums, typed ids, money and tags maps without JSON detours, and a hand-written statement binds the
  same values the mapper does.
- Enums change their default storage. An application whose enum columns hold numbers declares
  `EnumStorage = SqlEnumStorage.Number` on the assembly, or `[SqlEnum]` on the type, or migrates the columns.
- A type that converts itself binds converted in a hand-written statement only once its assembly maps it in a
  record or declares its converter; the generator does not scan every type of the compilation.
- The registry is process-wide. It is filled before any code of the assembly runs, needs no service, and costs a
  static field read per value.
- An enum stored by name can be checked against the column's `CHECK` constraint or enum type by the drift check of
  gap 2.3, which a number cannot.

## Rejected alternatives

- **Enums by number as the default.** It keeps the old behaviour, but every surveyed application chose text, and a
  number in a column means nothing to a person reading the database or to a report. Rejected; the number stays one
  declaration away.
- **A converter as a registered service** (EF Core's `ValueConverter`, Dapper's type handlers). It needs a
  container or a static registration call before the first query, and it is reflection-shaped. A static method
  pair is a direct call and needs nothing at startup.
- **Conversions only in the mapper**, with hand-written statements binding the raw value. It makes
  `WHERE id = {orderId}` fail on PostgreSQL and silently match nothing on SQLite. Rejected; the registry costs a
  static field read.
- **A reflection fallback in the interpolation handler** (look for `ToProvider` on the value's type). It breaks
  trimming and NativeAOT, which the tier exists to keep.
- **Owned types with nesting** (EF Core's complex types). Deeper nesting raises naming and nullability questions a
  flat value object does not have, for a case `[SqlJson]` already covers. One level, revisable.
- **Arrays on SQLite as JSON automatically.** The same property would mean two different columns on two databases;
  an application that needs it there says `[SqlJson]`.
