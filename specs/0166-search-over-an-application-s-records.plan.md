---
type: Plan
title: "Plan 0166: Search over an application's records"
description: "How spec 0166 is built: SearchPageAsync and what it writes into a statement, the function and its migration stream, vector columns and the reload of types, the page, the Billing sample, what a prototype outside src/ showed on 100,000 rows, the tests, and six slices."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T18:20:00Z }
status: stable
---
# Plan 0166: Search over an application's records

Creates [ADR-0319](../docs/decisions/0319-search-over-records-is-one-call-over-a-folded-text-column.md). Relies on ADR-0056, ADR-0143,
ADR-0144, ADR-0145, ADR-0158, ADR-0190, ADR-0226 and ADR-0287. Nothing is built. The code below ran in a prototype outside `src/`,
through the packages of this branch, unless a line says otherwise.

## What a developer writes

The host registers the search once: `builder.Services.AddElarionPostgreSqlSearch()`. A migration of the application or of a module adds
the column:

```sql
ALTER TABLE clients ADD COLUMN search text NOT NULL
  GENERATED ALWAYS AS (elarion_search_text(number || ' ' || name || ' ' || email)) STORED;
```

The handler:

```csharp
[ResourceFilter<Client>(OwnerProperty = nameof(Client.OwnerId), Shared = true)]
public sealed partial class ClientAccess;

static readonly SqlSortMap<ClientHit> Sort = SqlSortMap<ClientHit>
    .CreateBuilder("relevance", ClientHit.SortBy.Position).ThenBy(ClientHit.SortBy.Name).ThenBy(ClientHit.SortBy.Id)
    .Add("name", ClientHit.SortBy.Name).ThenBy(ClientHit.SortBy.Id)
    .Build();

public async ValueTask<Result<SearchPage<ClientHit>>> HandleAsync(Query query, CancellationToken ct) {
    if (Sort.Validate(query.Sort) is { } badSort) return badSort;
    return await db.SearchPageAsync<ClientHit>(query.Search, $"c.search", s => $"""
        SELECT c.id, c.number, c.name, c.email, {s.Position} AS position
        FROM clients c
        WHERE {ClientAccess.Allows(user, ResourceOperation.Read, "c")} AND {s.Matches}
        """, query, Sort, cancellationToken: ct);
    // A record with [SqlTenantScoped] also needs: AND c.tenant_id = {db.TenantId<Guid>()}
}
```

Later, for a large table and for typing errors, a second migration and one option, `new SqlSearchOptions { SimilarWords = true }`:

```sql
CREATE EXTENSION IF NOT EXISTS pg_trgm;
CREATE INDEX ix_clients_search ON clients USING gin (search gin_trgm_ops);
```

## What changes in the packages

- **`Elarion.Abstractions`**: `SearchPage<T>` beside `OffsetPage<T>`: the same members and `Similar`, with `Map` and `MapAsync`. A type of
  its own, because a page that nobody searched for is never similar.
- **`Elarion.Sql`**: `SqlSearch` (`Matches`, `Position`), `SqlSearchOptions` (`SimilarWords`, `MaxSize` with the default of the other pages)
  and `SearchPageAsync`. It calls `QueryOffsetPageAsync`, so page and total stay one round trip. The statement is a function because it is
  asked for twice, exactly and then similarly. The column is an interpolated text and not a `string`, so nothing from outside can
  become SQL; `$"i.search || c.search"` works for a record found by the words of a joined one. A session that is not on Npgsql is
  refused (`SqlProviderDetection`).
- **`Elarion.Sql.PostgreSql`**
  - The stream `Elarion.Search` with the history `elarion_search_schema_history`, its one step, and `AddElarionPostgreSqlSearch()`.
  - The resolver for `vector` and `halfvec`, about 80 lines over Npgsql's extension interface (`NPG9001`). Two rules: it is the default for
    the two database types, or reading and a NULL parameter fail; and it answers nothing when only the CLR type is known, or it would
    take plain `float[]` parameters away from `real[]`. `BuildDataSource` adds it after `EnableNetworkTypes()`, which covers the
    tenants' sources and the module roles too. `EnableVectors()` is the same call for a host's own builder.
  - After the migrations at start the host's data source calls `ReloadTypesAsync()`, whether or not this host applied a step, because
    another one may have. It costs each start one more read of the type catalog. A tenant's source reloads after that tenant's migration.
