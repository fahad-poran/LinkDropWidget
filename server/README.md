# LinkDrop server

A Cloudflare Worker with a D1 database. It stores Messages, Clipboard, Images and Files and serves the
LinkDrop web page (`public/`) used on phones and other computers. Most people set it up with the
**Deploy to Cloudflare** button in the [main README](../README.md#1-set-up-your-linkdrop-server-one-time).

## By hand

```bash
npm install
npx wrangler login
npx wrangler secret put PASSPHRASE   # after the first deploy, or set it in the dashboard
npm run deploy                       # creates the database, applies migrations, publishes
```

## Local test

```bash
echo 'PASSPHRASE="local-dev-passphrase"' > .dev.vars
npm run dev                          # http://127.0.0.1:8787
```

## API (all need `Authorization: Bearer <passphrase>`)

- `GET /api/items[?since=<ver>]`: everything, or `{ver, unchanged:true}` when nothing changed
- `POST /api/items` `{id, kind:'msg'|'clip', text, ts, device}`: add text. Clip text already in the
  list moves that item to the top instead of adding a copy.
- `PATCH /api/items/:id` `{pinned?, text?, kind?}`, `DELETE /api/items/:id`
- `POST /api/images` multipart `id, full, thumb, w, h, ts, device, name` (full ≤ 1.9 MB, thumb ≤ 200 KB)
- `GET /api/images/:id/thumb|full`
- `POST /api/files/:id/parts/:n` raw bytes of piece `n` (0-based, at most 1.9 MB each; safe to repeat)
- `POST /api/files/:id` `{name, size, mime, parts, ts, device}`: all pieces are up, add the file
  (400 if a piece is missing, 413 over 25 MB, 409 when pinned files fill the file space)
- `GET /api/files/:id`: the whole file, with its name in `Content-Disposition`

Messages, Clipboard and Images each keep their newest 100 unpinned items. Files keep the newest 50
unpinned files and at most 250 MB in all (pinned files count first; older unpinned ones are removed).

File bytes are stored in the `file_parts` table in pieces of 1.9 MB, because a D1 row holds at most
2 MB. Pieces of uploads that were never finished are removed after a day.

## Limits (Cloudflare free plan)

100,000 requests a day and a 500 MB database. Refreshing once a minute on a few devices plus a few
hundred copies a day uses a few thousand requests; 100 images take at most ~180 MB, usually far less,
and files at most 250 MB.

## Updating an existing server

The database needs the new tables before new features work: `npm run deploy` applies any new
migration (`migrations/0003_files.sql` adds files) and publishes the new code.
