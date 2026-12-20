---
type: Specification
title: "Spec 0087: sort keys known only at run time, the typed read of a JSON member, and a discriminated union in the generated client"
description: "A sort map declares key families a request binds, on both data tiers, in the schema and in the generated client; JsonMember reads one member of a JSON column as text, a number, a date or a Boolean on EF Core for PostgreSQL and in memory; the generated client renders a polymorphic record as a discriminated union."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-20T22:30:00Z }
status: draft
---
# Spec 0087: sort keys known only at run time, the typed read of a JSON member, and a discriminated union in the generated client

## Intent

The published page [Pagination](../docs/capabilities/pagination.mdx) is the baseline: a list handler declares a sort
map, a fixed list of sort keys, and the schema exports them. An application whose administrators define fields at run
time cannot list those fields' keys in a sort map, and on EF Core it cannot read one member of a JSON column as a typed
value without writing the database mapping, the guarded cast and an in-memory twin itself. After this change a sort map
declares a sort key family that a handler binds per request, on both data tiers, and the schema and the generated client
say which families a list has. `JsonMember` reads a member of a JSON column as text, a number, a date or a Boolean, with
one meaning on PostgreSQL and in memory, so one typed selector orders a list and filters it. A record declared
polymorphic with a type discriminator reaches the generated client as a union the discriminator narrows.
[ADR-0122](../docs/decisions/0122-typed-dynamic-values-and-runtime-sort-keys.md) records why.

## User scenarios

### A list is sorted by a key that exists only at run time (P1)

- Given a sort map with the key `name` and the family `field:`, bound for a request to a resolver that knows `built`,
  when the request's sort is `field:built`, then the rows are ordered by what the resolver answered for `built`, in the
  family's declared direction, followed by the family's tiebreakers.
- Given the same map, when the sort is `-field:built`, then the order by that value is descending and the tiebreakers
  keep their declared direction.
- Given the same map, when the sort is `+name,-field:built`, then the rows are ordered by name, then by the value
  descending, then by the family's tiebreakers, because the family key is the last key.
- Given the same map, when the sort is `field:built,name`, then the tiebreakers are those of `name`.
- Given a selector created with nulls last, when the sort is `field:built` or `-field:built`, then rows without a value
  come after every row with one in both directions.

### A key the resolver does not know is refused like any unknown key (P1)

- Given the bound map, when the sort is `field:unknown`, then `Validate` answers a validation error with the code
  `paging.sort_key_unknown` whose refusal names the reason unknown key and the key `field:unknown`, and `Apply` orders
  by the default key.
- Given the map without a bound resolver, when the sort is `field:built`, then it is refused the same way.
- Given the bound map, when the sort is `field:` (no name), then it is refused as an unknown key.
- Given the bound map, when the sort is `field:built,field:BUILT`, then it is refused as a repeated key.
- Given the bound map with a level cap of 3, when the sort names four keys of which some are family keys, then it is
  refused for too many keys and the resolver is not asked.
- Given a refusal and no message hook, when the message is built, then it names the allowed keys and each family's
  prefix.

### A map is declared with families that cannot be confused (P1)

- Given a builder, when a family's prefix is blank, contains a comma or white space, or starts with `+` or `-`, then
  declaring it throws.
- Given a builder with the key `fieldOrder`, when the family `field` is declared, or the reverse order, then building
  the map throws, because a declared key starts with a family's prefix.
- Given a builder with the family `field:`, when the family `field:x:` is declared, then building the map throws.
- Given a map, when a resolver is bound for a prefix the map does not declare, then binding throws.
- Given a map with two families, when each is bound, then a sort may combine keys of both.

### The SQL tier sorts by a family key (P1)

- Given a `SqlSortMap` with the family `field:` bound to a resolver that answers a sort column of the record, when an
  offset page is read with the sort `-field:built`, then the statement is ordered by that column descending, followed
  by the family's tiebreakers.
- Given the same map and a keyset page read with the sort `field:built`, when its end cursor is sent with the sort
  `field:other` and both resolve to the same column, then the cursor is refused as malformed.
- Given the same map without a bound resolver, when a page is read with the sort `field:built`, then the default order
  applies, and `Validate` refuses the sort.

### The schema and the generated client name the families (P1)

- Given a handler whose static sort map declares the family `field:` descending, when the schema is exported, then the
  method carries `sortKeyFamilies` with one entry of prefix `field:` and direction `descending`, next to `sortKeys`.
- Given a handler whose sort map declares no family, when the schema is exported, then the method carries no
  `sortKeyFamilies` and the document is the same as before this change.
- Given a schema with `sortKeyFamilies` for a method, when the client is generated, then `rpc-schemas.ts` exports
  `rpcSortKeyFamilies` with that method's families, typed as literals, and the type `RpcSortKeyFamilies`.
- Given a schema without any `sortKeyFamilies`, when the client is generated, then its files are the same as before this
  change.

### A member of a JSON column is read as a typed value (P1)

