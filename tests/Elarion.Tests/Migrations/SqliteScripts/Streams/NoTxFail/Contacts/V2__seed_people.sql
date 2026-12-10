-- elarion: no-transaction
INSERT INTO contacts_people (id, name)
VALUES (1, 'ada');
INSERT INTO contacts_people (missing)
VALUES (2);
