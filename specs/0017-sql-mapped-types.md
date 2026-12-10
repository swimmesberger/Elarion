---
type: Specification
title: "Spec 0017: mapped types on the SQL tier"
description: "What a developer on the SQL tier gets for the column types a real model has: enums stored as text or as numbers, converters for strongly typed ids and value objects of one value, dates, times and instants, JSON and array columns, value objects flattened into several columns, and the types only PostgreSQL has, all through generated code, in the key statements and in hand-written statements alike."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-06T18:00:00Z }
status: stable
---
# Spec 0017: mapped types on the SQL tier

This spec changes the SQL tier described on the published [SQL mapping](../docs/capabilities/sql-mapping.mdx)
page, which is the baseline: today a column of a `[SqlRecord]` maps to a primitive, an enum by its number, or a
JSON document, and anything else is `ELSQL001`. Where this stands among the tier's other gaps is in
[The SQL tier as the main path](../docs/sql-tier.md), section 2.4. The key statements of
[spec 0010](0010-sql-key-statements.md) are the other half: every type here works with them. Why the design is
what it is, and what was rejected, is in
[ADR-0144](../docs/decisions/0144-mapped-types-are-generated-conversions.md).

## Intent

A developer on the SQL tier writes the record the model needs and it maps: an enum is stored by its name unless
the developer asks for its number, a strongly typed id or a value object of one value is stored as that value
through a converter the developer writes once, a value object of several values is flattened into one column per
value, and the types an application meets early on PostgreSQL (arrays, ranges, network addresses, `citext`, a
PostgreSQL enum type) map without a JSON detour. The same value binds the same way in a hand-written statement,
so `WHERE id = {orderId}` and `WHERE status = {OrderStatus.Shipped}` mean what they say. Every conversion is
generated code: no reflection, nothing to register at startup, and a mapping the generator cannot make is a
compile error.

## User scenarios

### Store an enum by its name (P1)

`Order` has `OrderStatus Status` and `OrderStatus? PreviousStatus`.

- Given no storage declared anywhere, when the handler inserts an order with `Status = OrderStatus.Shipped`, then
  the column holds the text `Shipped`, and reading the row back gives `OrderStatus.Shipped`.
- Given an enum with an alias (`Canceled = Cancelled`), when a row with the alias is written, then the column holds
  the first declared name of the value, and either name stored in the column reads back as the value.
- Given a column holding a name the enum does not declare, when the row is read, then the read fails with an
  error that names the text and the enum, and no row with a wrong value is returned.
- Given a null `PreviousStatus`, when the row is written and read, then the column is null and the property is null.
- Given an enum marked `[Flags]`, when it is mapped, then it is stored as its number.
- Given an enum type marked `[SqlEnum(SqlEnumStorage.Number)]`, when it is mapped, then it is stored as its number
  in every record and every hand-written statement.
- Given a property marked `[SqlEnum(SqlEnumStorage.Text)]` whose enum type is stored as a number, when its record
  is written, then that one column holds the name.
- Given `[assembly: UseElarionSql(EnumStorage = SqlEnumStorage.Number)]`, when an enum without a declaration of its
  own is mapped, then it is stored as its number.
- Given an enum value that has no name (`(OrderStatus)42`), when it is written as text, then the write fails before
  any statement is sent.

### Store a strongly typed id and a value object of one value (P1)

`OrderId` wraps a `Guid`, `CustomerCode` wraps a `string`.

- Given `OrderId` implementing `ISqlConverter<OrderId, Guid>` with its two static methods, when a record has an
  `OrderId` property, then the column holds the `Guid` and the row reads back with the same `OrderId`.
- Given `[assembly: SqlConverter(typeof(CustomerCodeConverter))]`, when any record of the assembly has a
  `CustomerCode` property, then the converter is used without the property declaring it.
- Given a property marked `[SqlConverter(typeof(ReversedConverter))]`, when its record is written and read, then
  that converter is used for that property only.
- Given `[SqlKey] OrderId Id`, when the handler calls `FindAsync(Order.ByKey(id))`, `UpdateAsync` or
  `DeleteAsync`, then the key binds as the `Guid`.
- Given a hand-written statement `WHERE id = {orderId}` or `WHERE id IN {orderIds}`, when it runs, then every
  value binds as its `Guid`.

### Dates, times and instants (P1)

