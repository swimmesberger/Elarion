-- The TimeTracking module's first step, in its own stream (ADR-0143): version 1 of the module, whatever the
-- application's own scripts are numbered. The runner creates the schema before it records the step.
CREATE TABLE time_tracking.time_entries
(
  id      bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  person  text    NOT NULL,
  project text    NOT NULL,
  hours   numeric NOT NULL CHECK (hours > 0)
);

CREATE INDEX time_entries_person_idx ON time_tracking.time_entries (person, id);
