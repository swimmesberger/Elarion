---
type: Architecture Decision Record
title: "ADR-0122: Typed dynamic values in the RPC contract, and sort keys known only at run time"
description: "Draft: values whose type is chosen at run time (custom fields) travel as a closed, discriminated union the schema exports, not as canonical strings, with per-field rules checked in the handler; a sort map gains a key family whose keys a resolver whitelists per request; filters stay typed request members."
status: draft
---
# ADR-0122: Typed dynamic values in the RPC contract, and sort keys known only at run time

- Status: Proposed (draft for discussion; nothing is built)
- Date: 2026-11-28
- Related: [ADR-0027](0027-declarative-request-validation.md) (two-tier validation),
  [ADR-0082](0082-requiredness-comes-from-nullability-in-both-directions.md) (requiredness from nullability),
  [ADR-0100](0100-the-schema-exports-constants-presets-and-limits.md) (the schema exports limits and sort keys),
  [ADR-0108](0108-spreadsheet-records.md) (run-time worksheet columns, amendment of 2026-11-27),
  [ADR-0120](0120-offset-pages-and-multi-key-sorts.md) (sort maps and multi-key sorts),
  [ADR-0121](0121-member-scoped-permissions.md) (member-scoped permissions)

## Context

An application on Elarion lets administrators define custom fields per kind of record (a text, a number, a date, a
choice from a list, a yes/no), and every record carries values for them. Two contract gaps showed up while building it;
neither blocks the feature, both push work into each application.

**(a) Values whose type is chosen at run time.** The values travel as canonical strings keyed by field id
(`{ "values": { "<fieldId>": "12.50" } }`): the server parses each by the field's type, the client formats it back.
The contract says only `Record<string, string>`, so tier-one validation (DataAnnotations, the generated Zod schemas)
cannot check that a number field holds a number, MCP clients see untyped strings with no hint of the field's type, and
every client re-implements the canonical formats (decimal separator, date form, choice keys).

**(b) Sort and filter keys known only at run time.** A list of records may show custom fields as columns, and a user
expects to sort by them. `SortMap<T>` is a static whitelist (ADR-0120): its keys are fixed when the handler type loads,
the schema exports them as `sortKeys`, and a key the map does not know falls back to the default sort. A custom field's
key (`field:<id>`) exists only once the field is defined, so no static map can list it. Filtering by a custom field has
the same shape, but Elarion has no filter map: filters are typed request members a handler translates itself.

The answer must hold for the scale tier (ADR-0025): one PostgreSQL, values in a child table or a `jsonb` column, a few
thousand records per list.

## Options for (a)

1. **Canonical strings, as today, plus a field-definitions query.** The client loads the definitions and builds its
   validators and inputs from them; the handler parses and validates each value (tier two). No framework change. Tier
   one and MCP stay blind; the canonical formats are an unwritten second contract every client copies.
2. **A closed, discriminated union in the application's contract.** `CustomFieldValue` as an abstract record with
   `[JsonPolymorphic]` and one `[JsonDerivedType]` per kind (`TextValue(string)`, `NumberValue(decimal)`,
   `DateValue(DateOnly)`, `ChoiceValue(string)`, `BooleanValue(bool)`), keyed by field id. The schema exports an `anyOf`
   whose cases the discriminator tells apart, so the generated types and Zod check each value's type, and MCP clients
   see the kinds. Which kind a field takes, its limits and its choices are data, so they stay tier two: the handler
   checks them against the definitions inside the transaction and answers `AppError.Validation` at
   `values.<fieldId>`. Storage may keep canonical strings; only the wire changes. No framework change.
3. **A framework value type.** The same union shipped in `Elarion.Abstractions` (`DynamicValue`), with conversions to
   and from canonical strings, an EF value converter, the generator's TypeScript formatting, and the
   `SpreadsheetColumnDefinition` kinds of ADR-0108 mapped onto it. One vocabulary across RPC, spreadsheets and SQL, at
   the cost of a framework surface designed from one application's fields, and a pull toward an EAV toolkit Elarion
   does not want to own.
4. **JSON values** (`JsonElement`). The schema exports `{}`: no tier-one validation at all, and an MCP client learns
   nothing. Rejected.
5. **A run-time schema per request.** The method's schema references a query that returns the field definitions as
   JSON Schema, and the client composes Zod at run time. Exact, but every client — MCP included — needs a second call
   and a JSON-Schema-to-validator step at run time, and the static `rpc-schema.json` stops being the whole contract.

**Proposed for (a): option 2**, as the documented pattern, with the per-field rules in the handler. It closes the
tier-one and MCP gaps with what the framework already exports, and keeps the decision about which kinds exist in the
application. Option 3 becomes worth it when a second application, or a second Elarion feature (a form builder, the
spreadsheet run-time columns reading back), needs the same kinds; option 2 then migrates by moving the union.
Before the pattern is documented, a generator test must show the discriminated union renders as a TypeScript union
and a Zod union (the generator supports `anyOf` and `enum`, not `oneOf`).

## Options for (b)

1. **A key family on the sort map.** `SortMapBuilder<T>.AddFamily("field:", resolver)`, where the resolver receives
   the key's suffix and returns a typed selector (`Expression<Func<T, TKey>>`) or null. The handler supplies the
   resolver per request (from the definitions it loaded), so the whitelist is still the server's: an unknown id reads
   as an unknown key and falls back to the default sort, as today. Multi-key sorts, the level cap and the tiebreakers
   apply to family keys unchanged. The schema exports the family (`sortKeyFamilies: [{ "prefix": "field:" }]`) next to
   `sortKeys`; the client offers its keys from the definitions it already shows as columns.
2. **A sort map built per request.** The handler builds a `SortMap<T>` from the definitions on each call (or caches one
   per definitions version). Works today, but the schema export, which reads the handler's one static map, loses every
   key, and the map is rebuilt for each request.
3. **The handler parses dynamic keys itself** and calls `SortMap.Apply` for the rest. No framework change, but the
   combination rules (`+city,-field:x`), the level cap and the fallback are re-implemented by each application, and
   the schema says nothing.
4. **Denormalize hot fields into columns** (generated columns, expression indexes) and add them to a static map. A
   valid optimisation for a field sorted often, not a way to make every field sortable.

**Proposed for (b): option 1** for sorting. Indexing stays the application's: at this tier a sort over a correlated
subquery or a `jsonb` expression on a few thousand rows is fast enough, and an expression index serves a hot field.
**Filters stay typed request members**: a filter vocabulary (equals, range, contains, empty) depends on the field's
kind and the application's UI, so a request member such as `IReadOnlyList<FieldFilter>` — itself a union like option 2
of (a) — translated by the handler is the right seam; the framework adds nothing until two applications share a
vocabulary.

## Consequences (if accepted)

- (a) needs no framework code: a documentation page section on dynamic values and a generator test proving the union
  renders. MCP tool schemas list the value kinds; tier one rejects a value of the wrong kind before the handler runs.
- (b) adds `AddFamily` to `SortMapBuilder<T>`, a resolver parameter to `Apply` (or a per-request `With(resolver)`),
  `sortKeyFamilies` to the schema and `rpcSortKeyFamilies` to the generated client. A handler without families is
  byte-identical.
- Rejected here and revisable: a framework value type (until a second consumer), JSON values, run-time schemas, a
  filter map.

## Open questions for review

- Does the discriminator name (`$type` or `kind`) belong to the application or to a documented convention?
- Should a family resolver be able to decline a direction (a choice field sorted by its label, not its key)?
- Is one prefix per family enough, or does a list need two families (custom fields and, say, computed metrics)?
