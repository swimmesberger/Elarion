-- The Statistics module's first step, in its own stream (ADR-0143). A view of its own over TimeTracking's read surface:
-- TimeTracking is a required source, so the view may depend on it, and the stream runs after TimeTracking's (ADR-0171).
-- No script of the module may name Payroll's surface (ELMOD022): Payroll is an optional source, and the script would
-- fail on a database where Payroll never existed.
CREATE VIEW statistics.hours_by_person AS
SELECT person, sum(hours) AS hours, count(*) AS projects
FROM time_tracking.booked_hours
GROUP BY person;
