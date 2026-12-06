-- The device registry: an ordinary table with a key and a version column. The handlers load, change and save a
-- device through the generated key statements; the version makes a stale save a 409 instead of a lost update.
CREATE TABLE devices
(
  device_id text PRIMARY KEY,
  name      text NOT NULL,
  version   int  NOT NULL
);
