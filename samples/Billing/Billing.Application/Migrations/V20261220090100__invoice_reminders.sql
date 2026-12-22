-- The payment reminders sent for an overdue invoice, one row per reminder. The dunning workflow sends each reminder as a
-- job that runs at least once; the row is what tells a second run of the same reminder that the mail went out.
CREATE TABLE invoice_reminders
(
  invoice_id uuid                     NOT NULL REFERENCES invoices (id),
  number     integer                  NOT NULL CHECK (number > 0),
  sent_at    timestamp with time zone NOT NULL,
  PRIMARY KEY (invoice_id, number)
);