- **`Elarion.Migrations`**: `MigrationStream.RunsFirst`; `MigrationStreamSet.Order` takes those streams first, in their own order.
- **`Elarion.Sql.Generators`**: an error for `vector` and `halfvec` on another type than `float[]`, where `[SqlColumn(TypeName)]` is read.
  It takes the next free number, `ELSQL081` today. `MapSchemaType` maps both types to `float[]` with the type name set; today such a
  column is `ELSQL029`. The generated statements need no change: the type name already reaches parameters and the copy.
- **`elarion-ui-headless`**: `matchedParts`, and `similar` in `PageView`, which `readPage` takes from the answer.
- No new package and no new package reference.

## The function in the database

```sql
CREATE FUNCTION elarion_search_text(input text) RETURNS text LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE
  RETURN ' ' || btrim(regexp_replace(
           replace(replace(replace(replace(translate(
             lower(regexp_replace(normalize(input, NFD), '[\u0300-\u036f]', '', 'g')),
             'øłđðıς', 'olddiσ'), 'ß', 'ss'), 'æ', 'ae'), 'œ', 'oe'), 'þ', 'th'),
           '[^[:alnum:]]+', ' ', 'g'));
```

It starts with a space, so that `' ab'` finds the start of every word. `RETURN` instead of a quoted body lets PostgreSQL record what it
depends on, and a dump restores without an error. Its text in the migration never changes again.

## What the call writes into the statement

```csharp
/// The condition: every typed word is in the text. True when nothing was typed.
public SqlStatement Matches {
    get {
        // Folded to true while planning. A database without pg_trgm fails here on the first search, not on the first typing error.
        var all = _needsTrigrams ? new SqlStatement($"word_similarity('', '') IS NOT NULL") : new SqlStatement($"TRUE");
        foreach (var word in _words)
            all = _similar && MayDiffer(word)
                ? new SqlStatement($"{all} AND {Similar(word)} <% {_column}")
                : new SqlStatement($"{all} AND {_column} ~ {Pattern(word)}");
        return new SqlStatement($"({all})");
    }
}

/// Where the first word stands; for similar hits, how far it is from the text. An int, ascending is better.
public SqlStatement Position => _words.Length == 0 ? new($"0")
    : _similar ? new($"(100 * (1 - word_similarity({Similar(_words[0])}, {_column})))::int")
    : new($"regexp_instr({_column}, {Pattern(_words[0])})");

// Each in a scalar SELECT: PostgreSQL folds the word once and not again for every row.
private static SqlStatement Pattern(string word) => new($"""
    (SELECT regexp_replace(CASE WHEN length(f) <= 3 THEN f ELSE ltrim(f) END, '([aou])e?', '\1e?', 'g') FROM elarion_search_text({word}) AS f)
    """);
// The threshold holds for the transaction, and the value depends on it, so it is set before anything is compared.
private static SqlStatement Similar(string word) => new($"""
    (SELECT CASE WHEN set_config('pg_trgm.word_similarity_threshold', '0.5', true) IS NOT NULL THEN btrim(elarion_search_text({word})) END)
    """);

internal static string[] Words(string? typed) =>
    [.. (typed ?? "").Replace('\0', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Where(w => w.Any(char.IsLetterOrDigit))];
internal static bool MayDiffer(string word) => word.Count(char.IsLetter) >= 4 && !word.Any(char.IsDigit);
```

- **Words.** Every kind of white space separates words, and so does NUL, which PostgreSQL refuses in a text. A word without a letter
  or digit is dropped.
