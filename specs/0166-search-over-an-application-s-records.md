---
type: Specification
title: "Spec 0166: Search over an application's records"
description: "SearchPageAsync on the SQL session finds records by parts of names, numbers and addresses while a person types, only among the rows that person may see, with the best hits first and with pages; similar words, marks in the interface, vector columns as float[], types that a migration creates, and a published recipe for search over prose and by meaning."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T18:20:00Z }
status: stable
---
# Spec 0166: Search over an application's records

## Intent

An application on Elarion has records that people look for: clients by name, invoices by number, tickets by a word in the title.
The published pages do not say how to build that search, and the Billing sample finds a client by the start of its name or number
only. After this change the SQL session has a call for it, `SearchPageAsync`, on the PostgreSQL the application already runs. A
person types a part of what they remember and finds the record, among the rows they may see and no others. The developer adds one
column in a migration and writes the statement with its permission rule; the framework reads what was typed. For long texts and
for search by meaning, `Elarion.Sql` learns to map vector columns, and the published page "Search" gives a statement to copy
([ADR-0319](../docs/decisions/0319-search-over-records-is-one-call-over-a-folded-text-column.md)).

## User scenarios

### A person finds a record by a part of what they remember (P1)

Given a client "Müller Straßenbau GmbH" with the number `C-2026-00017` and the address `hans.mueller@example.com`:

- When a person searches for `mueller`, `muller` or `MÜLLER`, then the client is found.
- When a person searches for `strassenb`, `bau` or `00017`, then the client is found, although each is only a part of a word.
- When a person searches for `example.com` or `hans.mueller@exa`, then the client is found.
- When a person searches for `gmbh muller`, then the client is found: every word is in the record, in any order.
- When a person searches for `muller tiefbau`, then the client is not found, because one word is missing.
- Given a client "Büroeinrichtung Huber", when a person searches for `Einrichtung`, then the client is found.
- Given clients "Søren Æther" and "Łódź Transport", when a person searches for `soren aether` or `lodz`, then each is found.

### A search shows only what the person may see (P1)

Given clients of two owners, of which one is shared with a third person:

- When a person searches for a word that clients of both owners contain, then the page and its total hold the person's own clients
  and those shared with them, and nothing says that there are more.
- When a caller owns nothing and nothing is shared with them, then the total is zero.
- Given records of two tenants, of which one of the other tenant is shared with the caller, when the caller searches, then the page
  and its total hold records of the current tenant only.

### A search finds what was last written (P1)

- When a client is renamed by the application, by a hand-written `UPDATE` or by a bulk copy, then the new name is found and the old
  one is not.

### Whatever a person types gets an answer (P1)

- When the text holds quotes, parentheses, operators, wildcards, an emoji or a NUL character, then the search answers and does not
  fail.
- When two words are separated by a tab or a no-break space, then they are two words.
- When the text is blank or holds no letter or digit, then the search answers every record the person may see, as the list does.
- When the text is longer than the operation allows, then the call is refused as a validation error that names the member.

### A developer adds a search (P1)

- Given a list of clients, when a developer registers the search, adds the column in a migration and writes one handler, then the
  clients can be searched, on a database without any extension.
- Given a module with a schema and migrations of its own, when its first migration adds a search column, then the host starts on an
  empty database.
- Given an application that does not register the search, when it migrates, then its database gets nothing new.
- When a release of the framework corrects how typed words are read, then stored rows are found as before, without a migration.
- Given a session on SQLite, when it is asked to search, then the call fails and says that search needs PostgreSQL.

### The best hits come first, in pages (P2)

- When a word stands in the number of one client and in the name of another, then the first comes before the second.
- When a search has more hits than a page holds, then the pages show every hit once, and each names the same total.
- When a person sorts by name instead, then the same hits come in that order.

### The table grows (P2)

- When a developer adds the index of the page in a later migration, then every search answers the same hits as before, and no code
  of the application changes.

### A person mistypes (P2)

Given a search with similar words turned on, the index of the page, and clients named "Hofmann Druckerei" and "Koch Bäckerei":

- When a person searches for `Hofman Druckrei` or `Bäckereien`, then the client is found, and the page says that its hits are only
  similar to what was typed.
- When any record matches exactly, then only exact matches are answered.
- When a person searches for a number that no record has, then nothing is found, however close another number is.
- When only a record the person may not see is similar, then nothing is found.
- When the application has just run the migration that adds the extension, then the same process answers as every later one.
- Given a database without the extension, when a person searches for anything, then the call fails and names the extension.

### The interface shows a search (P2)

- When a person types without a pause, then the server is asked once, after the pause, and an answer to an earlier text never
  replaces a later one.
