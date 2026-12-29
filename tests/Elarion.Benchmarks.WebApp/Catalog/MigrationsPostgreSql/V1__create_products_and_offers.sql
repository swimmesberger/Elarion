CREATE TABLE products (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    name text NOT NULL,
    price numeric NOT NULL,
    stock integer NOT NULL,
    created_at timestamptz NOT NULL,
    version integer NOT NULL
);

CREATE INDEX ix_products_name ON products (name, id);

CREATE TABLE offers (LIKE products INCLUDING ALL);