- **The two questions.** The second is asked when the total is 0, similar words are on, and at least one word may differ. Its answer
  has `Similar` set when it holds hits.
- **The threshold** is set in the `SELECT` whose result the comparison needs, so it is set before the first row or index entry is
  compared. It ran on a new connection, under a generic plan, with the index: `Druckrei` found 5,004 rows, and none at the
  default of 0.6. Afterwards the connection had its default again.
- **A missing extension.** `word_similarity('', '') IS NOT NULL` stands in the exact question too, when similar words are on. PostgreSQL
  computes it while planning. The call turns the error `42883` into a message that names the extension, or the missing registration.

## Search by meaning and by words

The page has this statement, for articles with a stored `tsvector` named `words` and an `embedding`. It ran on PostgreSQL 17.12 with
pgvector 0.8.7, with five rows, as a prepared statement and not yet as a declared query:

```sql
WITH visible AS NOT MATERIALIZED (SELECT * FROM articles a WHERE a.owner_id = @userId),
by_words AS (
  SELECT id, row_number() OVER (ORDER BY ts_rank_cd(words, q) DESC, id) AS place
  FROM visible, websearch_to_tsquery('english', @text) AS q WHERE words @@ q
  ORDER BY place LIMIT 50),
by_meaning AS (
  SELECT id, row_number() OVER (ORDER BY distance, id) AS place
  FROM (SELECT id, embedding <=> @embedding::vector AS distance FROM visible WHERE embedding IS NOT NULL AND @embedding::vector IS NOT NULL ORDER BY distance LIMIT 50) AS nearest)
SELECT a.id, a.title, round(sum(1.0 / (60 + hit.place)), 5) AS score
FROM (SELECT * FROM by_words UNION ALL SELECT * FROM by_meaning) AS hit
JOIN visible a ON a.id = hit.id
GROUP BY a.id, a.title
ORDER BY score DESC, a.id;
```

- Each part reads through `visible`, so a hidden row takes nobody's place. The condition on `@embedding` matters: without it every article
  with an embedding was a hit when the query had none.
- `by_meaning` answers the nearest 50 however far they are, "Invoice rules" for a refrigerator among them. A largest distance depends on
  the model, so the page shows how to find it with 30 to 100 real queries.
- 60 is a convention, not a tuned value. Pages are cut from the fixed window of 50 per part.
- **Embeddings.** The handler that changes a text enqueues a job with the record as its `[JobKey]` and `WhenWaiting.Keep`. The job is
  `[NoTransaction]`, reads the text and its hash, asks the application's `IEmbeddingGenerator<string, Embedding<float>>`, and writes with
  the hash in the `WHERE`. The table stores the model's name. A new model gets a column of its own, filled before the search switches.
- **The query's embedding** has a time limit. When it is late, the parameter is null.
- **No index at first.** 30,000 vectors of 768 numbers took 160 to 190 ms for the nearest ten, and 3 ms when a filter left 150 rows. An
  HNSW index over 5,000 rows took 37 s to build and answered in under 2 ms. With an index a filter can remove hits: pgvector 0.8 needs
  `hnsw.iterative_scan`.
- After an upgrade to PostgreSQL 19 a stored `tsvector` is computed again, because word stems changed.

## Measurements

### The call: 100,000 rows, owner or shared, page and total

PostgreSQL 18.7 on a developer's machine that other sessions used at the same time (load 27 to 31). Generated clients with German names;
user-1 owns 10,000 of them, user-2 owns 1,000 and is granted 500 more. Milliseconds, median of 9 calls after 6 to warm up.

