ALTER TABLE mig_orders
  ADD COLUMN total REAL NOT NULL DEFAULT 0;
CREATE TRIGGER mig_orders_total
  BEFORE INSERT
  ON mig_orders
  FOR EACH ROW
  WHEN NEW.total < 0
BEGIN
  SELECT RAISE(ABORT, 'negative total');
END;
