---
type: Architecture Decision Record
title: "ADR-0122: Sort keys known only at run time, the typed read of a JSON member, and values whose type is chosen at run time"
description: "A sort map declares key families whose keys a resolver allows per request, on both tiers and in the schema; Elarion ships a typed read of a JSON member for EF Core on PostgreSQL that also evaluates in memory, so one typed selector orders and filters; there is no filter map; a value whose type is chosen at run time stays in the application's contract, as canonical text with exported formats or as a discriminated union the generated client renders."
status: draft
---
# ADR-0122: Sort keys known only at run time, the typed read of a JSON member, and values whose type is chosen at run time

- Status: Proposed (revised 2026-12-20; built by [spec 0087](../../specs/0087-run-time-sort-keys-and-json-members.md))
- Date: 2026-11-28
- Related: [ADR-0027](0027-declarative-request-validation.md) (two-tier validation),
  [ADR-0082](0082-requiredness-comes-from-nullability-in-both-directions.md) (requiredness from nullability),
  [ADR-0100](0100-the-schema-exports-constants-presets-and-limits.md) (the schema exports constants and sort keys),
  [ADR-0102](0102-rules-are-expressions-composed-once.md) (rules are expressions, used in SQL and in memory),
  [ADR-0108](0108-spreadsheet-records.md) (run-time worksheet columns),
  [ADR-0120](0120-offset-pages-and-multi-key-sorts.md) (sort maps and multi-key sorts),
  [ADR-0125](0125-client-contracts-name-a-shape-shared-by-methods.md) (named client shapes, proposed),
  [ADR-0158](0158-a-page-of-a-hand-written-statement.md) and
  [ADR-0168](0168-described-pages-and-null-orders-on-the-sql-tier.md) (sort maps on the SQL tier),
  [ADR-0177](0177-postgresql-16-is-the-minimum.md) (PostgreSQL 16),
  [ADR-0180](0180-shared-json-metadata-is-described-once.md) (shared JSON metadata),
  [ADR-0226](0226-postgresql-first-sqlite-second.md) (PostgreSQL first)

## Context

An application on Elarion lets administrators define fields per kind of record (a text, a number, an amount, a date, a
yes/no, a choice from a list, a text checked by a pattern). Every record carries values for them. The first draft of
this record (2026-11-28) was written when one kind of record carried such fields. Since then the application rolled
them out to 25 kinds, and that changed what the evidence says:

- **Storage.** One nullable `jsonb` column per record, `{ "<field id>": "<canonical text>" }`: an ISO date, a decimal
  with a point and no grouping, `true` or `false`, the id of a choice. Definitions are rows per kind of record, and
  field ids differ per installation.
- **Wire.** A save sends a list of `(fieldId, value)` pairs with the value as that canonical text, on about 50 create
  and update commands; 25 read responses return the stored text with the field's kind, name and layout.
- **Depth.** The values appear in forms, detail pages and spreadsheets. They do not appear in list responses, and a
  list cannot be sorted or filtered by them. That is the next step for the application, and two things in Elarion are
  in its way.

**(a) A sort key known only at run time.** A sort map is a fixed list of keys (ADR-0120): its keys exist when the
handler type loads, the schema exports them, and a key the map does not know is refused. The key of a run-time field
(`field:<id>`) exists once an administrator defines the field, so no static map can list it. A handler can build a map
per request, but then the schema, which reads the handler's one static map, exports no key at all.

**(b) The typed read of a JSON member.** Ordering or filtering by such a value means reading one member of a JSON
column as a number, a date, a Boolean or text: `(col ->> 'id')::numeric`, with rows that have no value ordered where
the list wants them. On the SQL tier that is one line of SQL the handler writes. On EF Core it is not expressible for
a JSON column the entity holds as text: the application has to map a database function, compose the cast, guard a
value that does not read as the type (a cast that fails fails the whole list), and give the method a body so the same
query runs in a unit test without a database. Every application would write that again, and most would leave the guard
out.

The draft answered (a) with a key family and stopped there. It left (b) to "a resolver that returns a typed selector",
which is exactly the part an application cannot write well, and it said filters "stay typed request members" without
looking at what a filter by a run-time key needs. It also recommended a discriminated union for the values without a
test that the generated client renders one, and without counting what moving to it costs an application that already
ships canonical text.

The answer must hold for the scale tier (ADR-0025): one PostgreSQL, values in a `jsonb` column or a child table, a few
thousand records per list. It must not be specific to custom fields: Elarion does not want to own an
entity-attribute-value toolkit.

## Decision

