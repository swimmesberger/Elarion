-- Similar words, for a name typed with an error, and the index that serves both kinds of search. pg_trgm is part of
-- PostgreSQL's own distribution.
CREATE EXTENSION IF NOT EXISTS pg_trgm;
CREATE INDEX ix_clients_search ON clients USING gin (search gin_trgm_ops);
