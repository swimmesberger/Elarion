-- What a device is. The enum is stored by its name (spec 0017), so the column reads as the API does and a new
-- kind needs no renumbering; the devices registered before it existed are sensors.
ALTER TABLE devices
  ADD COLUMN kind text NOT NULL DEFAULT 'Sensor';
