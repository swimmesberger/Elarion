-- The module's first step, in its own stream: version 1 of the module, whatever the host's own scripts are numbered.
-- The runner creates the schema before it records the step.
CREATE TABLE template_module.items
(
  id    bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  name  text NOT NULL,
  owner text NOT NULL
);

CREATE INDEX items_owner_idx ON template_module.items (owner, id);
