--
-- PostgreSQL database dump
--

\restrict t3fZX6ExeC6dx7EWrHcZwH2k7kjPcgFfs5eg2tUeAsHCnetEqjvYRr1Tra6VbNw

-- Dumped from database version 17.12
-- Dumped by pg_dump version 17.12

SET statement_timeout = 0;
SET lock_timeout = 0;
SET idle_in_transaction_session_timeout = 0;
SET transaction_timeout = 0;
SET client_encoding = 'UTF8';
SET standard_conforming_strings = on;
SELECT pg_catalog.set_config('search_path', '', false);
SET check_function_bodies = false;
SET xmloption = content;
SET client_min_messages = warning;
SET row_security = off;

--
-- Name: mig_app; Type: SCHEMA; Schema: -; Owner: -
--

CREATE SCHEMA mig_app;


--
-- Name: mig_check_total(); Type: FUNCTION; Schema: mig_app; Owner: -
--

CREATE FUNCTION mig_app.mig_check_total() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
  IF NEW.total < 0 THEN
    RAISE EXCEPTION 'negative total';
  END IF;
  RETURN NEW;
END
$$;


SET default_tablespace = '';

SET default_table_access_method = heap;

--
-- Name: mig_orders; Type: TABLE; Schema: mig_app; Owner: -
--

CREATE TABLE mig_app.mig_orders (
    id uuid NOT NULL,
    status text DEFAULT 'open'::text NOT NULL,
    total numeric(12,2) DEFAULT 0 NOT NULL
);


--
-- Name: mig_open_orders; Type: VIEW; Schema: mig_app; Owner: -
--

CREATE VIEW mig_app.mig_open_orders AS
 SELECT id,
    total
   FROM mig_app.mig_orders
  WHERE (status = 'open'::text);


--
-- Name: mig_orders mig_orders_pkey; Type: CONSTRAINT; Schema: mig_app; Owner: -
--

ALTER TABLE ONLY mig_app.mig_orders
    ADD CONSTRAINT mig_orders_pkey PRIMARY KEY (id);


--
-- Name: mig_orders_status_idx; Type: INDEX; Schema: mig_app; Owner: -
--

CREATE INDEX mig_orders_status_idx ON mig_app.mig_orders USING btree (status);


--
-- Name: mig_orders mig_orders_total; Type: TRIGGER; Schema: mig_app; Owner: -
--

CREATE TRIGGER mig_orders_total BEFORE INSERT OR UPDATE ON mig_app.mig_orders FOR EACH ROW EXECUTE FUNCTION mig_app.mig_check_total();


--
-- PostgreSQL database dump complete
--

\unrestrict t3fZX6ExeC6dx7EWrHcZwH2k7kjPcgFfs5eg2tUeAsHCnetEqjvYRr1Tra6VbNw

