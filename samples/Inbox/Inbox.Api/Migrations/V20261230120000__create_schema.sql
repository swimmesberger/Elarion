CREATE TABLE mails (
    id uuid PRIMARY KEY,
    sender text NOT NULL,
    subject text NOT NULL,
    body text NOT NULL,
    received_at timestamptz NOT NULL
);

CREATE INDEX ix_mails_received_at ON mails (received_at DESC);

-- One answer per mail: an agent whose task is tried again writes the same draft and not a second one.
CREATE TABLE drafts (
    mail_id uuid PRIMARY KEY REFERENCES mails (id),
    body text NOT NULL,
    written_by text NOT NULL,
    written_at timestamptz NOT NULL,
    sent_at timestamptz
);
