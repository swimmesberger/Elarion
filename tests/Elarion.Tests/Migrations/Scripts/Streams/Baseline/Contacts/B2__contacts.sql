--
-- PostgreSQL database dump of the contacts schema, as pg_dump --schema-only --schema=contacts writes it
--

SET statement_timeout = 0;
SELECT pg_catalog.set_config('search_path', '', false);

CREATE SCHEMA contacts;

CREATE TABLE contacts.people (
    id bigint NOT NULL,
    name text NOT NULL,
    email text
);

ALTER TABLE ONLY contacts.people
    ADD CONSTRAINT people_pkey PRIMARY KEY (id);
