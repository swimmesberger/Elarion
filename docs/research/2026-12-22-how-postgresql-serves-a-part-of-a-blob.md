---
type: Research note
title: "How PostgreSQL stores a blob and serves a part of it"
description: "What happens inside PostgreSQL between a byte range of a blob and the pages it reads: content rows, TOAST pointers, chunks of 1,996 bytes, four to a page, and the slice fetch behind substring; with a diagram, page counts on the store's own tables, and which of these details could make the blob store faster later."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-22T09:13:00Z }
status: draft
stale_after: 2027-12-31
sources:
  - https://www.postgresql.org/docs/18/storage-toast.html
  - https://www.postgresql.org/docs/18/limits.html
  - https://www.postgresql.org/docs/18/release-18.html
  - https://www.postgresql.org/docs/18/sql-createtable.html
  - https://github.com/postgres/postgres/blob/7f00ee890f5d87c1d3c2b96891b863a8fa06c2a6/src/backend/access/heap/heaptoast.c#L639-L804
  - https://github.com/postgres/postgres/blob/7f00ee890f5d87c1d3c2b96891b863a8fa06c2a6/src/backend/access/common/detoast.c#L214-L340
  - https://github.com/postgres/postgres/blob/7f00ee890f5d87c1d3c2b96891b863a8fa06c2a6/src/include/access/heaptoast.h#L71-L89
  - https://github.com/postgres/postgres/blob/7f00ee890f5d87c1d3c2b96891b863a8fa06c2a6/src/include/varatt.h#L18-L39
---
# How PostgreSQL stores a blob and serves a part of it

The PostgreSQL blob store keeps content in rows of at most 1 MiB
([ADR-0254](../decisions/0254-postgresql-blob-content-is-stored-in-rows-of-a-fixed-size.md)) and reads any part of it
([ADR-0257](../decisions/0257-a-blob-is-read-by-range-and-a-streamed-file-opens-the-part-it-answers.md)). This note
follows one such read down to the pages, so that a reader can tell what a range costs and why. The last section lists
what the details could be used for later. Who else stores files this way is in
[Large files in PostgreSQL rows](2026-12-21-large-files-in-postgresql-rows.md).

Numbers marked *measured* come from the store's own tables on PostgreSQL 18.7 with 8 kB pages and rows of 1 MiB. They
count pages, not time, so they do not depend on the machine.

## The path of one read

An application asks for 4,096 bytes of `example.pdf` from byte 1,024 on. The file has 3 MiB.

```mermaid
flowchart TB
    ask["Read example.pdf<br/>offset 1024, length 4096"]

    subgraph one["1. stored_blobs: one row per blob"]
        meta["id, size 3 MiB, SHA-256"]
    end

    subgraph two["2. blob_contents: one small row per 1 MiB"]
        r0["byte_offset 0<br/>pointer to value A"]
        r1["byte_offset 1048576<br/>pointer to value B"]
        r2["byte_offset 2097152<br/>pointer to value C"]
    end

    subgraph three["3. TOAST index on (chunk_id, chunk_seq)"]
        idx["value A, chunks 0 to 2"]
    end

    subgraph four["4. TOAST table: value A is 526 chunks on 132 pages"]
        subgraph p0["page 0 (8 kB)"]
            c0["chunk 0<br/>bytes 0-1995"]
            c1["chunk 1<br/>1996-3991"]
            c2["chunk 2<br/>3992-5987"]
            c3["chunk 3<br/>5988-7983"]
        end
        p1["pages 1 to 131<br/>chunks 4 to 525"]
    end

    out["substring cuts the edges:<br/>4096 bytes on the wire"]

    ask --> meta
    meta -->|"greatest byte_offset up to 1024"| r0
    r0 -->|"1024 / 1996 = 0<br/>5119 / 1996 = 2"| idx
    idx --> c0 & c1 & c2
    c0 & c1 & c2 --> out

    classDef read fill:#1f6feb,stroke:#1f6feb,color:#ffffff
    classDef skipped fill:#eaeef2,stroke:#8c959f,color:#57606a
    class meta,r0,idx,c0,c1,c2,out read
    class r1,r2,c3,p1 skipped
```

Blue is read, grey is not. Chunk 3 lies on the page that is read, but nothing copies it.

1. **The blob.** The primary key of `stored_blobs` gives the size and the hash. The size cuts the range at the end of the
   file. The content statement compares both again, so it never serves bytes of another version.