### 1. A sort map declares key families; a request binds them

A **sort key family** is a prefix a sort map declares next to its keys. A requested key that starts with the prefix
and is no declared key belongs to the family; the rest of the key is its name. Which names exist is known per request,
so the handler binds a resolver before it validates and pages:

```csharp
private static readonly SortMap<Property> Sort = SortMap<Property>
    .CreateBuilder("name", p => p.Name).ThenBy(p => p.Id)
    .AddFamily("field:")                   // keys "field:<name>", ascending unless the request says otherwise
    .ThenBy(p => p.Id)                     // the tiebreakers of the family's keys
    .Build();

// per request, from the definitions the handler loaded anyway
var sort = Sort.WithFamily("field:", name => fields.TryGetValue(name, out var field)
    ? SortKeySelector<Property>.By(p => JsonMember.Number(p.FieldValues, field.Key), SortNulls.Last)
    : null);
if (sort.Validate(request.Sort) is { } badSort) return badSort;
var page = await query.ToOffsetPageAsync(request, selector, sort, maxSize: 100, ct);
```

- **The list of allowed keys stays the server's.** The resolver answers what a name orders by, or `null`. A name it
  does not know is an unknown key: `Apply` falls back to the default sort and `Validate` answers
  `paging.sort_key_unknown`, as for any other key (ADR-0120). A map whose family is not bound refuses every key of the
  family the same way, so forgetting to bind fails closed.
- **A bound map is a sort map.** `WithFamily` returns a map with the same keys and the resolver bound, so `Validate`,
  `Apply` and the paging calls take it unchanged. Binding copies no key and compiles nothing; the static map stays
  the one the schema reads.
- **Everything else is ADR-0120's.** A family key combines with declared keys and with other family keys
  (`+city,-field:built`), counts towards the level cap, may not be named twice, takes `+` and `-`, applies the
  family's declared direction when bare, and brings the family's tiebreakers when it is the last key.
- **Several families.** A map may declare more than one (fields and, say, computed measures), each with its own
  prefix and resolver. No prefix may start another, and no declared key may start with a prefix, so a key reads one
  way only; the builder refuses otherwise.
- **The resolver decides what a name orders by**, including a choice ordered by its label instead of its id. The
  framework does not let a resolver decline a direction: the direction is the request's.
- **The name is request text.** It reaches the resolver as written and nothing else. A resolver looks it up; it never
  splices it into an expression or a statement.
- **Where rows without a value go.** `SortKeySelector<T>.By(selector, SortNulls.Last)` orders them after every value
  in both directions, `First` before; `Default` leaves it to the database. A run-time value is absent on most rows,
  so the choice is at the selector, where the family's keys need it. Declared keys keep the database's order
  (revisable: `Add` can take the same argument when a list needs it).