| Typed | user-2: hits | no index | index | user-1: hits | no index | index |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `Mueller Straßenb` | 1 | 83.5 | 1.6 | 11 | 83.1 | 1.7 |
| `bau` | 452 | 97.0 | 34.9 | 3,163 | 74.6 | 39.2 |
| `00042` | 1 | 80.1 | 0.6 | 10 | 70.9 | 0.8 |
| `ag` | 202 | 91.6 | 14.9 | 1,225 | 79.1 | 15.2 |
| blank | 1,500 | 44.7 | 19.6 | 10,000 | 9.4 | 9.4 |
| `Bäckereien` (similar) | 79 | | 58.9 | 479 | | 55.5 |
| `Strassenbua` (similar) | 69 | | 52.7 | 499 | | 54.2 |
| `Hofman Druckrei` (similar) | 4 | | 10.9 | 23 | | 5.5 |
| `99999999` (a number, one question) | 0 | | 0.6 | 0 | | 0.4 |

A caller who may see nothing got a total of 0 for `Strassenbua`, in 58 ms at best and 117 ms as the median. Without the index "owner or
shared" reads the whole table, because no index of the table answers the `OR`. `CopyInAsync` of the 100,000 rows with the column took
1.4 s. Slice 1 measures again on a quiet machine against SC-001: `bau` for user-2 is close to its limit.

### By length of the text and size of the tenant, without an index, page / count

| Rows and text | Whole table | Tenant of 1,000 | Tenant of 10,000 | Tenant of 50,000 |
| --- | ---: | ---: | ---: | ---: |
| 100,000 × 60 characters | 19–21 / 17–21 | 0.5 | 4–5 | 10–11 |
| 100,000 × 650 characters | 86–172 / 90–151 | 2 | 15–16 | 70–84 |
| 20,000 × 4,900 characters | 315–416 | | 42–48 (about 2,000 rows) | |
| 1,000,000 × 60 characters | 255 / 215 | | 35 / 27 (100,000 rows) | 98 / 85 (500,000 rows) |

### With the trigram index

| Rows and text | Index size | A selective word | A common word |
| --- | ---: | ---: | ---: |
| 100,000 × 60 characters | 10 MB | 0.2–1.3 | 0.2–1.3 |
| 100,000 × 650 characters | 58 MB | 5–17 | 12–78, one run 241 (three quarters of the rows match) |
| 20,000 × 4,900 characters | 36 MB | 6 | 42–217 |
| 1,000,000 × 60 characters | 70 MB | 4–8 | 29–163 |

The advice of the page follows from it: short fields need no index while a search reads up to about 100,000 rows, texts of some
hundred characters while it reads up to about 25,000. The second number is scaled down from the 100,000 rows, not measured.

These two tables are of an earlier form that compared with `LIKE`. Side by side, the regular expression costs up to 28 % more
without the index and up to 1.6 times as much with it.

- **Row-level security.** Under the framework's forced policy the index is not used: 26 ms for a tenant of 10,000 rows. PostgreSQL
  evaluates only leakproof operators before the policy, and `~` and `<%` on `text` are none. A similar question over a tenant of about
  6,000 rows took 172 to 186 ms, the exact one 113 ms.
- **The scalar `SELECT`.** Without it the same search took 1,194 to 1,774 ms instead of 106 to 199 ms.
- **The lock.** Adding the column rewrote 100,000 rows of 650 characters in 5.2 s under `ACCESS EXCLUSIVE`.
- **The index** makes `CopyInAsync` of the 100,000 rows slower: 3.8 s instead of about 1.1 s in an earlier run.

2,754 random single typing errors (a letter left out, replaced or added, two swapped) in the words of the generated names, with the
corrected folding:

| Length of the word | Threshold 0.6 | Threshold 0.5 |
| --- | ---: | ---: |
| 4 to 6 | 8 % | 37 % |
| 7 to 9 | 30 % | 85 % |
| 10 and more | 79 % | 96 % |

All of 12 German plurals found their singular at 0.5, 11 of them at 0.6. Numbers show why the similar question is not the first:
`00042` has 10 exact hits among the 10,000 rows of user-1 and 1,999 similar ones.

### Full-text search on the same rows

`tsvector`, stored and generated, with a GIN index, 100,000 rows of about 650 characters.

