-- Version 1 of the module's own stream, recorded in time_tracking.elarion_schema_history, whatever the application's
-- own scripts are numbered. The runner creates the schema before it records the step.

-- A task belongs to a target. A target is the application's: the module keeps its id and nothing else of it.
CREATE TABLE time_tracking.tasks
(
  id        bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  target_id text NOT NULL,
  name      text NOT NULL
);

CREATE UNIQUE INDEX ux_tasks_target_name ON time_tracking.tasks (target_id, name);

-- An entry copies the target's name when it is booked, so a list of entries asks the application nothing.
CREATE TABLE time_tracking.entries
(
  id          bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  person      text        NOT NULL,
  target_id   text        NOT NULL,
  target_name text        NOT NULL,
  task_id     bigint      NULL REFERENCES time_tracking.tasks (id),
  day         date        NOT NULL,
  minutes     integer     NOT NULL CHECK (minutes > 0),
  note        text        NULL,
  booked_at   timestamptz NOT NULL
);

CREATE INDEX ix_entries_person_day ON time_tracking.entries (person, day DESC, id DESC);

-- What a list of entries shows: an entry with its task's name. The module's own view, not a read surface.
CREATE VIEW time_tracking.entry_list AS
SELECT e.id, e.person, e.target_id, e.target_name, e.task_id, t.name AS task_name, e.day, e.minutes, e.note, e.booked_at
FROM time_tracking.entries e
       LEFT JOIN time_tracking.tasks t ON t.id = e.task_id;
