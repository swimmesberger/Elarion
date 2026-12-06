-- The schema after the last EF migration of WidgetDbContext, as a baseline script.
CREATE TABLE widgets
(
  id   integer NOT NULL,
  name text    NOT NULL,
  slug text    NOT NULL,
  CONSTRAINT pk_widgets PRIMARY KEY (id)
);
