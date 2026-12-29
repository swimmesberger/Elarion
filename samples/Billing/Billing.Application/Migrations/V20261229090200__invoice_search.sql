-- The text the invoices are searched by: their number. An invoice's client belongs to another module, which searches it itself.
-- No index: the rule of the account narrows the rows first.
ALTER TABLE invoices ADD COLUMN search text NOT NULL
    GENERATED ALWAYS AS (elarion_search_text(number)) STORED;
