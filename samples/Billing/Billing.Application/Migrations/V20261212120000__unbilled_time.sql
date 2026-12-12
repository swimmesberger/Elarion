-- The time the TimeTracking module booked against a client and Invoicing has not billed yet, fed by its integration
-- event TimeBooked. The entry's id is the key, so a redelivered event writes nothing twice. No foreign key to the
-- module's tables: a module refers to another's data by id only, and the module's schema is its own.
CREATE TABLE unbilled_time
(
  entry_id  bigint  NOT NULL PRIMARY KEY,
  client_id uuid    NOT NULL REFERENCES clients (id),
  day       date    NOT NULL,
  minutes   integer NOT NULL CHECK (minutes > 0)
);

CREATE INDEX ix_unbilled_time_client ON unbilled_time (client_id);
