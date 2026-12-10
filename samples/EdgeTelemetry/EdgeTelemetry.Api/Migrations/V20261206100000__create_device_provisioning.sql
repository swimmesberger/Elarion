-- The provisioning queue a registration feeds through the outbox: the DeviceRegistered consumer inserts a device here
-- after its registration commits. The outbox's own table is not created here: it is a step of the outbox's migration
-- stream, which the plan runs before this application's scripts.
CREATE TABLE device_provisioning
(
  device_id text PRIMARY KEY,
  name      text        NOT NULL,
  queued_at timestamptz NOT NULL
);