- When hits are only similar, then the table and the field of a form both say so.
- When a hit is shown, then the parts that match what was typed are marked, `Müller` for `mueller` too, and a name such as
  `<img src=x onerror=…>` is shown as text.

### Store and read embeddings (P2)

Given a record with `[SqlColumn(TypeName = "vector")] public float[]? Embedding { get; init; }`:

- When a row is inserted, inserted with many others, upserted, updated, updated in part or copied in, then reading it answers the
  same numbers; in a `halfvec` column rounded to half precision.
- When the vector is NULL, then the property is `null`, and `null` is written as NULL.
- When a query orders by the distance to a `float[]` parameter, then the nearest rows come first.
- Given a `real[]` column and a `float[]` property without a type name, or a database without pgvector, then nothing has changed.
- When the attribute stands on a `string`, a `List<float>` or a `double[]`, then the build fails and names `float[]`.

### Use a type in the process that created it (P2)

- Given a database without pgvector and a migration that creates the extension and a table with a vector column, when the
  application starts, migrates and writes the first row, then the write succeeds without a restart.
- Given two nodes that start together, one of which waits while the other migrates, then both can write the row.
- Given a migration that creates another type a column names, such as `citext` or an enum type, then the same holds.

### Find a text by its words and by its meaning (P3)

A developer follows the recipe of the page for articles with a title and a body:

- When a person searches "something to keep food cold", then the articles near that meaning are found although no word matches.
- When an article is found by its words and by its meaning, then it comes before one that only one of the two finds at the same rank.
- When a caller may see some of the articles, then the hidden ones neither appear nor take the place of visible ones.
- When the service that computes embeddings does not answer in time, then the answer holds what the words find.
- When a text changes, then a job computes its embedding after the commit, and the change does not wait for it. When it changes again
  meanwhile, then the stored embedding is that of the last text.

### One field finds several kinds of record (P3)

Given a shell with one search field, and the modules Clients and Invoicing:

- When a person searches, then the hits of each module stand in a group of their own, and each hit leads to its record.
- When a person may not list invoices, then Invoicing is not asked and has no group.
- When one module fails to answer, then the groups of the others are shown.

## Requirements

The search:

- **FR-001**: `SearchPageAsync` MUST answer a page of the developer's statement, its total, and whether its hits are only similar.
- **FR-002**: A search MUST find a record that contains every typed word in the search column, each as a part of a word, in any order;
  a word of one or two letters or digits MUST match at the start of a word.
- **FR-003**: A search MUST ignore case and accents, MUST read punctuation as a space, MUST treat an umlaut as its base letter with or
  without a following `e`, and MUST treat `ß` as `ss`, `ø` as `o`, `ł` as `l`, `đ` and `ð` as `d`, `ı` as `i`, `ς` as `σ`, `æ` as `ae`, `œ` as `oe` and
  `þ` as `th`.
- **FR-004**: What a search compares MUST follow every write to the record, whichever way the row is written.
- **FR-005**: The page of hits and its total MUST obey the permission rule and the tenant that the statement names, for exact and for
  similar hits, and the developer MUST write them once.
- **FR-006**: A search MUST answer any text within the declared length, and the text MUST reach the database as a value.
- **FR-007**: A search without a letter or digit MUST answer what the statement answers without a search.
- **FR-008**: The statement MUST be able to order by where the first typed word stands, and a caller MUST be able to ask for another
  declared order.
- **FR-009**: The search MUST work without a PostgreSQL extension, except for similar words.
- **FR-010**: Adding the index MUST NOT change the code or the hits.
- **FR-011**: The function that folds a stored text MUST answer the same for the same text in every release of the framework.
- **FR-012**: The search MUST be an explicit registration of the host, and an application without it MUST get no new object in its
  database.
- **FR-013**: The function MUST exist before the first step of any module or of the application runs.
- **FR-014**: With similar words turned on, a search that matches no record exactly MUST answer the records whose words are similar. A
  word with a digit or of fewer than four letters MUST still match exactly.
- **FR-015**: Similar words MUST need no setting of the server, the database or the connection.
- **FR-016**: A search with similar words on a database without `pg_trgm` MUST fail whatever is typed, with a message that names
  the extension; a search on a database without the function MUST name the missing registration.
- **FR-017**: A search on another database than PostgreSQL MUST be refused by name.

The interface:

- **FR-018**: `@swimmesberger/elarion-ui-headless` MUST offer a function that answers which parts of a text a search matched, by the rules of
  FR-002 and FR-003, as text and never as markup.
- **FR-019**: The list state of that package MUST tell whether a page holds similar hits.

