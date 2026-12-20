---
type: Plan
title: "Plan for spec 0087: sort key families, JsonMember, and the discriminated union in the client"
description: "How spec 0087 is built: families in SortKeySet with the binding in SortMap and SqlSortMap and the export in the schema; JsonMember with a method-call translator behind an options extension in Elarion.EntityFrameworkCore; const and the polymorphic union in the client generator; three work packages over disjoint files, and where the tests sit."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-20T22:40:00Z }
status: draft
---
# Plan for spec 0087: sort key families, JsonMember, and the discriminated union in the client

Builds [spec 0087](0087-run-time-sort-keys-and-json-members.md) as decided in
[ADR-0122](../docs/decisions/0122-typed-dynamic-values-and-runtime-sort-keys.md). The branch
`feat/runtime-keys-and-dynamic-values` starts from `main`. The work is three packages over disjoint files, so they can
be built side by side and merged without conflicts. The ADR, this spec, `CHANGELOG.md`, `GLOSSARY.md`, the decision
index and `docs/log.md` are written once, outside the three packages.

## Package A: sort key families (FR-001 to FR-012)

### `Elarion.Paging`

- `SortKeyFamily(string Prefix, SortDirection Direction)`: a public sealed record next to `SortKey`.
- `SortNulls { Default = 0, First = 1, Last = 2 }`.
- `SortKeySet`:
  - A second protected constructor takes the families; the existing one passes none, so a derived type outside the
    framework keeps compiling. It checks FR-003's build rules (a declared key starting with a prefix, a prefix starting
    another, both `OrdinalIgnoreCase`) and throws `ArgumentException`.
  - `public IReadOnlyList<SortKeyFamily> KeyFamilies { get; }`, empty without families.
  - `ParseLevels` keeps its order of work: blank, then the level count, then each token. A token found in the declared
    keys is a declared key, as today. Otherwise the first family whose prefix the token starts with (ignoring case)
    takes it: the rest of the token is the name. An empty name, or a `null` from the hook below, is `UnknownKey` with
    the whole token as the key. A map without families takes none of these branches and allocates nothing more than
    today.
  - The hook: `protected virtual object? ResolveFamilyKey(int family, string name)`, `null` in the base. It is called
    once per family key per parse, after the level cap (FR-008). What it returns travels in the level, so the
    applying call does not ask the resolver again.
  - `SortLevel` gains what a family key needs: `Index` is `-1` for a family key, and `Family` (its position in
    `KeyFamilies`), `Name` and `Bound` (the hook's answer) are set. Keep it a `readonly record struct`.
  - Repeated keys: two family levels repeat when family and name match, name compared `OrdinalIgnoreCase`.
  - `SortRefusal` gains `KeyFamilies` as an init property with an empty default, so existing positional
    construction keeps compiling. `DefaultMessage` appends each prefix as `prefix*` after the allowed keys.
- `SortKeySelector<T>`: a public abstract class with an internal constructor, and the static factory
  `SortKeySelector<T>.By<TKey>(Expression<Func<T, TKey>> selector, SortNulls nulls = SortNulls.Default)`. The typed
  subclass holds the selector and builds `OrderBy`/`ThenBy` as `SortMapBuilder.Add` does today. For `First`/`Last` it
  first orders by `selector == null` (an `Expression<Func<T, bool>>` built with `Expression.Equal` against a `null`
  constant of `TKey`, reusing the selector's parameter): ascending for `Last`, descending for `First`, in both
  requested directions, then by the selector in the requested direction. `By` throws `ArgumentException` when
  `TKey` cannot be `null` (a non-nullable value type) and `nulls` is not `Default`. No dynamic LINQ, no reflection
  over members: AOT-safe as the rest of the map.
- `SortMapBuilder<T>.AddFamily(string prefix, SortDirection direction = Ascending)`: flushes the open entry and opens
  a family, so the `ThenBy` calls that follow are its tiebreakers. Checks FR-003's prefix rules. Re-adding a prefix
  replaces the family in place, as re-adding a key does.
- `SortMap<T>`:
  - Holds, per family, its tiebreakers and declared direction, and an array of bound resolvers
    (`Func<string, SortKeySelector<T>?>?[]`, all `null` on the built map).
  - `WithFamily(string prefix, Func<string, SortKeySelector<T>?> resolve)` returns a new `SortMap<T>` that shares the
    entries, keys and families and copies the resolver array with one slot set. `ArgumentException` for an unknown
    prefix.
  - Overrides `ResolveFamilyKey` to ask the slot's resolver.
  - `Apply` treats a level with `Index < 0` like an entry made of the bound selector, the family's declared direction
    and the family's tiebreakers. Refactor `SortEntry<T>` so a declared key and a resolved family key go through one
    code path (first key `OrderBy`, later keys `ThenBy`, tiebreakers of the last).
- `QueryablePagingExtensions.ToOffsetPageAsync` needs no change: it takes the bound map.

### `Elarion.Sql`

- `SqlSortMapBuilder<T>.AddFamily(prefix, direction)` and `ThenBy` after it, as above.
- `SqlSortMap<T>.WithFamily(string prefix, Func<string, SqlSortColumn<T>?> resolve)`, same shape as on `SortMap<T>`,
  and the `ResolveFamilyKey` override.
- `SqlSortMap<T>.Resolve` adds a family level's column and tiebreakers like a declared key's.
- FR-011: `SqlOrderTerm<T>` gains an optional key identity (the family key as normalized: prefix as declared plus the
  name lower-cased invariantly), set for a term that came from a family key. `CursorTag` mixes it in when present, so
  a cursor read under `field:a` is refused under `field:b` even when both resolve to one column. Terms of declared
  keys leave it `null`, so every existing cursor keeps its tag.
- `SqlPagingExtensions` needs no other change: `QueryOffsetPageAsync` and `QueryKeysetPageAsync` take the bound map.
- The SQL generator's described statements (`SqlRecordMapperGenerator.Statements.cs`) do not change: the page prefix
  and suffix stay as they are.

### `Elarion.Schema`

- `OperationSchemaExporter.BuildSortKeysNode` also reads `KeyFamilies` by reflection (the export references no paging
  package) and returns the families; the caller writes `sortKeyFamilies` after `maxSortLevels` when there is at least
  one. The array holds `{ "prefix": …, "direction": "ascending" | "descending" }`.
- `ELRPC012` (several static sort maps) is unaffected: a bound map is a local.

### Tests (xUnit v3, `tests/Elarion.Tests`)

- `Paging/SortMapTests.cs`: one test per acceptance scenario of the first three stories, over LINQ to objects as the
  file does today; the nulls-last scenarios with a `decimal?` selector.
- `Paging/QueryablePagingExtensionsTests.cs`: an offset page read with a bound map.
- `Sql/SqlPagingTests.cs` (SQLite) and `Sql/PostgreSqlPagingTests.cs`: an offset page and a keyset page with a family,
  and the cursor refused under another family key.
- `JsonRpc/ClientExportsSchemaTests.cs` and `JsonRpc/SqlSortMapSchemaTests.cs`: `sortKeyFamilies` exported for a map
  with a family, absent without.

### Published pages

- `docs/capabilities/pagination.mdx`: a section "Sort keys known only at run time" after the multi-key sort, with the
  EF Core example of ADR-0122, the SQL tier's example, the refusal, and the schema export.
- `docs/capabilities/transports/schema-generation.mdx`: the `sortKeyFamilies` row and the example.

## Package B: the client generator (FR-013, FR-020 to FR-022)

### `src/elarion-client-generator`

- `schema.ts`: `sortKeyFamilies?: RpcSortKeyFamilySchema[]` on the method, `const?: unknown` on `JsonSchema`.
- `client-exports-source.ts`: `rpcSortKeyFamilies` and `RpcSortKeyFamilies`, emitted after `rpcMaxSortLevels` only when
  a method has a family (the pattern of the neighbouring blocks, so a schema without one is byte-identical).
- `json-schema-to-ts.ts`: a node with `const` renders `JSON.stringify(value)`, with ` | null | undefined` when the node
  is nullable; before the `enum` branch.
- `json-schema-to-zod.ts`: a node with `const` renders `z.literal(value)`.
- The union: first find out what the export writes for a polymorphic record (the C# test below). System.Text.Json's
  exporter writes `anyOf` with one object schema per derived type, each with the discriminator property as
  `{ "const": "<value>" }` and listed in `required`. `unionAlternatives` already types an alternative with
  `properties` as an object and the Zod side already emits `z.strictObject` per case, so `const` is expected to be the
  missing piece. Fix what else the test shows (a `$ref` to a sibling case, a base-type alternative, a discriminator the
  export leaves out), in the generator or in `OperationSchemaExporter`, whichever is at fault. Do not add `oneOf`.
- `tests/generate.test.ts`: `const`; the union from the exported fixture, with a type-check of narrowing
  (`tests/type-check.ts` runs under `moduleResolution: NodeNext`) and Zod parsing of each case and of the two refused
  values; `rpcSortKeyFamilies`; and the snapshot of a schema without either unchanged.

### `tests/Elarion.Tests`

- A new test file under `JsonRpc/` that exports a handler whose request has a member of a polymorphic record
  (`[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]`, cases text, number and date) through
  `OperationSchemaExporter` with source-generated metadata, asserts the exported member schema, and keeps a committed
  fixture the generator test reads in step with it (the pattern `ClientExportsSchemaTests` uses for its fixtures, if
  it has one; otherwise assert the shape here and copy it into the generator's fixture with a comment naming this
  test).

### Published pages

- `docs/capabilities/transports/typescript-client.mdx`: `rpcSortKeyFamilies` in the exports table and example; a
  section on a polymorphic record as a discriminated union.
- `docs/capabilities/serialization.mdx`: "A value whose type is chosen at run time", the two patterns of ADR-0122
  section 4 with one example each and when to pick which.

## Package C: `JsonMember` (FR-014 to FR-019)

### `Elarion.EntityFrameworkCore`

- `Elarion.EntityFrameworkCore.csproj` references `Microsoft.EntityFrameworkCore.Relational` (the version is in
  `Directory.Packages.props`); update the comment that says the package touches no provider API, and
  `docs/reference/packages.mdx` if it lists the dependency.
- `JsonMember`: a public static class with `Text`, `Number`, `Date`, `Boolean` `(string? json, string member)`. The
  bodies are the in-memory meaning (FR-018): parse with `JsonDocument`, catch `JsonException`, read the member by
  `ValueKind`. `Number`: a JSON number through `TryGetDecimal`; a string that matches
  `^[+-]?[0-9]+(\.[0-9]+)?$` through `decimal.TryParse` with the invariant culture; else `null`. `Date`: a string
  through `DateOnly.TryParseExact("yyyy-MM-dd", invariant)`. `Boolean`: `True`/`False`, or the strings `true`/`false`.
  `Text`: a string as itself, a number or Boolean as its raw text, anything else `null`. Use `[GeneratedRegex]`.
- `UseElarionJsonMembers()` on `DbContextOptionsBuilder` and `DbContextOptionsBuilder<TContext>`, next to
  `UseElarionQuerySets`: adds an `IDbContextOptionsExtension` (model: `MultiTenancy/TenantScopeOptionsExtension.cs`)
  whose `ApplyServices` registers an `IMethodCallTranslatorPlugin` through
  `EntityFrameworkRelationalServicesBuilder.TryAdd`.
- The translator (`IMethodCallTranslator`), given `ISqlExpressionFactory` and the provider's name
  (`IDatabaseProvider` or `ICurrentDbContext`), matches the four `MethodInfo`s:
  - Not Npgsql (`Npgsql.EntityFrameworkCore.PostgreSQL`): throw `InvalidOperationException` naming the provider
    (FR-019).
  - `text := jsonb_extract_path_text(json, member)` (a nullable function, arguments propagate nullability; `string`).
  - `Text`: `text`.
  - `Number`: `CASE WHEN regexp_like(text, '^[+-]?[0-9]+(\.[0-9]+)?$') THEN CAST(text AS numeric) END`.
  - `Date`: `CASE WHEN regexp_like(text, '^[0-9]{4}-[0-9]{2}-[0-9]{2}$') AND pg_input_is_valid(text, 'date') THEN
    CAST(text AS date) END`.
  - `Boolean`: `CASE text WHEN 'true' THEN TRUE WHEN 'false' THEN FALSE END`.
  The `CASE` guards the cast; PostgreSQL does not evaluate a `THEN` whose test is false for a non-constant operand.
  A JSON number reads through the same text: `jsonb` prints a number without an exponent.
  The JSON argument is the entity's `string` property mapped to `jsonb`; say in the XML doc that the column must be
  `jsonb`.
- Check the differences FR-018 forbids and settle each in favour of one rule on both sides, in code and in the XML
  docs: a JSON number with an exponent, a number beyond `decimal`, a `Text` of an object or array ("As built" says
  how each was settled).

### Tests

- `EntityFrameworkCore/JsonMemberTests.cs`: the in-memory meaning, one theory over the inputs of the scenarios.
- `EntityFrameworkCore/JsonMemberPostgreSqlTests.cs` on a PostgreSQL container (the fixtures of
  `Pipeline/PostgreSqlUnitOfWorkFixture.cs` or `BulkOperations/PostgreSqlBulkInsertFixture.cs` show how the test
  project starts one): an entity with a `string?` property mapped `jsonb`; every scenario of the sixth story; a
  parity test that runs each input through both the database and the method body and compares; an order through a
  `SortMap<T>` family with `SortNulls.Last` once package A is merged (until then with `OrderBy` on the null test and
  the value); the generated SQL asserted for one number read, so a change of shape is seen.
- The untold PostgreSQL context and the SQLite context of the seventh story
  (`EntityFrameworkCore/ElarionValueConventionsSqliteTests.cs` shows a SQLite context in this project).

### Published pages

- `docs/capabilities/entity-framework.mdx`: "Reading a member of a JSON column", with the options call, the four
  methods and their rules, the filter example of ADR-0122 section 3, and an expression index.

## Outside the packages

- `GLOSSARY.md`: **Sort key family** (next to **Sort map**), and the sort map entry says a map may declare families.
- `CHANGELOG.md`, `[Unreleased]`: one entry per package.
- `.agents/skills/elarion/SKILL.md`: a line where it describes sort maps, if it lists what a sort map can do.

## Order and checks

Packages A, B and C start together. B's `rpcSortKeyFamilies` depends only on the schema shape fixed above, and C's
family test waits for A. After the merge: `dotnet build Elarion.slnx --configuration Release`, `dotnet test --project
tests/Elarion.Tests/Elarion.Tests.csproj --configuration Release`, `npm ci && npm run build && npm test` at the root,
and `make check`.

## As built

Where the code differs from the sections above, and why:

- **Binding shares the set.** `SortKeySet` has a protected constructor that takes another set and shares its keys,
  families and lookup, so `WithFamily` does not run the build checks again per request.
- **A repeated family key is found before the resolver is asked**, so a resolver that compares names by case still
  sees `field:built,field:BUILT` refused as repeated.
- **The cursor identity is on the resolved order, not on a term.** `Resolve` drops a column that is already in the
  order, which would drop a term's key with it. The family keys travel with the order, one per requested key, and the
  tag mixes them only when there is one; a test pins a cursor made before the change.
- **The SQL tier's statement needs the field before the page is read.** The resolver notes the field when the sort is
  validated and refuses a second one, as the pagination page shows; a PostgreSQL test runs it over a `jsonb` column.
- **The export, not the serializer, dropped the discriminator** from each case's `required`; the fix is in
  `ApplyRequiredness`. `const` is typed as a scalar in the generator, and a `const` of an object or array is refused.
- **`JsonMember` guards more than the plan listed.** Every translation tests `jsonb_typeof(json) = 'object'`, because
  on an array `jsonb_extract_path_text` reads the name as an index. `Number` reads at most 28 digits on both sides,
  because the provider throws when it reads back a numeric a `decimal` cannot hold exactly. The in-memory `Number`
  reads a JSON number from the text `jsonb` would print for it, so an exponent agrees. A JSON argument not mapped to
  `jsonb` is refused. The PostgreSQL fixture runs version 16, the minimum.
- **The fixture of the union** is `src/elarion-client-generator/tests/polymorphic-member-schema.json`, linked into
  the test project, so the C# export test and the generator test read one file.
