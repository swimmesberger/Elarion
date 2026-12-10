CREATE TABLE billing.invoices
(
  id        bigint PRIMARY KEY,
  person_id bigint NOT NULL REFERENCES contacts.people (id)
);
