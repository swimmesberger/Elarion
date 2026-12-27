-- Who a device is, how it signs in and whether it is there are rows of Elarion.Devices now, whose migrations run before
-- these scripts. What is left for this application is what only it knows: where the device hangs and how often it
-- measures. The devices registered before shared one key and had nothing to pair with, so each is registered again; under
-- the same id its readings go on.
CREATE TABLE installations
(
  device_id        text PRIMARY KEY,
  place            text NOT NULL,
  mount            text NOT NULL,
  interval_seconds int  NOT NULL,
  version          int  NOT NULL
);

DROP TABLE devices;
