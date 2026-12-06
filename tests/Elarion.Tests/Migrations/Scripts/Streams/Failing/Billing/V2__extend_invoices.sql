INSERT INTO billing.invoices (id, person_id)
VALUES (1, 1);
ALTER TABLE billing.missing
  ADD COLUMN total numeric;
