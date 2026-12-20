-- Receipts a client hands in, and what reading them found: NULL until the scan ran. The content is small (a photo or a
-- PDF of one page) and kept in the row; an application with large files keeps them in blob storage instead.
CREATE TABLE receipts
(
  id           uuid                     NOT NULL PRIMARY KEY,
  owner_id     text                     NOT NULL,
  client_id    uuid                     NOT NULL REFERENCES clients (id),
  file_name    text                     NOT NULL,
  content      bytea                    NOT NULL,
  uploaded_at  timestamp with time zone NOT NULL,
  scanned_at   timestamp with time zone NULL,
  merchant     text                     NULL,
  total_cents  bigint                   NULL
);

CREATE INDEX ix_receipts_client ON receipts (client_id);
