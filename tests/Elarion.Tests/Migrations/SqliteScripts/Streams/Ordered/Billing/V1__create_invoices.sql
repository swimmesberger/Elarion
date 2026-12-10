CREATE TABLE billing_invoices
(
  id        INTEGER PRIMARY KEY,
  person_id INTEGER NOT NULL REFERENCES contacts_people (id)
);
