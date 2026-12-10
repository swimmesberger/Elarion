CREATE TABLE mig_orders
(
  id     uuid PRIMARY KEY,
  status text NOT NULL DEFAULT 'open'
);
CREATE INDEX mig_orders_status_idx ON mig_orders (status);
