-- The contacts tables as the sqlite3 shell's .schema writes them
CREATE TABLE contacts_people
(
  id    INTEGER PRIMARY KEY,
  name  TEXT NOT NULL,
  email TEXT
);
