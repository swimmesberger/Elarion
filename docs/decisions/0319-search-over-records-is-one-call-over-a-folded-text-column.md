---
type: Architecture Decision Record
title: "ADR-0319: Search over records is one call over a folded text column"
description: "Elarion.Sql gets SearchPageAsync: it finds records by parts of what a person typed, in the statement the developer writes with its permission rule, over a stored text column that a SQL function of the framework folds; pg_trgm adds an index and similar words. The SQL tier also maps pgvector columns to float[]. There is no abstraction over engines and no attribute, and search over prose and by meaning stays a published recipe."
status: stable
---
# ADR-0319: Search over records is one call over a folded text column

- Status: Accepted
- Date: 2026-12-28
- Related: [ADR-0056](0056-postgres-extensions-posture.md) (packages work without extensions),
  [ADR-0143](0143-module-migration-streams.md) and
  [ADR-0145](0145-framework-stores-are-written-once-against-the-sql-session.md) (the framework's migration streams),
  [ADR-0158](0158-a-page-of-a-hand-written-statement.md) (pages of the SQL session),
  [ADR-0287](0287-a-resource-filter-of-the-sql-tier-is-a-predicate.md) (the permission rule as a predicate),
  [ADR-0190](0190-the-sql-tier-scopes-rows-per-tenant.md) (tenants and row-level security),
  [ADR-0144](0144-mapped-types-are-generated-conversions.md) (mapped types),
  [ADR-0226](0226-postgresql-first-sqlite-second.md) (SQLite); ADR-0317, proposed beside this one, for the shell's search
  providers

## Context

Every business application has a search field, and the published documentation says nothing about one. A reader finds
`strpos(name, …) > 0` in an example about paging, and a search for the start of a name in the Billing sample.

What people type into such a field is a part of something they remember: `mueller` for Müller, `00017` for
`INV-2026-00017`, `korrektur` for a Rechnungskorrektur, `strassenb` while they are still typing. They look for a record, not
for a document about a subject.

The reflex on PostgreSQL is full-text search, `tsvector` with a GIN index. It was measured against a plain text column on
100,000 rows, with an owner, shares and tenants in the statement. The numbers are in the
[plan of spec 0166](../../specs/0166-search-over-an-application-s-records.plan.md). Speed did not decide it. What full-text
search finds did:

- `00017` and `2026-00017` do not find `INV-2026-00017`: the parser reads the parts as the negative numbers `-2026` and `-00017`.
- `mueller`, `example.com` and `hans.mueller@exa` do not find `hans.mueller@example.com`, which is one token.
- `korrektur` does not find `Rechnungskorrektur`. German compounds need a dictionary the server does not ship.
- Umlauts depend on the configuration and the server's version. With `german`, `Mueller` does not find `Müller` on PostgreSQL 17
  (`muell` and `mull`) and does on 18.7. With `simple`, `muller` does not find it either.
- `websearch_to_tsquery` takes any text and knows no prefixes. Appending `:*` to its result raises an error for an empty text
  and for some quoted ones. `to_tsquery` raises an error for `O'Brien (`.

## Decision

1. **`Elarion.Sql` gets one call, `SearchPageAsync`.** It takes what a person typed, the column to search, and the statement as a
   function of the search. The developer writes the statement, joins and permission rule included, and places two parts in it:
   `Matches`, the condition, and `Position`, the number to order by. The call answers a `SearchPage<T>`: a page, its total, and
   whether the hits are only similar.

   ```csharp
   return await db.SearchPageAsync<ClientHit>(query.Search, $"c.search", s => $"""
       SELECT c.id, c.number, c.name, c.email, {s.Position} AS position
       FROM clients c
       WHERE {ClientAccess.Allows(user, ResourceOperation.Read, "c")} AND {s.Matches}
       """, query, Sort, cancellationToken: ct);
   ```

   It is a concrete type for PostgreSQL. It lives in `Elarion.Sql` because the assemblies of modules reference that package and
   not the provider. No interface stands before it, and nothing else than PostgreSQL implements it.
2. **The search text is a stored generated column on the record's own table,** which a migration of the application adds over the
   framework's function `elarion_search_text(text)`: lower case, no accents, `ß` as `ss`, `ø` as `o`, `ł` as `l`, `æ` as `ae`, one
   space for whatever is no letter or digit. The database keeps it right for every writer, `COPY` and hand-written statements
   included. The application decides which fields it holds and in which order. A record does not map the column.
3. **The function never changes its meaning.** The stored texts depend on it, and a changed function leaves them as they were,
   without an error. A migration stream of the framework creates it, `Elarion.Search`, registered by
   `AddElarionPostgreSqlSearch()`. A test holds its answers for a table of inputs. Another folding would be another function that an
   application chooses in a migration. Everything else, the splitting of the text and the pattern of a word, is part of the
   statement and not of the database, so a release can correct it without touching a stored row. The stream runs before every
   other one: by today's order, dependencies and then names, a module `Billing` with a schema of its own creates its column before
   `Elarion.Search` has created the function, and the host does not start. `MigrationStream` gets `RunsFirst` for it.
4. **Each typed word is one regular expression, and every word must match.** The pattern is the folded word with an optional `e`
   after each `a`, `o` and `u`, so that `ü`, `ue` and `u` find each other. Folding leaves only letters, digits and spaces, so nothing
   a person types acts as an operator. A word of one or two characters matches at the start of a word. The `e` is optional in the
   pattern and not removed from the stored text: removing it there also took the first letter from the second part of a compound,
   and `Einrichtung` did not find "Büroeinrichtung". The call puts each word into a scalar `SELECT`, which PostgreSQL evaluates
   once; without it the function runs for every row, 1.2 to 1.8 s instead of 0.1 to 0.2 s.
5. **No index at first, `pg_trgm` later.** 100,000 short records are read within 0.1 s. When a table outgrows that, a migration of
   the application adds `pg_trgm` and a GIN index, and no code changes. `pg_trgm` is to search what TimescaleDB is to time series,
   with less to do: it comes with every PostgreSQL image, and the owner of the database may create it.
6. **`SimilarWords` forgives typing errors and other forms of a word.** It is an option of the call, because it needs the
   extension and is slow without the index. When nothing matches, the call asks once more with `<%`, for words of four letters and
   more without a digit. It is the same statement, so the permission rule is written once and holds for both questions. It is a
   second question and not a looser first one, because similar numbers are other records: `00042` went from 10 hits to 1,999. The
   threshold, 0.5, is set by the statement for its transaction. A database without the extension fails on the first search and not
   on the first typing error, with a message that names it.
7. **No language and no setting.** Without stemming there is no language to choose, per application, tenant or row.
8. **Order by `Position`, page by offset.** It is where the first word stands in the text, so a hit in the first field comes
   before one in the second; for similar hits it is the distance. It is an ordinary column of the hit and a key of the sort map.
9. **The permission rule and the tenant are in the developer's statement.** The page and its total are two statements in one round
   trip that share this text, so no count tells of a hidden row. A record with `[SqlTenantScoped]` needs its own line,
   `c.tenant_id = {db.TenantId<Guid>()}`: a share reaches across tenants, and no diagnostic asks for the line, because `ELSQL068` reads
   fixed text only. Under forced row-level security PostgreSQL does not use the index, because these operators on text are not
   leakproof; it reads the tenant's rows instead.
10. **Several kinds of record are several searches.** Each module answers for its own records under its own permission and rule, and
    contributes a provider to `shellSearchProviders`; the shell asks them side by side. A read surface carries no permission rule,
    so a view over several modules is only for data that everybody who may search may see.
11. **Hits are marked in the browser, as text.** `matchedParts(text, typed)` in `@swimmesberger/elarion-ui-headless` folds as the
    server does and answers parts of the text, never markup. `useList` reads `similar` from the page.
12. **A vector column is a `float[]`.** `[SqlColumn(TypeName = "vector")]` or `"halfvec"` on a `float[]` property maps a column of
    pgvector in every statement of the SQL tier; another property type is a build error. The framework reads and writes the two
    types itself, with a type resolver that every data source it builds carries. The application adds no package and no setting,
    and a database without pgvector never meets it.
13. **A host knows the types its migrations create.** After the migrations at start the data source reloads the types of the
    database. Without it, a data source that connected before `CREATE EXTENSION` cannot write a vector until the next start.
    `citext` and enum types have the same gap today.
14. **Search over prose and by meaning is a published recipe,** on the same page: full-text search, embeddings in a vector column,
    and both merged by rank in one statement. What is a good hit there differs per application: the language, the weights, the
    model, what is merged. A person who looks for a record has no such choice to make, which is why that part is a call. An
    application whose search is mainly over prose looks at a search extension in the same PostgreSQL before it looks at a
    second system. Beyond the scale tier (ADR-0025) it takes a search engine and feeds it from a journal or integration
    events.

The closest existing blocks are `QueryOffsetPageAsync`, which the call uses and which knows neither words nor a second question, and
`[ResourceFilter]`, which says who may see a row and not what a person looks for.

### The extensions compared

Read in the documentation of each project on 2026-12-28; only `pg_trgm` was run.

| Extension | What it adds | What it asks for |
| --- | --- | --- |
| `pg_trgm` | An index for parts of words, typing errors, other forms of a word | Nothing: part of PostgreSQL, trusted, offered by Amazon RDS, Azure, Cloud SQL and Supabase |
| `pg_search` (ParadeDB) | Its own index with n-grams, accents, German stemming, typing errors and rank by BM25 | AGPL-3.0. In the free edition the index exists on the primary only; failover and replicas need the commercial one. In none of the four lists of extensions, and retired from Neon in September 2026 |
| PGroonga | Parts of words and accents in any language, over the column itself | Its index lives outside PostgreSQL's crash recovery: safety after a crash is an experimental mode with a preloaded library, otherwise the index may have to be built again. Parts of Latin words need another tokenizer than the default. Of the four, Supabase only |
| `pg_textsearch` (TigerData, the makers of TimescaleDB) | Rank by BM25 for full-text search | A preloaded library and PostgreSQL 17 or later. It reads text with PostgreSQL's own configurations, so it finds the same words as `tsvector` and misses the same ones. Of the four, Cloud SQL only |

SQLite is refused by name: it has neither the function nor `normalize`, and `LIKE` over raw columns is something else.

## Consequences

**Positive**

- A module adds a search with one line in a migration and one call. The parts that are easy to get wrong (splitting, folding,
  wildcards, the scalar `SELECT`, the second question, its mark) are the framework's, and a correction reaches every application.
- One statement, one table and one rule for both questions: no second place that could show a hidden row.
- Without the extension the call works, only without similar words (ADR-0056).
- A record with an embedding is written, copied and read like any other, in native binaries too.

**Negative**

- The framework decides which letters are alike for every application, and cannot change it for stored texts. An application with
  other needs writes its own function and statement; the call does not take one.
- An upgrade of the server, of ICU or of the C library can change what `lower` and `[[:alnum:]]` answer, and the stored texts stay as
  they were. The page gives the statements that compute the column and its index again.
- An optional `e` lets `mue` find "Kommunal", and `Bauer` find "Baur". A person sees a few more hits, and never one fewer.
- Most single errors in words of four to six letters are still missed, and `Maier` does not find `Meyer`.
- The migration that adds the column rewrites the table under an exclusive lock, 5 s for 100,000 rows of 650 characters.
- The statement is composed when it runs, so `db snapshot` does not describe it. A test has to run it.
- The framework owns a converter for a format that pgvector defines, on an interface that Npgsql marks as experimental
  (`NPG9001`). Every new major version of Npgsql has to be checked against it.
- An embedding of `Microsoft.Extensions.AI` is a `ReadOnlyMemory<float>`, so storing one costs a `ToArray()`.
- After a similar question inside an application's own transaction, `pg_trgm.word_similarity_threshold` is 0.5 until it ends.

## Rejected alternatives

- **A recipe to copy,** the first form of this record. It needed no package code and left every choice to the application. An
  independent review found mistakes in its lines, every application would have copied them, and a correction would have reached
  none. The maintainer decided for the building block on 2026-12-28.
- **An abstraction over search engines.** What engines have in common is less than what PostgreSQL offers, and the framework has one
  database (ADR-0226). It would also own a table of documents, away from the rows and from their permission rule.
- **An attribute on the record that generates the column and the statement.** The statement holds the joins, the rule and the
  tenant, so the attribute would become a second query language.
- **The pattern as a second function in the database.** Then a correction of it would need a migration and two versions side by side
  during a rolling deployment. In the statement it needs neither.
- **The version in the name of the function.** It suggests that a next one is planned and that the call would follow it by itself,
  which would silently stop finding rows whose column uses the old one.
- **The threshold as a setting of the connection or the database.** `ALTER DATABASE` does not reach the pool of the process that
  migrated, a connection option can be refused by a pooler, and either is one more thing to forget.
- **`SimilarWords` on whenever the extension is there.** The same code would answer differently on two databases, and be slow on a
  table without the index.
- **The search stream named so that it sorts first, or named in each module's `DependsOn`.** The first is an accident waiting for a
  module named `Accounts`; the second is one more line per module, and a missing one shows only when the host starts.
- **`Similar` as a column of each hit.** It needs no new type, and whoever forgets the column shows `Gruber` to a person who typed
  `Huber` as if it were an exact hit.
- **One `LIKE` per word,** with the umlauts folded in the stored text. It misses parts of compounds (point 4). Three more patterns
  for a word that starts with `e` mend that, need an array and a cast, and make `Engel` find "Angela".
- **`tsvector` with a GIN index for records.** See Context. Its index is not used under row-level security either, writing a row
  fails when its vector is longer than 1 MB, and a rank over an expression index instead of a stored vector took 321 ms against 20 ms.
- **`pg_search` or PGroonga.** Either would replace the function and the column, and `pg_search` ranks better. The price is a server
  image, a license or an edition for failover, or an index that a crash can break, for a search field over names and numbers.
- **Similarity as the first question,** for every word. It finds other numbers for a number and `Gruber` for `Huber`, and needs the
  index from the first row on.
- **A list of the words in use, to correct the typed text** (from an earlier, abandoned draft). It needs a scheduled job and a
  table per tenant, and its suggestions show words of rows the person may not see.
- **The merged search as a call too.** It would need an option for the language, the weights, the size of each part, the model and
  the time limit, and each wish for ranking would add one. The statement says all of it in twenty lines.
- **The `Pgvector` package for vector columns.** It is the common choice and covers sparse vectors too. It adds a package and a call
  to every application with vectors, puts a third party's type into records and handlers, and its last release (0.3.2, May 2025)
  is older than the last two major versions of Npgsql, whose same experimental interface it uses.
- **Vectors through casts only, or as text.** pgvector converts `real[]` on assignment, so an insert works today. Reading fails without
  a cast on every selected column, and text sends more bytes and needs a cast both ways.
- **`unaccent`.** It is not immutable, so a generated column refuses it, and a wrapper that claims it is hides that its rules can
  change.
- **A table of its own for the search,** shared by the modules or fed by a trigger. A second copy needs the permission rule, the
  tenant and the deletion of the first, and one module would write rows about another's records.
- **`ts_headline` for the marks.** It returns the text around its markers as it is stored: `<img src=x onerror=alert(1)// Müller` comes
  back with the tag intact.

## References

- [pgvector](https://github.com/pgvector/pgvector) and [pgvector-dotnet](https://github.com/pgvector/pgvector-dotnet), the package
  not taken
- [Hybrid search in Azure AI Search](https://learn.microsoft.com/en-us/azure/search/hybrid-search-ranking) and
  [Supabase](https://supabase.com/docs/guides/ai/hybrid-search): merging by rank
- [`pg_trgm`](https://www.postgresql.org/docs/current/pgtrgm.html), PostgreSQL documentation
- ParadeDB: [Community and Enterprise](https://www.paradedb.com/docs/operate/deploy/enterprise.md),
  [n-grams](https://www.paradedb.com/docs/reference/tokenizers/available-tokenizers/ngrams.md),
  [fuzzy search](https://www.paradedb.com/docs/reference/full-text/fuzzy.md);
  [Neon's comparison](https://neon.com/faqs/pg-search-vs-pg-textsearch-vs-lakebase-search-bm25), which names the retirement
- PGroonga: [crash safety](https://pgroonga.github.io/reference/crash-safe.html),
  [`LIKE`](https://pgroonga.github.io/reference/operators/like.html),
  [streaming replication](https://pgroonga.github.io/reference/streaming-replication.html)
- [`pg_textsearch`](https://github.com/timescale/pg_textsearch)
- Extensions offered by [Amazon RDS](https://docs.aws.amazon.com/AmazonRDS/latest/PostgreSQLReleaseNotes/postgresql-extensions.html),
  [Azure](https://learn.microsoft.com/en-us/azure/postgresql/extensions/concepts-extensions-versions),
  [Cloud SQL](https://cloud.google.com/sql/docs/postgres/extensions) and
  [Supabase](https://supabase.com/docs/guides/database/extensions)