- **Both tiers.** The family is part of `SortKeySet`, which `SortMap<T>` and the SQL tier's `SqlSortMap<T>` share, so
  a family reads, refuses and exports the same on both. On the SQL tier the resolver answers a `SqlSortColumn<T>` of
  the record, a column the handler's statement computes (`coalesce((field_values ->> {key})::numeric, 0) AS
  field_sort`); sort columns stay non-nullable there (ADR-0168). The handler has to know which field the sort names
  before it writes the statement, so its resolver notes the field when the sort is validated; one computed column
  holds one field, so the resolver refuses a second name of the family in the same sort unless the record computes
  more columns. A keyset cursor carries the family keys it was read under, so a cursor of one field is refused for
  another although both order by the same column; a cursor of declared keys is what it was before.
- **The schema says so.** `methods.{method}.sortKeyFamilies` lists each family as `{ "prefix", "direction" }` next to
  `sortKeys`, from the same static map, and the generated client exports `rpcSortKeyFamilies`. A client offers a
  family's keys from the definitions it already shows as columns. A handler without a family exports what it exported
  before, byte for byte.

### 2. A typed read of a JSON member, for EF Core on PostgreSQL

`Elarion.EntityFrameworkCore` ships `JsonMember`, four methods that read one top-level member of a JSON object an
entity holds as text in a `jsonb` column:

| Method | Reads | As |
|---|---|---|
| `JsonMember.Text(json, member)` | a string, or a number or Boolean as its text | `string?` |
| `JsonMember.Number(json, member)` | a JSON number, or a string of an optional sign, digits and an optional fraction, of at most 28 digits | `decimal?` |
| `JsonMember.Date(json, member)` | a string `yyyy-MM-dd` that is a date | `DateOnly?` |
| `JsonMember.Boolean(json, member)` | a JSON Boolean, or the string `true` or `false` | `bool?` |

- **Reading never fails.** No object, no member, JSON `null`, or a value that does not read as the type is `null`:
  an array or a scalar where the object should be, an object or an array as the member, a number of more than 28
  digits (what a `decimal` always holds; a longer one would fail the query when its value is read back). One
  hand-edited row costs that row its place in the order, not the list.
- **One meaning in two places.** `UseElarionJsonMembers()` on the context's options teaches EF Core to translate the
  calls for PostgreSQL: `jsonb_extract_path_text` for the member, and for a number or a date a `CASE` that tests the
  text before it casts (`regexp_like`, `pg_input_is_valid`; both in PostgreSQL 16, the minimum, ADR-0177), so the
  cast cannot raise. The column must be `jsonb`; a `json` or `text` column is refused by name, because `json` keeps
  what `jsonb` normalizes (a number's exponent, a repeated name) and would read differently from memory. The methods also have bodies with the same rules, so the EF Core in-memory provider and a rule
  applied to objects (ADR-0102) give the same answer in a unit test. Without the options call a query that reaches a
  call fails to translate, loudly.
- **PostgreSQL only.** Another relational provider is refused by name when the query is translated (ADR-0226). SQLite
  has no test for "this text is a date" that could keep the rule.
- **It is the selector, not a vocabulary.** A call is an ordinary expression: it goes into
  `SortKeySelector<T>.By(...)`, into a `Where`, into a projection. It reads both ways of storing a scalar: canonical
  text and a native JSON number or Boolean.
- **Indexing stays the application's.** At this tier a sort over a `jsonb` expression on a few thousand rows needs no
  index. A number or a text that is sorted or filtered often gets an expression index. A date cannot: its test is not
  immutable (`pg_input_is_valid`), so a date that needs an index gets a column of its own and a declared key.
- **One difference remains.** Text orders by the database's collation on PostgreSQL and ordinally in memory.
- **The SQL tier needs none.** There the handler writes `(field_values ->> {key})::numeric` in its statement.

### 3. Filters stay typed request members; there is no filter map

A key family extends a list that already exists. For sorting that list is the sort map. For filtering Elarion has no
such list: a filter is a typed request member the handler translates, also for the columns known at compile time. A
"filter family" would therefore be a filter map introduced through the back door: a set of filter keys, an operator
vocabulary per type (contains, range, one of, empty), a wire grammar, validation codes and a schema export, designed
from one application's run-time fields while every static column keeps its typed member. That would give a list two
ways to filter.

What a filter by a run-time key lacked was not a map but section 2. With `JsonMember`, an application translates a
filter over any number of record kinds once, in one generic method over the interface its records share, and the
selector is the one its sort family resolves:

```csharp
// request member: IReadOnlyList<FieldFilter>? Fields, a union or a record of the application's own
query = filter.Kind switch {
    FieldKind.Number => query.Where(r => JsonMember.Number(r.FieldValues, key) >= filter.From
                                      && JsonMember.Number(r.FieldValues, key) <= filter.To),
    FieldKind.Date => query.Where(r => JsonMember.Date(r.FieldValues, key) >= filter.FromDate),
    FieldKind.Choice => query.Where(r => filter.Values.Contains(JsonMember.Text(r.FieldValues, key))),
    _ => query.Where(r => JsonMember.Text(r.FieldValues, key)!.Contains(filter.Text)),
};
```

A filter map is a decision of its own, and its driver is not a run-time key. It is due when a list component's
server-paged mode offers column filters for declared columns, because then a client needs to read from the schema
which columns filter and how. It would be designed for declared columns first and gain families the way the sort map
does here.

### 4. A value whose type is chosen at run time stays in the application's contract

The framework ships no value type. Two patterns are documented, and the choice is the application's:

1. **Canonical text with exported formats.** The value member is a string. The format per kind is a written
   contract: the application exports each format as a client constant (`[ClientConstants]`: a pattern for a number,
   one for a date), the definitions query carries each field's kind, and the handler checks every value against its
   definition inside the transaction and answers `AppError.Validation` at the value's path (tier two, ADR-0027).
2. **A discriminated union.** An abstract record with `[JsonPolymorphic]` and one `[JsonDerivedType]` per kind. The
   schema exports the cases with the discriminator as a constant, and the generated client renders a TypeScript union
   the discriminator narrows and a Zod union that accepts each case and refuses a value of no kind. Spec 0087 proves
   this with a test from the C# record to the generated client. The first draft recommended this pattern untested,
   and it did not work: the export dropped the discriminator from each case's `required` list, and the generator
   rendered `const` as `unknown`, so two cases of one shape collapsed into one type and the Zod schema accepted any
   discriminator. Both are fixed with the spec. The discriminator's name is the application's
   (`TypeDiscriminatorPropertyName`).

**Canonical text is the recommended pattern when the store holds canonical text or when values are decimals; the
union when a new contract's kinds have natural JSON types.** The reasons, and the cost of moving:

- Which kind a field takes is data. Tier one (DataAnnotations, the generated Zod schemas, an MCP tool's input
  schema) can check that a value is *of some kind*, never that field X takes a number. The handler's check stays in
  both patterns; the union adds the JSON type of each value and the list of kinds in the schema.
- The store of the application above is canonical text, and `JsonMember` reads it as it is. A union on the wire adds
  a conversion in both directions between the union and the stored text, on every save and read.
- A number field holds what `decimal` holds, 28 digits. The generated client's `number` holds 15 to 17. Canonical
  text carries every digit.
- An application that already ships canonical text changes the wire shape of every command and response that carries
  values (about 50 and 25 above), which breaks every outside caller of its API, and rewrites each form's value
  handling. Nothing a user sees improves. The move is not worth it for such an application; exporting the formats as
  constants closes the "unwritten second contract" gap at the cost of one class.

## Consequences

- `Elarion.Paging` gains `SortKeyFamily`, `SortKeySelector<T>`, `SortNulls`, `SortKeySet.KeyFamilies`,
  `SortMapBuilder<T>.AddFamily` and `SortMap<T>.WithFamily`; `Elarion.Sql` gains `SqlSortMapBuilder<T>.AddFamily` and
  `SqlSortMap<T>.WithFamily`. `SortRefusal` carries the families, and the default message names them. `SortKeySet`
  gains a protected constructor that shares another set's keys, so binding costs no more than the binding.
- The schema gains `sortKeyFamilies` and the generated client `rpcSortKeyFamilies`, both only where a family is
  declared.
- `Elarion.EntityFrameworkCore` gains `JsonMember` and `UseElarionJsonMembers()`, and with them a reference to
  `Microsoft.EntityFrameworkCore.Relational`, which every relational provider brings anyway.
- The client generator reads the JSON Schema keyword `const`, and the schema keeps a polymorphic case's discriminator
  required.
- A list that shows run-time values as columns needs nothing of this to *show* them: it returns the stored member map
  in its rows. A list the browser sorts and filters needs nothing more. The family and `JsonMember` are for lists the
  server pages.
- Two frictions noted with the same rollout need no decision here. Shared types listed in every module's JSON context
  are gone since shared JSON metadata is described once (ADR-0180, ADR-0187): an application adopts
  `[assembly: SharedJsonMetadata]`. Named shapes in the generated client are ADR-0125, proposed and not built.

## Rejected alternatives

- **A sort map built per request.** Works today, but the schema loses every key, and the map is rebuilt per request.
- **The handler parses run-time keys itself** and calls `Apply` for the rest. The combination rules, the level cap and
  the refusal are re-implemented per application, and the schema says nothing.
- **A resolver that receives the request or a cancellation token and loads definitions itself.** The handler has the
  definitions before it pages (it needs them for the columns), and a synchronous lookup keeps `Validate` and `Apply`
  free of I/O.
- **Denormalizing hot fields into columns.** A valid optimisation for one field, not a way to make every field
  sortable.
- **A filter map now, with families.** Section 3.
- **A `JsonMember` that casts without a test.** Shorter SQL, but one value that does not read as the type fails every
  list that sorts by its field, and the in-memory body cannot fail the same way.
- **Translating the read with the provider's own JSON mapping** (`JsonDocument`, an owned JSON type). It needs the
  entity to hold the column as that type; a column held as text, which a merge-on-write store prefers, has no
  translation.
- **A framework value type** (`DynamicValue` in `Elarion.Abstractions`, with conversions, an EF Core converter, the
  generator's formatting and the spreadsheet column kinds of ADR-0108 mapped onto it). One vocabulary across the
  operation wire, spreadsheets and SQL, at the cost of a surface designed from one application's fields and a pull
  towards an entity-attribute-value toolkit. Revisable when a second Elarion feature needs the same kinds.
- **JSON values** (`JsonElement`). The schema exports `{}`: no tier-one check at all, and an MCP client learns nothing.
- **A run-time schema per request.** Exact, but every client needs a second call and a schema-to-validator step at run
  time, and `rpc-schema.json` stops being the whole contract.
