-- v2: three lists (msg = sent on purpose, clip = auto-captured text, img = images)
ALTER TABLE items ADD COLUMN kind TEXT NOT NULL DEFAULT 'msg';
ALTER TABLE items ADD COLUMN w INTEGER;
ALTER TABLE items ADD COLUMN h INTEGER;
ALTER TABLE items ADD COLUMN bytes INTEGER;
DROP INDEX IF EXISTS items_ts;
CREATE INDEX IF NOT EXISTS items_kind_ts ON items (kind, pinned, ts);
-- Image bytes live apart from items so listing never loads them. part = 'thumb' | 'full'.
CREATE TABLE IF NOT EXISTS images (
  id    TEXT NOT NULL,
  part  TEXT NOT NULL,
  mime  TEXT NOT NULL,
  data  BLOB NOT NULL,
  PRIMARY KEY (id, part)
);