- Given `DateOnly`, `TimeOnly` and `DateTimeOffset` properties and their nullable forms, when a row is written and
  read on PostgreSQL or SQLite, then every value reads back as written, and null as null.
- Given a `DateTimeOffset` with an offset other than zero, when it is written by a record or bound in a hand-written
  statement, then it is stored as the same instant in UTC, and a hand-written statement comparing the column with
  the value in its original offset finds the row.
- Given two instants stored on SQLite, when a statement orders by the column, then the rows come in the order of
  the instants.

### Flatten a value object into several columns (P1)

`Money(decimal Amount, string Currency)` and `Address { Street, City, Zip }`.

- Given `[SqlEmbedded] Money Total`, when the record is mapped, then it has the columns `total_amount` and
  `total_currency`, and the row reads back with the same `Money`.
- Given `[SqlEmbedded(Prefix = "ship_")] Address? ShipTo` and a `Zip` property marked `[SqlColumn("postcode")]`,
  when the record is mapped, then the columns are `ship_street`, `ship_city` and `ship_postcode`.
- Given a null `ShipTo`, when the row is written, then all of its columns are null, and when all of them are null
  on read, then `ShipTo` is null.
- Given a stored row in which some of `ShipTo`'s columns are null and a column its type declares non-null is among
  them, when the row is read, then the read fails with an error naming the column.
- Given a keyed record, when the handler calls `UpdateAsync(Order.ByKey(id), Order.Set.Total(money))` or
  `Order.Set.ShipTo(null)`, then every column of the value object is assigned in the one statement.

### Store a value as JSON (P2)

- Given `[SqlJson] Note? Note`, when the row is written and read on PostgreSQL or SQLite, then the document reads
  back equal, and null as null.
- Given a keyed record, when the handler assigns the JSON property with `Set`, then the column holds the new
  document.

### Use the types only PostgreSQL has (P2)

The assembly declares `[assembly: UseElarionSql(Provider = SqlProvider.Npgsql)]`.

- Given `string[] Tags`, `List<int>? Scores`, `IReadOnlyList<OrderStatus> Statuses` and `OrderId[]? Related`, when
  the row is written and read, then each collection reads back with the same elements in the same order, an empty
  collection as empty and a null one as null, enums by their names and converted values by their provider values.
- Given `IPAddress`, `IPNetwork`, `NpgsqlRange<int>` and `NpgsqlRange<DateOnly>?` properties, when the row is
  written and read, then each value reads back equal.
- Given `[SqlColumn(TypeName = "citext")] string Email` as the key, when the handler finds the row by the address
  in other letter case, then it receives the row.
- Given `[SqlColumn(TypeName = "mood")] Mood Mood` over a PostgreSQL enum type, when the row is written and read,
  then the column holds the name and the property the value.
- Given a hand-written statement with `SqlArray.Of(orderIds)` or `SqlArray.Of(statuses)`, when it runs, then the
  array holds the provider value of every element.
- Given the same assembly running on SQLite, when a record without PostgreSQL types is written, then it works as
  under the portable provider.

### Refuse a mapping that cannot work (P1)

- Given an array, a network address, a range or `[SqlColumn(TypeName = …)]` in an assembly without the Npgsql
  provider, when it builds, then `ELSQL017` names the property.
- Given a converter that does not convert the property's type, whose column type is not one, that the assembly
  declares for a built-in column type, or that is the second the assembly declares for one type, when it builds,
  then `ELSQL016` names the converter and the reason.
- Given `[SqlEnum]` on a property that is not an enum, or text storage asked for a `[Flags]` enum, when it builds,
  then `ELSQL018` says why.
- Given `[SqlEmbedded]` on a type that is not a class or struct of its own, on a value object that has a key, a
  version, a JSON or a flattened member, or that cannot be constructed from its columns, or with `[SqlVersion]` or
  `[SqlGenerated]`, when it builds, then `ELSQL019` says why.
- Given two ways to store one property (`[SqlJson]`, `[SqlEmbedded]`, `[SqlConverter]`), when it builds, then
  `ELSQL020` names them.
- Given `[SqlKey]` on an array, a JSON or a flattened property, when it builds, then `ELSQL013` says why.
- Given an array whose element is nullable, a byte array, a PostgreSQL-only type or another collection, when it
  builds, then `ELSQL001` names the property.

## Requirements

- **FR-001**: An enum property MUST be stored by its declared name unless its property, its type or its assembly
  asks for its number, in that order of precedence.
