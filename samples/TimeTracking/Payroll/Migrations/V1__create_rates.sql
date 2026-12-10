-- The Payroll module's first step, in its own stream (ADR-0143). The rates table is private to Payroll; the view over it
-- is its read surface (ADR-0171, [ReadSurface("payroll.hourly_rates")] on PayrollModule), which other modules may read
-- and join.
CREATE TABLE payroll.rates
(
  person      text    PRIMARY KEY,
  hourly_rate numeric NOT NULL CHECK (hourly_rate >= 0)
);

CREATE VIEW payroll.hourly_rates AS
SELECT person, hourly_rate
FROM payroll.rates;
