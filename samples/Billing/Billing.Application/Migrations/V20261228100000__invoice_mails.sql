-- The mail an invoice went out with. The mailer keeps the mail and what became of it, so the application keeps its id alone,
-- and no list of its own of the reminders it sent: a reminder has a once-key.
ALTER TABLE invoices ADD COLUMN mail_id uuid;

DROP TABLE invoice_reminders;