- **FR-002**: An enum stored by name MUST be written with the first declared name of its value and read from any
  declared name; a name the enum does not declare MUST fail the read, and a value without a name MUST fail the
  write.
- **FR-003**: An enum marked `[Flags]` MUST be stored as its number, and asking for its name MUST be the build
  error `ELSQL018`.
- **FR-004**: A type with a converter (`ISqlConverter<TValue, TProvider>`) MUST be stored as the converter's
  provider value; the converter MUST be found on the property first, then on the assembly, then on the type itself.
- **FR-005**: The provider value of a converter MUST be a supported column type, and an assembly converter MUST NOT
  convert a built-in column type; either is the build error `ELSQL016`.
- **FR-006**: An enum, a converted value and a `DateTimeOffset` in a hand-written statement MUST bind as the
  generated code of their assembly binds them, as a single value, in an `IN` list and in `SqlArray.Of`; an enum
  that no record and no declaration of a loaded assembly maps MUST be refused when the statement is built.
- **FR-007**: Every `DateTimeOffset` MUST be bound as its instant in UTC, by the generated code and in hand-written
  statements.
- **FR-008**: `DateOnly`, `TimeOnly`, `DateTimeOffset`, every type above and JSON columns MUST round-trip with their
  nullable forms on PostgreSQL and SQLite.
- **FR-009**: A property marked `[SqlEmbedded]` MUST be stored as one column per mapped property of its type, named
  with the prefix (by default the property's column name and `_`), and MUST read back through the type's constructor
  or its initializer.
- **FR-010**: A null flattened value object MUST be stored as null in every column, and read as null when every
  column is null; a partly null value object whose type declares a missing value non-null MUST fail the read.
- **FR-011**: A flattened value object MUST NOT be a key, a version or a generated column, and MUST NOT itself
  contain a key, a version, a generated, a JSON or a flattened member; each is the build error `ELSQL019`.
- **FR-012**: Arrays (`T[]`, `List<T>`, `IReadOnlyList<T>` of a column type, an enum or a converted type), network
  addresses, ranges and `[SqlColumn(TypeName = …)]` MUST require the Npgsql provider (`ELSQL017`).
- **FR-013**: A column with a data type name MUST bind every parameter of the generated statements with that name,
  so that `citext` and PostgreSQL enum types compare and store as the column does.
- **FR-014**: Every type of this spec MUST work in the key statements of spec 0010: as a key where it is one column,
  and in `Set` and the whole-row update; a flattened value object's `Set` MUST assign all of its columns.
- **FR-015**: An assembly under the Npgsql provider MUST still run its records that use no PostgreSQL-only type on
  another provider.
- **FR-016**: `AddElarionPostgreSql` MUST enable the range and network types on the data source it builds.
- **FR-017**: Every conversion MUST be generated code; nothing of this spec MAY use reflection at run time.

## Success criteria

- **SC-001**: Every scenario above has a test named after it that passes on PostgreSQL and SQLite, or on
  PostgreSQL alone for the types only it has.
- **SC-002**: Building a statement with values of types that have no conversion costs no more allocations, and
  no measurably more time, than before this change.
- **SC-003**: The NativeAOT sample stores an enum by its name and builds with no warning.

## Out of scope

- A value object flattened inside another, and a collection of value objects; they stay `[SqlJson]`.
- Arrays on SQLite; an array there is `[SqlJson]`.
- A converter whose provider value is itself a converted, an array or a PostgreSQL-only type.
- Checking an enum's names against the column's `CHECK` constraint or enum type; that is the drift check of
  [The SQL tier as the main path](../docs/sql-tier.md), section 2.3.
- Composite types, `hstore`, geometric types and multiranges; a converter or a hand-written statement covers them.
- Registering a type that converts itself when no record of its assembly maps it; such a type binds converted in a
  hand-written statement once its assembly maps it or declares its converter.

## Decisions

- [ADR-0144](../docs/decisions/0144-mapped-types-are-generated-conversions.md): mapped types are generated
  conversions; enums are text by default; converters are static method pairs; hand-written statements bind
  through a registry the generated code fills.
- [ADR-0137](../docs/decisions/0137-the-sql-tier-generates-the-statements-by-key.md): the key statements these
  types work with.
- [ADR-0058](../docs/decisions/0058-aot-sql-row-mapping.md): no reflection, and a mapping the generator cannot make
  is a compile error.
