-- The time the TimeTracking module booked against a client, fed by its integration event TimeBooked, and the invoice
-- that billed it: NULL until an invoice does. The entry's id is the key, so a redelivered event writes nothing twice,
-- before or after the time is billed. No foreign key to the module's tables: a module refers to another's data by id
-- only, and the module's schema is its own.
CREATE TABLE booked_time
(
  entry_id   bigint  NOT NULL PRIMARY KEY,
  client_id  uuid    NOT NULL REFERENCES clients (id),
  day        date    NOT NULL,
  minutes    integer NOT NULL CHECK (minutes > 0),
  invoice_id uuid    NULL REFERENCES invoices (id)
);

-- The unbilled time of a client: what the invoice sheet sums and the next invoice bills.
CREATE INDEX ix_booked_time_unbilled ON booked_time (client_id) WHERE invoice_id IS NULL;
