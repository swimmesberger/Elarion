ALTER TABLE mig_orders
  ADD COLUMN total numeric(12, 2) NOT NULL DEFAULT 0;
CREATE FUNCTION mig_check_total() RETURNS trigger
  LANGUAGE plpgsql AS
$$
BEGIN
  IF NEW.total < 0 THEN
    RAISE EXCEPTION 'negative total';
  END IF;
  RETURN NEW;
END
$$;
CREATE TRIGGER mig_orders_total
  BEFORE INSERT OR UPDATE
  ON mig_orders
  FOR EACH ROW
EXECUTE FUNCTION mig_check_total();