2. **The content row.** The index on `(blob_id, byte_offset)` finds the row that holds the first byte: the greatest offset
   not above it. The content is not in that row. The row has about 100 bytes, and 18 of them are a **TOAST pointer**: the
   length of the value and the number it has in the TOAST table ([below](#what-the-toast-pointer-holds)). PostgreSQL
   moves a value out of the row when the row would pass about 2 kB.
3. **The chunks.** The value lies in the [TOAST table](#what-the-toast-table-is), cut into chunks of 1,996 bytes. The size
   is chosen so that four of them fill a page. An index finds a chunk by the number of its value and its position in it.
4. **The slice.** `substring(content FROM 1025 FOR 4096)` does not load the value. For a value stored without
   compression, PostgreSQL divides the first and the last position by 1,996 and scans the index for just those chunks
   ([`heap_fetch_toast_slice`](https://github.com/postgres/postgres/blob/7f00ee890f5d87c1d3c2b96891b863a8fa06c2a6/src/backend/access/heap/heaptoast.c#L639-L804)).
   It copies the wanted bytes of each into the result, and only the result goes to the client.

So a range costs a few index pages, one page for the row, and one page per 7,984 bytes of content.

## What the TOAST table is

A PostgreSQL page has 8 kB, and a row must fit on one page. TOAST ("The Oversized-Attribute Storage Technique") is how a
value can be larger than that anyway: PostgreSQL moves it to a second table and leaves a pointer
([manual](https://www.postgresql.org/docs/18/storage-toast.html)). Nobody creates this table or writes to it. It comes
with every table that has a column whose values can get large, and one TOAST table serves all such columns.

**When a value moves.** When a row would pass about 2 kB, PostgreSQL makes it smaller, by compressing its large values,
by moving them out, or both. The storage setting of the column says what is allowed. `EXTENDED`, the default for `bytea`,
allows both. `EXTERNAL`, the setting of `blob_contents.content`, only moves. A last piece of a file that fits below the
limit stays in its row and never sees the TOAST table.

**What it holds.** One row per chunk:

| Column | Holds |
|---|---|
| `chunk_id` | the number of the value, the same in all its chunks; the pointer names it |
| `chunk_seq` | the position of the chunk in its value: 0, 1, 2 and so on |
| `chunk_data` | the bytes, 1,996 in every chunk but the last |

A unique index on `(chunk_id, chunk_seq)` finds one chunk as well as a run of them. The table knows no blob, no file name
and no offset in the file. It only knows "chunk 2 of value 20767".

**How it behaves.** Like any other table. Its chunks are written in the transaction that writes the row, they are in the
log and on the replicas, and its pages go through `shared_buffers`. Reading a page keeps the page in memory, not the
chunk and not the value that was put together from it. Deleting a content row marks its chunks as dead, and vacuum frees
their space later: a deleted blob of 64 MiB left 33,624 dead chunks (*measured*).

### Our pieces and PostgreSQL's chunks

A file is cut twice, by two programs that know nothing of each other:

```mermaid
flowchart LR
    file["example.pdf<br/>3 MiB"]
    file -->|"the blob store cuts"| rows["3 content rows<br/>1 MiB each"]
    rows -->|"PostgreSQL cuts"| chunks["3 x 526 = 1,578 chunks<br/>up to 1,996 bytes each"]
    chunks -->|"four to a page"| pages["about 395 pages<br/>8 kB each"]
```

| | Content row | TOAST chunk |
|---|---|---|
| Cut by | the blob store, while it saves | PostgreSQL, inside the `INSERT` of the row |
| Size | up to 1 MiB, the option `ContentRowSize` | up to 1,996 bytes, fixed when the server is built |
| Found by | `(blob_id, byte_offset)`: a place in the file | `(chunk_id, chunk_seq)`: a place in one value |
| Exists because | a value is limited to 1 GB, and the server holds all of it in memory to write it | a row must fit on a page |
| One `INSERT` writes | 1 | 526 for a full row |
| Seen in the store's SQL | yes | no: `substring` hides them |

A place in the file is translated twice. Byte 1,500,000 of the file is in the content row at offset 1,048,576, at place
451,424 of its value. That is chunk 226 of the value (451,424 / 1,996), and 328 bytes into it.

**Why not only one of the two?** Without our rows, a file would be one value: at most 1 GB, loaded whole to write it, and
written again for every append. Without TOAST, we would store pieces of 2 to 8 kB in the rows ourselves. That is the TOAST
table built by hand: 130,000 rows or more per GiB for the store to write and send, a blob id in each index entry, and an
`UPDATE` that hands an upload to its blob would write all the content again, because the content would be in the row.

## What the TOAST pointer holds

When PostgreSQL moves a value out of a row, it leaves 18 bytes in its place, in the row of `blob_contents` itself
([`varatt_external`](https://github.com/postgres/postgres/blob/7f00ee890f5d87c1d3c2b96891b863a8fa06c2a6/src/include/varatt.h#L18-L39)):

| Field | Size | Holds | For a row of 1 MiB |
|---|---|---|---|
| header | 2 bytes | the mark that this is a pointer and not the value | |
| `va_rawsize` | 4 bytes | the size of the original value, with 4 bytes for its length header | 1,048,580 |
| `va_extinfo` | 4 bytes | the size as stored in the TOAST table, and the compression method | 1,048,576 |
| `va_valueid` | 4 bytes | the number of the value: the `chunk_id` of its chunks | for example 20767 |
| `va_toastrelid` | 4 bytes | the TOAST table it is in | |

Two functions answer from these fields alone:

- `octet_length(content)` is `va_rawsize` without the 4 bytes: the size of the content.
- `pg_column_size(content)` is the size in `va_extinfo`: what the value takes in storage, not counting what chunks and
  pages add.

The page with the row is read anyway, so asking for the sizes reads nothing more. The store uses that to notice a
compressed value before it cuts one: `pg_column_size(content) < octet_length(content)`. PostgreSQL decides it by the same
comparison ([`VARATT_EXTERNAL_IS_COMPRESSED`](https://github.com/postgres/postgres/blob/7f00ee890f5d87c1d3c2b96891b863a8fa06c2a6/src/include/varatt.h#L348-L357)).

- A value small enough to stay in its row has no pointer. A header of 1 or 4 bytes before its bytes holds the length.
- `length` on `text` is not free. It counts characters, and in UTF-8 PostgreSQL has to read the whole text for that.
- The pointer knows its own row only. The size of the whole file is `stored_blobs.size`.

## What it costs

*Measured*, pages of the TOAST table and content bytes sent. "Before" sent the whole rows that hold the range, as the
store did until it cut them in the server:

| Part | Pages before | Bytes before | Pages now | Bytes now |
|---|---|---|---|---|
| 4 KiB at offset 1,024 | 132 | 1 MiB | 1 | 4 KiB |
| 4 KiB in the middle of a row | 132 | 1 MiB | 2 | 4 KiB |
| 4 KiB across two rows | 264 | 2 MiB | 2 | 4 KiB |
| 64 KiB in the middle of a row | 132 | 1 MiB | 9 | 64 KiB |
| 1 MiB, exactly one row | 132 | 1 MiB | 132 | 1 MiB |
| 4 KiB in a row of 8 MiB | 132 | 1 MiB | 2 | 4 KiB |

Storage follows from the same layout. A row of 1 MiB takes 526 chunks on 132 pages. For 128 of them the TOAST table was
2.7 % larger than the content, and its index added 1.1 % (*measured*).

## Why the details matter

- **No compression is what makes a slice cheap.** In a compressed value a position in the content says nothing about a
  position in storage. PostgreSQL decompresses from the start up to the end of the range
  ([`detoast_attr_slice`](https://github.com/postgres/postgres/blob/7f00ee890f5d87c1d3c2b96891b863a8fa06c2a6/src/backend/access/common/detoast.c#L214-L340)).
  The column is therefore `STORAGE EXTERNAL`, and the manual names the faster `substring` as the reason to use it
  ([TOAST](https://www.postgresql.org/docs/18/storage-toast.html)).
- **The setting does not change a value that is already compressed.** Copying such a value into an `EXTERNAL` column with
  `INSERT ... SELECT` leaves it compressed (*measured*). Content the store saves comes from the client and is never
  compressed; content from before ADR-0254 can be.
- **Asking for the length is free.** `octet_length` and `pg_column_size` read the [pointer](#what-the-toast-pointer-holds)
  and no chunk (*measured*). The store's statement lays out its pieces with them before it touches content.
- **Moving a row is free, copying is not.** An `UPDATE` that leaves the value alone keeps the pointer. For 64 rows of 1 MiB
  it wrote 52 kB to the log (*measured*). Completing an upload and replacing a blob rely on this.
- **Bytes and text differ.** `substring` on `text` counts characters. In UTF-8 it cannot calculate where one starts, so
  this works for `bytea` only.

## What this could be used for later

Ideas, none of them built. "Shown" means the effect was measured here, not that the gain for an application was.

| Idea | What it rests on | State |
|---|---|---|
| **Read the metadata and the first piece in one round trip.** | After the cut, a small read is mostly waiting: one round trip for the metadata, one for the content, and over HTTP a second metadata read. | Not measured. The most promising one for small ranges over a network. |
| **Vacuum the TOAST table sooner.** Set `toast.autovacuum_vacuum_scale_factor` in the migration. | A deleted blob leaves its chunks until vacuum. By default that waits for a fifth of the table, on PostgreSQL 18 for at most 100 million chunks, about 186 GiB of content. | Shown that the space stays until vacuum. What a lower factor costs under load is open. |
| **Larger rows for stores of very large files.** | A small read now costs the same from a row of 8 MiB as from one of 1 MiB (table above), so the row size no longer decides it. Fewer rows mean fewer round trips in a transaction, for more memory per read. | Shown for the pages. `ContentRowSize` already allows it. |
| **Read a large cold range on several connections.** | PostgreSQL fetches chunks through an index, one page at a time: 1 MiB that is not in memory was 132 reads of 8 kB. The asynchronous I/O of PostgreSQL 18 is described for sequential scans, bitmap scans and vacuum ([release notes](https://www.postgresql.org/docs/18/release-18.html)). | Shown for the reads. Matters where storage has high latency; the operating system's read-ahead hides it on a local disk. |
| **Keep downloads out of the database's memory.** Let a proxy or a CDN cache by entity tag. | Content passes through `shared_buffers` like any other page: one read of a 64 MiB blob left 66 MB there, which can push out the pages of other tables. | Shown for the size. A `304` answer already reads no content. |
| **Store old compressed values again.** `UPDATE blob_contents SET content = content || ''::bytea` for those rows. | The `||` makes a new, plain value, which the column then stores uncompressed. | Shown that the value is uncompressed afterwards. It writes the content again and locks the rows, so it is a maintenance step, not a migration. |
| **Share content between blobs**, for copies inside the store. | A value belongs to one row, so a second blob needs a second copy today. Rows that point to shared content would avoid it. | Design only. It needs reference counts or a collector, which ADR-0254 avoided. |

Two that are **not** worth it:

- **Aligning ranges to chunks or pages.** An unaligned range reads at most one more page at each end.
- **Another chunk size.** It is a constant of the server build, and changing it needs a new database cluster
  ([`heaptoast.h`](https://github.com/postgres/postgres/blob/7f00ee890f5d87c1d3c2b96891b863a8fa06c2a6/src/include/access/heaptoast.h#L71-L89)).

One limit to know: a table holds at most 32 TB ([limits](https://www.postgresql.org/docs/18/limits.html)), and that
includes the TOAST table. With the overhead above that is about 31 TB of content before `blob_contents` would have to be
partitioned.

## See it yourself

The chunks of the first row of a blob (`pg_column_toast_chunk_id` needs PostgreSQL 17):

```sql
SELECT reltoastrelid::regclass FROM pg_class WHERE relname = 'blob_contents';   -- for example pg_toast.pg_toast_16417

SELECT chunk_seq, ctid, length(chunk_data)
FROM pg_toast.pg_toast_16417
WHERE chunk_id = (SELECT pg_column_toast_chunk_id(content) FROM blob_contents
                  WHERE blob_id = '...' AND byte_offset = 0)
ORDER BY chunk_seq LIMIT 8;
```

`ctid` is the page and the place on it. The pages a read touches:

```sql
EXPLAIN (ANALYZE, BUFFERS)
SELECT substring(content FROM 1025 FOR 4096) FROM blob_contents WHERE blob_id = '...' AND byte_offset = 0;
```

The bytes the store receives and the times are in the benchmark of the repository:
`dotnet run --project tests/Elarion.Benchmarks -c Release -- blob-store "<connection string>" --part range`.

## Not checked

- PostgreSQL built with another page size, and versions other than 18.7 for the page counts. The tests of the store run
  on 17 and check the bytes received.
- Real storage with cold caches. Reads were counted, not timed.
- Vacuum of the TOAST table under a steady load of saves and deletes.
