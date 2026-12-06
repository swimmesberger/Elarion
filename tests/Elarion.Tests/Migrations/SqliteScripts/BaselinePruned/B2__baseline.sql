CREATE TABLE mig_orders
(
  id     INTEGER PRIMARY KEY AUTOINCREMENT,
  status TEXT NOT NULL DEFAULT 'open'
, total REAL NOT NULL DEFAULT 0);
CREATE INDEX mig_orders_status_idx ON mig_orders (status);
CREATE VIEW mig_open_orders AS
SELECT id, total
FROM mig_orders
WHERE status = 'open';
CREATE TRIGGER mig_orders_total
  BEFORE INSERT
  ON mig_orders
  FOR EACH ROW
  WHEN NEW.total < 0
BEGIN
  SELECT RAISE(ABORT, 'negative total');
END;
