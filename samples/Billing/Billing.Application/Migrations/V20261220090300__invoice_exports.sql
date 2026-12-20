-- An export of a client's invoices of one year, and its CSV, a page per row. The page is the key, so a page written a
-- second time fails instead of doubling its lines: the export job writes each page and its cursor in one transaction.
CREATE TABLE invoice_exports
(
  id           uuid                     NOT NULL PRIMARY KEY,
  owner_id     text                     NOT NULL,
  client_id    uuid                     NOT NULL REFERENCES clients (id),
  year         integer                  NOT NULL,
  requested_at timestamp with time zone NOT NULL,
  completed_at timestamp with time zone NULL
);

CREATE TABLE invoice_export_pages
(
  export_id uuid    NOT NULL REFERENCES invoice_exports (id),
  page      integer NOT NULL CHECK (page > 0),
  lines     integer NOT NULL,
  csv       text    NOT NULL,
  PRIMARY KEY (export_id, page)
);
