-- The text the clients are searched by: number, name and email address, folded by the function AddElarionPostgreSqlSearch()
-- creates. PostgreSQL computes it for every row, so no handler writes it.
ALTER TABLE clients ADD COLUMN search text NOT NULL
    GENERATED ALWAYS AS (elarion_search_text(number || ' ' || name || ' ' || email)) STORED;
