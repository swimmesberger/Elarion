-- elarion: no-transaction
INSERT INTO contacts.people (id, name)
VALUES (1, 'ada');
ALTER TABLE contacts.missing
  ADD COLUMN broken int;