- Given rows whose JSON column holds `{"a":"12.50","d":"2026-03-01","b":"true","t":"Wien"}`, when a query on
  PostgreSQL projects `JsonMember.Number(json, "a")`, `JsonMember.Date(json, "d")`, `JsonMember.Boolean(json, "b")` and
  `JsonMember.Text(json, "t")`, then it returns `12.50`, 1 March 2026, `true` and `Wien`.
- Given rows whose member holds a JSON number `12.5` or a JSON Boolean `true`, when read with `Number`, `Boolean` and
  `Text`, then the answers are `12.5`, `true` and the texts `12.5` and `true`.
- Given a row with a `NULL` column, a row whose column is not an object, a row without the member and a row whose member
  is JSON `null`, when any of the four is read, then each answers `null`.
- Given rows whose member holds `abc`, `1e5`, `12,5`, `2026-13-45`, `yes` and an empty string, when read with `Number`,
  `Date` and `Boolean`, then each answers `null` and the query does not fail.
- Given rows whose member holds a number of 29 digits, an object and an array, and a row whose column holds an array,
  when read, then `Number` and `Text` answer `null` on PostgreSQL and in memory.
- Given rows with numbers 2, 10 and none, when a list on PostgreSQL is ordered by `JsonMember.Number` with nulls last,
  ascending and descending, then the order is 2, 10, none and 10, 2, none.
- Given the same rows, when a query filters `JsonMember.Number(json, "a") >= 5`, then it returns the row with 10.
- Given rows with dates, when a query filters a date range with `JsonMember.Date`, then it returns the rows inside it.
- Given every input of the scenarios above, when the same expression is evaluated in memory, then each answer equals
  the answer PostgreSQL gave.

### A context that was not told, or another database, fails loudly (P2)

- Given a PostgreSQL context without `UseElarionJsonMembers()`, when a query orders by a `JsonMember` call, then the
  query fails to translate.
- Given a SQLite context with `UseElarionJsonMembers()`, when a query orders by a `JsonMember` call, then it throws an
  exception whose message names the provider and says that `JsonMember` needs PostgreSQL.
- Given a PostgreSQL context whose JSON property is mapped to `json` or `text`, when a query reads it with
  `JsonMember`, then it throws an exception that names the column type.

### A polymorphic record reaches the client as a discriminated union (P1)

- Given a request with a member of an abstract record declared `[JsonPolymorphic]` with a discriminator property and
  three `[JsonDerivedType]` cases (a text, a number, a date), when the schema is exported and the client generated,
  then the member's TypeScript type is a union of three object types, each with the discriminator typed as its literal,
  and narrowing on the discriminator type-checks.
- Given that client's Zod schema, when a value of each case is parsed, then it is accepted; when a value with a
  discriminator of no case, or a number case whose value is a string, is parsed, then it is refused.
- Given a schema member with the keyword `const`, when the client is generated, then its TypeScript type is that
  literal and its Zod schema accepts only that value.

## Requirements

- **FR-001**: `SortMapBuilder<T>` and `SqlSortMapBuilder<T>` MUST offer `AddFamily(prefix, direction)`, which declares
  a sort key family and opens it for `ThenBy` tiebreakers as `Add` opens a key.
- **FR-002**: A sort key set MUST expose its families as `KeyFamilies`, in declaration order, each with its prefix and
  the direction a bare key applies.
- **FR-003**: Declaring a family MUST throw for a prefix that is blank, contains a comma or white space, or starts with
  `+` or `-`; building a map MUST throw when a declared key starts with a family's prefix or one family's prefix starts
  with another's, compared without regard to case.
- **FR-004**: `SortMap<T>.WithFamily(prefix, resolver)` and `SqlSortMap<T>.WithFamily(prefix, resolver)` MUST return a
  map with the same keys, families, level cap and default key and the resolver bound to that family, MUST leave the
  map they are called on unchanged, and MUST throw for a prefix the map does not declare.
- **FR-005**: A requested key that is no declared key and starts with a family's prefix, compared without regard to
  case, MUST be resolved by asking that family's bound resolver for the rest of the key as the request wrote it.
- **FR-006**: A family key MUST be refused as an unknown key when its name is empty, when its family has no bound
  resolver, or when the resolver answers `null`; `Validate` MUST then answer `paging.sort_key_unknown` and the applying
  calls MUST fall back to the default key.
- **FR-007**: A family key MUST count towards the level cap, MUST be refused as repeated when the same family key is
  named twice, compared without regard to case, MUST take the `+` and `-` prefixes, MUST apply the family's declared
  direction when bare, and MUST bring the family's tiebreakers when it is the last key of the sort.
- **FR-008**: The level cap MUST be checked before any resolver is asked.
- **FR-009**: `SortRefusal` MUST carry the map's families, and the default refusal message MUST name each family's
  prefix after the allowed keys.
- **FR-010**: `SortKeySelector<T>.By(selector, nulls)` MUST create what a `SortMap<T>` family resolver answers, from a
  typed selector expression and a `SortNulls` value; `SortNulls.Last` MUST order rows whose value is `null` after every
  other row in both directions, `SortNulls.First` before, and `SortNulls.Default` MUST add nothing to the order.
