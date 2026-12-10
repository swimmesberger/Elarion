DROP VIEW IF EXISTS mig_open_orders;
CREATE VIEW mig_open_orders AS
SELECT id, total
FROM mig_orders
WHERE status = 'open';