| | Full-text search | The search column with `pg_trgm` |
| --- | ---: | ---: |
| A selective word, page / count | 3–6 / 3–5 | 5–17 |
| A common word, page / count | 7–57 / 8–37 | 12–78 |
| Adding the column | 14.6 s | 5.2 s |
| Index | 31 MB, built in 4.3 s | 58 MB |
| Under row-level security, tenant of 10,000 | 25–27 | 26 |

It is somewhat faster on long texts and does not find what people type; ADR-0319 lists the cases.

### Checks of the behavior

- **Every part of a word.** 123,003 pairs of a record and a part of 3, 6, 9 or 12 characters of one of its words, as written and with `ae`,
  `oe`, `ue`: none missed. The same for every part of 23 hard words with three or more letters or digits (`Büroeinrichtung`, `Søren`,
  `Łódź`, `Œuvre`, `ΟΔΟΣ`, `Жданов`), 843 pairs. `Djordjevic` does not find `Đorđević`, `Dordevic` does.
- **Odd input,** through the handler: a no-break space, NUL, `[x`, `\`, `*`, `%`, `a+b (c`, an emoji, a quote with a statement behind it. None
  failed.
- **The order of the streams.** A stream `Billing` whose step uses the function failed on an empty database with `42883` and the host
  did not start; with `DependsOn = ["Elarion.Search"]` it migrated. `RunsFirst` itself is not built.
- **PostgreSQL 17.12 and 18.7** answered 10,000 rows alike: totals, the mark for similar hits, the messages. Names sort differently, by the
  server's collation.
- **Dump and restore** ran without an error, and the restored table answered the same number of hits. `db snapshot` lists the column.
- **Roles.** The owner of the database, who is no superuser, created the function, the extension and the index.
- **Tenants.** One ticket in each of two tenants, the other tenant's shared with the caller: 2 hits without the tenant line, 1 with it. It
  ran with the same condition written by hand, not through the call.
- **Vector columns,** in a prototype of 2026-12-23 (PostgreSQL 17, pgvector 0.8.7, Npgsql 10.0.3): insert, upsert, update in part, copy and
  read worked with the resolver, as a native binary too; without it, reading failed. A source connected before `CREATE EXTENSION`
  failed until `ReloadTypesAsync()`.
- `ts_headline` returned `<img src=x onerror=alert(1)// Müller` with the tag intact.
- **Not run:** PostgreSQL 16; PgBouncer; the call as a native binary; the other search extensions, whose column in ADR-0319 is from their
  documentation; a host that also calls `UseVector()` of the `Pgvector` package; `matchedParts` in a browser (it ran in Node).

## The published page: `docs/capabilities/search.mdx`

After `pagination` in `docs/capabilities/meta.json`. Sections: what it finds; the column and the handler; permissions and tenants; paging
and order; a larger table and similar words; the search field; several kinds of record; texts and meaning; stored texts that are
outdated; when to use a search extension, with the table of ADR-0319; beyond the scale tier; SQLite. What it has to explain:

- **A field that may be null** makes the whole expression null, and the insert fails: `coalesce(email, '')`. `concat_ws` is not
  immutable and is refused.
- **The record.** `Client` does not map `search`. A record from the schema gets the property unless it says `Omit = ["search"]`.
- **`Search` has `[MaxLength(100)]`,** because each word adds a condition.
- **The words of a joined record** are not copied. The statement compares `i.search || c.search`. No index serves it; invoices found by
  number or client's name took 35 and 19 ms for page and count, for an owner of 10,000.
- **Stored texts that are outdated.** Another version of the C library or ICU and `pg_upgrade` can change the folding of a typed word and
  not the stored text, without an error. From PostgreSQL 17 on, `ALTER COLUMN search SET EXPRESSION AS (…)` computes the column and its
  index again; on 16 the column is dropped and added. A dump and restore computes everything.
- **What it does not find:** `C202600017` for `C-2026-00017`, because punctuation is read as a space; synonyms; `Meyer` for `Maier`. `mue` also
  finds "Kommunal". A word of one or two characters matches at the start of a word, in Chinese and Japanese too.
- **Locale and encoding.** `normalize` needs a UTF-8 database. In a database with the locale `C`, German folds correctly and Cyrillic text
  becomes empty.
- **Snapshot.** `db snapshot` does not describe the statement, so a test runs it.

Other edits: `pagination.mdx` drops `Search` from its two examples and links the page; `postgres-extensions.mdx` gets `pg_trgm` and
pgvector; `sql-mapping.mdx` the row for vectors, and `SqlArray.Of(embedding)` for one in an interpolated statement, since a bare
collection becomes an `IN` list; `migrations.mdx` the stream in its table; `resource-authorization.mdx`, `multi-tenancy.mdx`,
`time-series.mdx` and `ui-packages.mdx` one link each; `reference/packages.mdx`, `reference/diagnostics.mdx`, `CHANGELOG.md`,
`samples/Billing/README.md`, and one line in `.agents/skills/elarion/SKILL.md`.

`matchedParts`, for `@swimmesberger/elarion-ui-headless`:

```ts
/** The parts of a text that a search matched, folded as the server folds them. It answers pieces of the text, never markup. */
export function matchedParts(text: string, typed: string): { readonly text: string; readonly match: boolean }[] {
  // Each character of the text folded to letters and digits, with the index it came from.
  const letters: string[] = [], from: number[] = []
  let index = 0
  for (const char of text) {
    for (const c of fold(char)) { letters.push(c); from.push(index) }
    index += char.length
  }
  from.push(text.length)
  const folded = letters.join("")
  const marked = new Array<boolean>(text.length).fill(false)
  for (const word of fold(typed).split(" ")) {
    if (word === "") continue
    // As the server does: a word of one or two characters counts at the start of a word only, and an e after a, o, u is optional.
    const pattern = new RegExp((word.length < 3 ? "(?<![^ ])" : "") + word.replace(/([aou])e?/g, "$1e?"), "g")
    for (const match of folded.matchAll(pattern)) marked.fill(true, from[match.index]!, from[match.index + match[0].length]!)
  }
  const parts: { text: string; match: boolean }[] = []
  for (let i = 0; i < text.length; i++) {
    if (parts.length === 0 || parts.at(-1)!.match !== marked[i]) parts.push({ text: "", match: marked[i]! })
    parts.at(-1)!.text += text[i]
  }
  return parts
}

const alike: Record<string, string> = { ß: "ss", ø: "o", ł: "l", đ: "d", ð: "d", ı: "i", ς: "σ", æ: "ae", œ: "oe", þ: "th" }

/** As `elarion_search_text`: lower case, no accents, a space for whatever is no letter or digit. */
function fold(text: string): string {
  return text.normalize("NFD").replace(/[\u0300-\u036f]/g, "").toLowerCase()
    .replace(/[ßøłđðıςæœþ]/g, (c) => alike[c]!).replace(/[^\p{L}\p{N}]/gu, " ")
}
```

It marks `Müller` for `muller`, `mueller` and `müller`, and `<img src=x onerror=…>` stays text. An address typed in full is marked word by word.

## The Billing sample

- The registration, a migration with the column on `clients`, and a second one with `pg_trgm` and the index.
- `Modules/Clients/Handlers/SearchClients.cs`: `clients.search`, `[RequirePermission("clients", Verbs.List)]` because a hit shows nothing the
  list does not. Its rule is the account, `c.owner_id = {user.UserId}`; the page shows the resource filter in that place.
- In slice 3 `ListClients` loses `Search`, `Prefix` and the optional filter of its declared query. It stays the unpaged list that
  `ClientLink` reads its names from.
- `ClientBookingTargets.SearchAsync` uses the same statement with the limit it is given.
- `ClientField` searches `clients.search`; `ClientsTable` lists it with a search field over `useListSearch`, an `Input` and the marks. Both say
  "Nothing found for …, similar:" when `similar` is set. The delay and the late answer are what `useListSearch` does today.
- Regenerated: `rpc-schema.json`, the clients, `elarion-sql-schema.json`.

## Where it is tested

PostgreSQL in the containers the tests start today. Vectors use `timescale/timescaledb:latest-pg17`, which the EdgeTelemetry tests start and
which contains pgvector.

| Requirement | Test |
| --- | --- |
| FR-001 to FR-003, FR-006 to FR-008, SC-002 | `SqlSearchTests` in `Elarion.Tests`, one per scenario, with every part of a list of names and the odd input |
| FR-004, FR-010 | The same class: a hand-written `UPDATE`, `CopyInAsync`, the hits before and after the index |
| FR-005 | The same class: page and total with a share and with two tenants, exact and similar |
| FR-009, FR-016 | The same class, on a database without `pg_trgm`, and on one without the function |
| FR-011 | A table of texts and answers. A changed answer fails with the text that a new function is needed |
| FR-012, FR-013 | Migration tests: no registration, no object; a module stream named `A` that uses the function on an empty database |
| FR-014, FR-015, SC-004 | The same class: the scenarios of "A person mistypes", in a host that ran the migration itself |
| FR-017 | A SQLite session |
| FR-018, FR-019 | `list.test.ts` and a test of `matchedParts`: a name that is a tag, `ß`, an emoji. The words and answers of FR-011 are one shared file, so server and browser cannot part |
| FR-020 to FR-022 | Each generated statement and the copy, both types: values, NULL alone and among many, a value too large for `halfvec`; the existing array tests; a host's own builder; stores per tenant |
| FR-023 | Generator tests |
| FR-024 | A host that connected before the extension existed migrates and writes; the host that waited; `citext` and an enum type |
| FR-025 | `Elarion.AotHost`, one search and one vector row |
| FR-030 to FR-032, FR-035 | The statements of the page, with an embedding generator that answers fixed vectors, one that is down and one that is slow; a text that changes between two jobs |
| FR-034 | Slice 6: the providers against a fake transport; a caller without the permission; one that fails |
| FR-036 | `SearchClientsTests` on `BillingHost`; it replaces the search tests of `ListClientsTests` |
| SC-001, SC-005 | Measured with the benchmarks, not repeated in CI |
| FR-026 to FR-029, FR-033, FR-037 | Review, and the website's link check |

## Slices

1. **The call** (FR-001 to FR-013, FR-017, FR-026 to FR-029 for this part, FR-037): `SearchPage<T>`, `SearchPageAsync`, the function, the stream
   and `RunsFirst`, `clients.search`, the page. `clients.list` keeps its `search`, because the form still sends it.
2. **Similar words** (FR-014 to FR-016): the option, the second migration of Billing, that part of the page.
3. **The interface** (FR-018, FR-019, FR-036): `matchedParts`, `similar`, the picker and the clients page. Now `clients.list` loses its `search`.
4. **Vector columns** (FR-020 to FR-025): the resolver, the reload of types, the diagnostic. It needs none of the others.
5. **Texts and meaning** (FR-030 to FR-033, FR-035): that part of the page and its tests. It needs slice 4.
6. **Several kinds** (FR-034): `invoices.search`, one provider each from Clients and Invoicing, a field in Billing's shell. It needs the payload
   of ADR-0317, point 10, and FR-028 of spec 0164 (`search(text, context)`).

Slices 1 to 5 wait for no other design.

## What it shares with other designs

- **Operator pages** (ADR-0317): the payload of a search provider is theirs. Today a provider gets a text and a signal and has no way to
  its module's client, which exists as a hook only. The generated `module-client.ts` should also export the function its hook calls,
  `clientsClient(transport)`.
- **The package map** (ADR-0305 to 0307): search is part of the SQL packages, with one more stream in `Elarion.Sql.PostgreSql`, registered by
  the host. The prototype used public API only.
- **The adapter of EF Core** (spec 0152, approved): the page shows the SQL session only.
- **Shared files**: `CHANGELOG.md`, `SKILL.md`, `GLOSSARY.md`, `samples/Billing`, `docs/capabilities/meta.json`, `BuildDataSource`.
