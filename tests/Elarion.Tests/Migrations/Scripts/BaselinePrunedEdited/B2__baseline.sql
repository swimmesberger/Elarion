--
-- PostgreSQL database dump
--

\restrict jI61YCialom4lDW0VH9f9l2dNkOoIUcMBwv9tpbmaoAgnt8weBCzFTCcsNyYlZS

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
-- Name: mig_check_total(); Type: FUNCTION; Schema: public; Owner: -
--

CREATE FUNCTION public.mig_check_total() RETURNS trigger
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
-- Name: mig_orders; Type: TABLE; Schema: public; Owner: -
--

CREATE TABLE public.mig_orders (
    id uuid NOT NULL,
    status text DEFAULT 'open'::text NOT NULL,
    total numeric(12,2) DEFAULT 0 NOT NULL
);


--
-- Name: mig_open_orders; Type: VIEW; Schema: public; Owner: -
--

CREATE VIEW public.mig_open_orders AS
 SELECT id,
    total
   FROM public.mig_orders
  WHERE (status = 'open'::text);


--
-- Name: mig_orders mig_orders_pkey; Type: CONSTRAINT; Schema: public; Owner: -
--

ALTER TABLE ONLY public.mig_orders
    ADD CONSTRAINT mig_orders_pkey PRIMARY KEY (id);


--
-- Name: mig_orders_status_idx; Type: INDEX; Schema: public; Owner: -
--

CREATE INDEX mig_orders_status_idx ON public.mig_orders USING btree (status);


--
-- Name: mig_orders mig_orders_total; Type: TRIGGER; Schema: public; Owner: -
--

CREATE TRIGGER mig_orders_total BEFORE INSERT OR UPDATE ON public.mig_orders FOR EACH ROW EXECUTE FUNCTION public.mig_check_total();


--
-- PostgreSQL database dump complete
--

\unrestrict jI61YCialom4lDW0VH9f9l2dNkOoIUcMBwv9tpbmaoAgnt8weBCzFTCcsNyYlZS

-- edited after it ran
