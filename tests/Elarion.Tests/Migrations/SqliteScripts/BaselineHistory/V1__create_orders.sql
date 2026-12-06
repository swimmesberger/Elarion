CREATE TABLE mig_orders
(
  id     INTEGER PRIMARY KEY AUTOINCREMENT,
  status TEXT NOT NULL DEFAULT 'open'
);
CREATE INDEX mig_orders_status_idx ON mig_orders (status);
