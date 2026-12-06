---
type: Plan
title: "Plan 0017: mapped types on the SQL tier"
description: "How spec 0017 is built: the attributes and the converter interface, how the generator resolves a column's type and emits its conversion, the per-assembly values class and the registry hand-written statements bind through, flattened value objects in the reader, the binder and Set, the Npgsql parameter hints, and the tests."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-06T18:00:00Z }
status: stable
---
# Plan 0017: mapped types on the SQL tier

How [spec 0017](0017-sql-mapped-types.md) is built. The decision and its rejected alternatives are in
[ADR-0144](../docs/decisions/0144-mapped-types-are-generated-conversions.md). Built on 2026-12-06 as one change.

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Sql` | `ISqlConverter<TValue, TProvider>`; `SqlConverterAttribute` (assembly and property), `SqlEnumAttribute` (enum and property), `SqlEmbeddedAttribute`; `SqlEnumStorage` and `UseElarionSql.EnumStorage`; `SqlColumnAttribute.TypeName`; `SqlValueConversions`, the registry the interpolation handler, `IN` expansions and `SqlArray.Of` convert through; `SqlAssignment<T>.OfColumns` and the multi-column composition and binding in `SqlKeyStatements` |
| `src/Elarion.Sql.Generators` | the type resolution (`SqlRecordMapperGenerator.Types.cs`), the conversions in the reader and the binders, the flattened value objects, the values class `ElarionSqlValues.g.cs`, a pipeline for enums that declare `[SqlEnum]` and one for the assembly's converters; `ELSQL016` to `ELSQL020`; `ELSQL001` and `ELSQL013` widened |
| `src/Elarion.Sql.PostgreSql` | `AddElarionPostgreSql` enables ranges and network types |
| `tests/Elarion.Tests` | generator tests, `SqlValueConversions` tests, the scenarios on PostgreSQL and SQLite |
| `samples/EdgeTelemetry` | `DeviceKind` on the device registry, stored by name |

## Resolving a column

`MapValue` unwraps `Nullable<T>` and the nullable annotation, then asks, in this order:

1. `[SqlJson]`: a JSON column, as before.
2. `ResolveValue` for the single value: a converter on the property, a converter of the assembly, the type's own
   `ISqlConverter` implementation for itself, an enum (property `[SqlEnum]`, else the type's `[SqlEnum]`, else
   `[Flags]` as a number, else the assembly's `EnumStorage`), a built-in column type, a PostgreSQL-only type.
3. An array shape (`T[]`, `List<T>`, `IReadOnlyList<T>`) whose element resolves by step 2 to a portable value.
4. Otherwise `ELSQL001`, or `ELSQL018` when the property carries `[SqlEnum]`.

The result is a `ColumnModel` with a `ColumnKind` (`Scalar`, `Enum`, `EnumText`, `Converted`, `Json`, `Array`), the
provider type it reads (`ReadTypeFqn`), the converter or the enum's text methods, and for an array the element's
kind and the collection shape. `[SqlEmbedded]` takes another path (`MapEmbedded`): every mapped property of the value
object's type goes through `MapValue` with arrays and JSON off, the type is bound to a constructor with the same
`BindConstructor` the record uses, and the member columns carry the group: the property, its type, its nullability
and the member's constructor position. A column's `Name` (the C# identifier of its constant and ordinal) is the
property's name, or the property's and the member's for a flattened column; `PropertyName` stays the record's.

## What the generator emits

- **Reads**: `FromProvider` wraps `reader.GetFieldValue<TProvider>`: a cast for an enum by number, the values class's
  `…FromText` for an enum by name, `Converter.FromProvider` for a converted type, `Array.ConvertAll` (or a
  `List<T>` over it) for an array whose elements convert. A record with flattened value objects or a constructor
  reads every column into a local first, then constructs each value object (`null` when all of its columns are
  null, a member that is null in a partly null group throws), then the row.
- **Binds**: `ToProvider` mirrors the reads; a `DateTimeOffset` binds `.ToUniversalTime()`. A nullable column binds
  `DBNull` for null. A flattened member binds `DBNull` when its value object is null.
- **Npgsql hints**: `jsonb`, `xid` and a data type name are set with `if (parameter is NpgsqlParameter npgsqlN) …`,
  not a cast, so an assembly under the Npgsql provider runs on SQLite.
- **`Set`**: one assignment per single column as before; a flattened value object gets one assignment that writes
  all of its columns through `SqlAssignment<T>.OfColumns(firstColumn, values, configure)`. A factory, not a second
  constructor: an array column's value is an `object[]`-compatible array too, and must not select it.
- **The values class**: `internal static class {Assembly}SqlValues` in `Elarion.Sql.Generated`, one per assembly:
  `ToText` and `…FromText` switches for every enum stored by name, and a `[ModuleInitializer]` that registers
  every type rule (converted types, enums by name or number) with `SqlValueConversions.Register<T>`. The rules come
  from the records of the assembly, its `[assembly: SqlConverter]` declarations and its enums that declare
  `[SqlEnum]`; a property's own converter or storage stays in that record.

## The registry for hand-written statements

`SqlValueConversions` holds one static generic slot per type (`SqlValueConversion<T>`), so the interpolation
handler's `AppendFormatted<T>` costs one static field read for a registered type and, for an unregistered value type,
nothing the JIT does not fold away. Boxed values (`IN` list items, `Nullable<T>`, values typed `object`) go through a
copy-on-write `Dictionary<Type, …>` after a type test for the common primitives. `SqlArray.Of<T>` converts the whole
array through the slot. An enum nothing registered throws `NotSupportedException` when the statement is built:
PostgreSQL binds no CLR enum, and SQLite would bind its number against a column that may hold its name.

## Decisions taken while building

- `[SqlEnum]` on an enum type was added once it showed that a property override cannot reach a hand-written
  statement: the type rule is what interpolation uses, so it must be declarable on the type. An enum with
  `[SqlEnum]` is registered even when no record maps it.
- The second converter the assembly declares for a type is reported once by the assembly pipeline; records use the
  first, so one mistake gives one diagnostic.
- A flattened value object read partly null throws instead of producing `default` members: a value object with a
  missing required value is a corrupt row, not a value.
- `AddElarionPostgreSql` enables ranges and network types on its slim builder; a host that brings its own data source
  enables them itself, as it does arrays.

## Tests

- `SqlMappedTypesGeneratorTests`: the emitted reads, binds and `Set` for every kind, the values class, compiling a
  usage of every generated member, the incremental cache, and every diagnostic with its reason.
- `SqlRecordMapperGeneratorTests`, `SqlKeyStatementsGeneratorTests`: updated for enums by name and the `is` hints.
- `SqlValueConversionsTests`: a typed id, an assembly converter, enums by every rule, an unnamed value, an
  unregistered enum, instants, `IN` lists and arrays, all without a database.
- `SqlMappedTypesTests` with `PostgreSqlSqlMappedTypesTests` (Testcontainers) and `SqliteSqlMappedTypesTests`:
  the scenarios of the spec, named after them; the PostgreSQL class adds arrays, ranges, network types, `citext`
  and a PostgreSQL enum type, its data source built by `AddElarionPostgreSql` after the schema exists.
- `samples/EdgeTelemetry`: the device registry test registers and renames a gateway.

## Relies on

- [ADR-0058](../docs/decisions/0058-aot-sql-row-mapping.md), [ADR-0137](../docs/decisions/0137-the-sql-tier-generates-the-statements-by-key.md),
  [ADR-0006](../docs/decisions/0006-incremental-source-generator-conventions.md).
- Creates [ADR-0144](../docs/decisions/0144-mapped-types-are-generated-conversions.md).
