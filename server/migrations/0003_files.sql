-- v3: a fourth list, kind = 'file' (any file up to 25 MB, the newest 50 kept).
-- A file's bytes are stored in pieces of at most 1.9 MB, because a D1 row holds at most 2 MB.
-- items.text is the file name, items.bytes its size, items.mime its type.
ALTER TABLE items ADD COLUMN mime TEXT;
CREATE TABLE IF NOT EXISTS file_parts (
  id    TEXT NOT NULL,
  n     INTEGER NOT NULL,
  data  BLOB NOT NULL,
  ts    INTEGER NOT NULL,
  PRIMARY KEY (id, n)
);