Vector columns and types:

- **FR-020**: A `float[]` or `float[]?` property with the type name `vector` or `halfvec` MUST be written and read by every generated
  statement of its record, the copy included, and by a hand-written statement without a cast. NULL MUST be `null` both ways.
- **FR-021**: Vector columns MUST work on every data source the framework builds, stores per tenant included, without another package or
  setting; a host with its own builder MUST be able to turn them on with one call, `EnableVectors()`.
- **FR-022**: A `float[]` without a type name, and a database without pgvector, MUST behave as before.
- **FR-023**: The build MUST report an error for the type names `vector` and `halfvec` on a property of another type, and a record from
  the schema MUST get a `float[]` property for such a column.
- **FR-024**: A type that a migration creates when a host starts MUST be usable on that host without a restart, also when the host waited
  while another one ran the step.
- **FR-025**: The search and vector columns MUST work in an application published with NativeAOT, without trim or AOT warnings.

The page and the sample:

- **FR-026**: The documentation MUST have a page "Search" under Capabilities that shows the migration, the handler, the index, similar
  words and the interface, for the SQL session only, as spec 0152 (FR-019) asks.
- **FR-027**: The page MUST show the line that names the tenant and MUST say that no diagnostic asks for it.
- **FR-028**: The page MUST name what the search does not find, the cost with and without the index, the lock of the migration, and what
  row-level security does to the index.
- **FR-029**: The page MUST say what makes stored search texts outdated (an upgrade of the server, of ICU or of the C library), that this
  raises no error, and MUST give the statements that compute the column and its index again.
- **FR-030**: The page MUST give a recipe for search by words over prose, by meaning, and by both in one statement that merges by rank and
  applies the caller's visibility inside each part, before its limit.
- **FR-031**: The recipe MUST compute embeddings in a durable job that holds no transaction while it waits, MUST store one only when the
  text is still the one it was computed from, and MUST answer from words when the query's embedding is late.
- **FR-032**: The recipe MUST start without an index on the vectors and say when to add one, MUST store which model computed an embedding,
  and MUST say that texts are sent to the service that computes them.
- **FR-033**: The page MUST say when a search extension is the better choice, with the requirements of each, how to judge a search with
  real queries, and what an application does beyond the scale tier.
- **FR-034**: The page MUST show how a module takes part in the shell's search: a module without the permission is not asked, and one that
  fails does not hide the others. It MUST say why a view over several modules is only for records without a permission rule.
- **FR-035**: Every statement of the page MUST run in a test of the repository.
- **FR-036**: The Billing sample MUST search its clients this way, in the clients page and in the invoice form's client field.
- **FR-037**: The agents' skill for building on Elarion SHOULD point to the page, so that an agent asked for a search does not start with
  full-text search or an engine.

## Success criteria

- **SC-001**: With 100,000 records of short fields and a permission rule, a page of hits with its total takes at most 100 ms (median)
  without the index, and at most 50 ms with it.
- **SC-002**: For every record and every part of three or more letters or digits of every word in it, typed with or without accents and
  in the German spelling with `e`, the search finds the record.
- **SC-003**: A developer adds a search to an existing list with one registration, one migration and one handler, and without a new
  dependency.
- **SC-004**: With similar words and the index, the plural of a German noun finds its singular, and at least nine of ten single typing
  errors in words of ten letters and more find the word, within 100 ms (median) over 100,000 records.
- **SC-005**: An application without vectors runs its statements as fast as before.

## Out of scope

- An abstraction over search engines, an attribute that makes a record searchable, a query builder, an index outside the database.
- A call for the merged search, and computing embeddings: the application brings its own service or model.
- Synonyms, names that only sound alike, irregular forms of a word, suggestions of other words.
- Another folding than the framework's, and another threshold for similar words.
- A search extension with an image of its own. The page compares them and says when to look at one.
- Sparse and bit vectors as mapped columns, and `ReadOnlyMemory<float>` or `List<float>` as the property.
- Search in files and blobs, splitting long documents, counting hits by category.
- Search on Entity Framework Core and on SQLite.
- A finished search dialog for the shell in the UI packages. The payload of a search provider changes with spec 0164 (FR-028).

## Decisions

- [ADR-0319](../docs/decisions/0319-search-over-records-is-one-call-over-a-folded-text-column.md): one call and no abstraction,
  a text column and not full-text search, a function that never changes, vectors as `float[]`, and what was rejected.
- [ADR-0056](../docs/decisions/0056-postgres-extensions-posture.md): packages work without extensions.
- [ADR-0226](../docs/decisions/0226-postgresql-first-sqlite-second.md): PostgreSQL first.
