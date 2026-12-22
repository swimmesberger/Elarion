---
type: Research note
title: "Large files in PostgreSQL rows: how the server handles them, and who else stores them that way"
description: "What PostgreSQL's manual says about large values (the 1 GB field limit, TOAST, STORAGE EXTERNAL, UPDATE of a row whose large value does not change, replication), and how PostgreSQL's large objects, JuiceFS, Apache Jackrabbit Oak and MongoDB GridFS cut content into pieces, compared with the content rows of ADR-0254."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-21T22:10:00Z }
status: draft
stale_after: 2027-12-31
sources:
  - https://www.postgresql.org/docs/18/limits.html
  - https://www.postgresql.org/docs/18/lo-intro.html
  - https://www.postgresql.org/docs/18/catalog-pg-largeobject.html
  - https://www.postgresql.org/docs/18/storage-toast.html
  - https://www.postgresql.org/docs/18/logical-replication-publication.html
  - https://www.postgresql.org/docs/18/logical-replication-restrictions.html
  - https://www.postgresql.org/message-id/08dacb6b-09ea-4c04-b3db-b308e8b208ab%40manitou-mail.org
  - https://juicefs.com/docs/community/reference/how_to_set_up_object_storage#postgresql
  - https://github.com/juicedata/juicefs/blob/4d73f9c3df40d4950fabff27e201156915e4ebf3/pkg/object/sql.go#L46-L108
  - https://github.com/juicedata/juicefs/blob/4d73f9c3df40d4950fabff27e201156915e4ebf3/cmd/format.go#L150-L151
  - https://jackrabbit.apache.org/oak/docs/plugins/blobstore.html
  - https://github.com/apache/jackrabbit-oak/blob/690dc3e74a4a69313704cbc41aa90b28dd67cde0/oak-store-document/src/main/java/org/apache/jackrabbit/oak/plugins/document/rdb/RDBBlobStoreDB.java#L118-L128
  - https://github.com/apache/jackrabbit-oak/blob/690dc3e74a4a69313704cbc41aa90b28dd67cde0/oak-blob/src/main/java/org/apache/jackrabbit/oak/spi/blob/AbstractBlobStore.java#L121
  - https://www.mongodb.com/docs/manual/core/gridfs/
---
# Large files in PostgreSQL rows: how the server handles them, and who else stores them that way

[ADR-0254](../decisions/0254-postgresql-blob-content-is-stored-in-rows-of-a-fixed-size.md) stores blob content in rows
of at most 1 MiB. That design came from measurements, which the ADR records. This note adds the sources: what
PostgreSQL's manual says about each mechanism the design relies on, and which other systems store content the same way.
The other systems were looked at after the design was built, to check it. The list is short and not a survey.

## What PostgreSQL does

- **One value holds at most 1 GB** ([limits](https://www.postgresql.org/docs/18/limits.html)). The manual says that most operations on a TOASTed value
  read or write it as a unit, and names large objects, up to 4 TB, as the way past the limit
  ([large objects](https://www.postgresql.org/docs/18/lo-intro.html)). Both points are about one value, so cutting content into rows avoids them too.
- **A large value is stored in pieces anyway.** TOAST divides it into chunks of about 2,000 bytes in a table of its own
  ([TOAST](https://www.postgresql.org/docs/18/storage-toast.html)). The table that holds the content rows therefore stays small.
- **`STORAGE EXTERNAL` stores a value out of line without compressing it**, and `substring` on such a column fetches only
  the parts it needs ([TOAST](https://www.postgresql.org/docs/18/storage-toast.html)). A compressed value cannot be read that way: it is compressed before it is divided, so
  reading a piece means decompressing what comes before it ([pgsql-general](https://www.postgresql.org/message-id/08dacb6b-09ea-4c04-b3db-b308e8b208ab%40manitou-mail.org)).
- **An `UPDATE` that leaves a TOASTed value alone keeps it as it is**, at no TOAST cost ([TOAST](https://www.postgresql.org/docs/18/storage-toast.html)). Handing a
  staged upload's rows to a blob, and moving the rows of a replaced blob into place, rely on this.
- **Logical replication needs a replica identity** for `UPDATE` and `DELETE`, by default the primary key
  ([publications](https://www.postgresql.org/docs/18/logical-replication-publication.html)). It does not carry large objects; the manual's only workaround is to store the data in
  normal tables ([restrictions](https://www.postgresql.org/docs/18/logical-replication-restrictions.html)).

## Who cuts content into pieces

| System | What one row or document holds | Piece size | Key of a piece |
|---|---|---|---|
| PostgreSQL large objects ([catalog](https://www.postgresql.org/docs/18/catalog-pg-largeobject.html)) | one page of an object, a `bytea` in `pg_largeobject` | 2 kB (`BLCKSZ/4`) | object id and page number |
| JuiceFS with PostgreSQL as data storage ([guide](https://juicefs.com/docs/community/reference/how_to_set_up_object_storage#postgresql), [source](https://github.com/juicedata/juicefs/blob/4d73f9c3df40d4950fabff27e201156915e4ebf3/pkg/object/sql.go#L46-L108)) | one block of a file, in `jfs_blob` | [4 MiB](https://github.com/juicedata/juicefs/blob/4d73f9c3df40d4950fabff27e201156915e4ebf3/cmd/format.go#L150-L151) by default | the block's object key |
| Apache Jackrabbit Oak with `RDBBlobStore` ([docs](https://jackrabbit.apache.org/oak/docs/plugins/blobstore.html), [source](https://github.com/apache/jackrabbit-oak/blob/690dc3e74a4a69313704cbc41aa90b28dd67cde0/oak-store-document/src/main/java/org/apache/jackrabbit/oak/plugins/document/rdb/RDBBlobStoreDB.java#L118-L128)) | one block of a binary, a `bytea` on PostgreSQL | [2 MiB](https://github.com/apache/jackrabbit-oak/blob/690dc3e74a4a69313704cbc41aa90b28dd67cde0/oak-blob/src/main/java/org/apache/jackrabbit/oak/spi/blob/AbstractBlobStore.java#L121) by default | the block's id |
| MongoDB GridFS ([manual](https://www.mongodb.com/docs/manual/core/gridfs/)) | one chunk of a file, a document | 255 KiB by default | file id and chunk number |

On pgsql-general, someone with many small blobs and some over 1 GB got the same advice: `bytea` in a table of blob id,
chunk number and chunk, cut by the application at a fixed size between about 128 kB and 32 MB
([message](https://www.postgresql.org/message-id/08dacb6b-09ea-4c04-b3db-b308e8b208ab%40manitou-mail.org)). The answer calls it less simple than one `bytea`, but free of the management difficulties of
large objects and of very large values.

## What this means for ADR-0254

- The layout is an established one, and the default of 1 MiB lies between the sizes the others chose.
- Keying a row by its **byte offset** instead of a piece number is the one part none of the systems above does. It is
  what lets appends of any size, and rows of an earlier row size, stand in one blob.
- Oak and JuiceFS give each piece a key of its own. A content row belongs to one blob or one upload and is deleted with
  it, so nothing has to collect unused pieces, and equal content is stored twice.
- JuiceFS reads a whole block to serve a range of it (`Get` in the source above). The PostgreSQL blob store cuts a long
  row in the server and sends only the piece.

## Not checked

- No other system was run or measured; the table rests on documentation and source code.
- Other products that keep files in PostgreSQL, and what their users report about vacuum, backup size and replication
  lag with a lot of content in the database.
