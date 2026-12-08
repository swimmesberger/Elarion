-- The module's read surface (ADR-0171): the hours each person booked on each project, which other modules may read and
-- join. [assembly: ReadSurface("time_tracking.booked_hours")] in TimeTracking.Contract publishes it; time_entries stays
-- private, so the module may change that table as it likes as long as this view keeps its columns.
CREATE VIEW time_tracking.booked_hours AS
SELECT person, project, sum(hours) AS hours
FROM time_tracking.time_entries
GROUP BY person, project;
