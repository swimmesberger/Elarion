-- One account cannot have two clients with the same email, whoever writes concurrently. CreateClient's insert maps a
-- violation to the declared error ClientEmailTaken through [SqlUnique] on Client, so no handler checks first.
CREATE UNIQUE INDEX ux_clients_owner_email ON clients (owner_id, email);