- **FR-011**: A `SqlSortMap<T>` family resolver MUST answer a `SqlSortColumn<T>`, and a keyset cursor read under a
  family key MUST be refused as malformed when it is sent with another family key.
- **FR-012**: The schema export MUST write `methods.{method}.sortKeyFamilies`, an array of `{ "prefix", "direction" }`
  in declaration order with `direction` as `ascending` or `descending`, for a method whose exported sort map declares
  a family, and MUST NOT write it otherwise.
- **FR-013**: The generated client MUST export `rpcSortKeyFamilies` and the type `RpcSortKeyFamilies` in
  `rpc-schemas.ts` when a method of the schema has `sortKeyFamilies`, and MUST NOT change any generated file otherwise.
- **FR-014**: `Elarion.EntityFrameworkCore` MUST offer `JsonMember.Text`, `JsonMember.Number`, `JsonMember.Date` and
  `JsonMember.Boolean`, each taking the JSON text of an object and the name of one of its top-level members and
  answering `string?`, `decimal?`, `DateOnly?` and `bool?`.
- **FR-015**: Each `JsonMember` method MUST answer `null`, and MUST NOT throw or fail the query, when the JSON is
  `null`, is not an object, lacks the member, holds JSON `null` for it, or holds a value that does not read as the type.
- **FR-016**: `Number` MUST read a JSON number and a string of an optional sign, one or more digits and an optional
  fraction of a point and one or more digits, of at most 28 digits in all; `Date` MUST read a string `yyyy-MM-dd` that is a calendar date;
  `Boolean` MUST read a JSON Boolean and the strings `true` and `false`; `Text` MUST read a string as itself and a
  JSON number or Boolean as its text.
- **FR-017**: `UseElarionJsonMembers()` on `DbContextOptionsBuilder` MUST make EF Core translate the four methods for
  PostgreSQL with the meaning of FR-015 and FR-016, usable in an order, a filter and a projection.
- **FR-018**: The four methods MUST evaluate in memory with the meaning of FR-015 and FR-016.
- **FR-019**: Translating a `JsonMember` call on a relational provider other than PostgreSQL MUST throw an exception
  that names the provider.
- **FR-020**: The generated client MUST render the JSON Schema keyword `const` as that literal in TypeScript and as a
  schema that accepts only that value in Zod.
- **FR-021**: A record declared with `[JsonPolymorphic]` and `[JsonDerivedType]` cases that carry a type discriminator
  MUST export and generate as a TypeScript union the discriminator narrows and a Zod union that accepts each case and
  refuses a value of no case.
- **FR-022**: A schema that contains neither `const` nor `sortKeyFamilies` MUST generate the same client files as
  before this change.
- **FR-023**: Translating a `JsonMember` call whose JSON argument is mapped to a column type other than `jsonb` MUST
  throw an exception that names the column type.
- **FR-024**: The schema export MUST list the type discriminator of each case of a polymorphic record as required.
- **FR-025**: The published pages SHOULD show a family and its binding, the typed read with its required options call
  and an expression index, the two patterns for a value whose type is chosen at run time, and the filter translated
  from a typed request member.

## Success criteria

- **SC-001**: A developer makes a server-paged list sortable by fields defined at run time without copying the sort
  grammar, the level cap or the refusal into the application.
- **SC-002**: A client learns from the contract alone that a list accepts keys beyond the declared ones, and with
  which prefix.
- **SC-003**: A unit test without a database and the same query on PostgreSQL order and filter a list by a JSON member
  alike, for well-formed and malformed values.
- **SC-004**: One malformed stored value never fails a list.
- **SC-005**: An application without a family, a `JsonMember` call or a polymorphic record sees no change in its
  schema or its generated client.

## Out of scope

- A filter map: a list of filter keys, operators and a wire grammar the schema exports (ADR-0122, section 3).
- A framework type for a value whose type is chosen at run time, and conversions between such a value and text.
- Null placement for declared keys of a sort map, and nullable sort columns on the SQL tier.
- Nested members and array elements in `JsonMember`, and a `JsonMember` for SQLite.
- A resolver that loads its definitions itself, asynchronously.
- Named shapes in the generated client (ADR-0125) and shared JSON metadata (ADR-0180), which this change does not touch.
- An index for a member that is sorted or filtered often: the application's.

## Decisions

- [ADR-0122](../docs/decisions/0122-typed-dynamic-values-and-runtime-sort-keys.md): the decision this spec builds.
- [ADR-0120](../docs/decisions/0120-offset-pages-and-multi-key-sorts.md): the sort grammar a family key follows.
- [ADR-0100](../docs/decisions/0100-the-schema-exports-constants-presets-and-limits.md): the schema exports a handler's
  sort keys.
- [ADR-0168](../docs/decisions/0168-described-pages-and-null-orders-on-the-sql-tier.md): sort columns of the SQL tier
  are never nullable.
- [ADR-0177](../docs/decisions/0177-postgresql-16-is-the-minimum.md) and
  [ADR-0226](../docs/decisions/0226-postgresql-first-sqlite-second.md): PostgreSQL 16, and refusing SQLite by name.
