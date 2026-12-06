// LinkDrop sync server: a tiny JSON API over Cloudflare D1.
// Static files in ./public are served by Workers Assets; only /api/* runs here.
//
// Four lists ("kinds"), each keeping its newest unpinned items (100; files: 50 and 250 MB in all):
//   msg  = sent on purpose     clip = auto-captured clipboard text     img = images
//   file = any file up to 25 MB
// Image bytes live in the `images` table (thumb + full), file bytes in `file_parts`
// (pieces of 1.9 MB), never in list responses.

const KEEP_UNPINNED = 100;
const KEEP_FILES = 50;
const MAX_PART = 1_900_000;           // bytes per file piece (a D1 row holds at most 2 MB)
const MAX_FILE = 25 * 1024 * 1024;    // bytes per file
const MAX_PARTS = Math.ceil(MAX_FILE / MAX_PART);
// A free D1 database holds 500 MB. Files may use half of it (images up to ~200 MB, text very little).
const FILE_BUDGET = 250 * 1024 * 1024;
const MAX_TEXT = 20000;               // characters per message
const MAX_FULL = 1_900_000;           // bytes; a D1 row holds at most 2 MB
const MAX_THUMB = 200_000;
const KINDS = ['msg', 'clip', 'img', 'file'];
const TEXT_KINDS = ['msg', 'clip'];
const IMAGE_TYPES = ['image/webp', 'image/jpeg', 'image/png'];
const ID_RE = /^[\w-]{1,64}$/;

// The desktop app's page is served from tauri://localhost (Mac) or http(s)://tauri.localhost
// (Windows), so the API answers any origin. Access still needs the passphrase.
const CORS = {
  'access-control-allow-origin': '*',
  'access-control-allow-methods': 'GET, POST, PATCH, DELETE, OPTIONS',
  'access-control-allow-headers': 'authorization, content-type',
  'access-control-max-age': '86400',
};

const json = (data, status = 200) =>
  new Response(JSON.stringify(data), {
    status,
    headers: { 'content-type': 'application/json', 'cache-control': 'no-store', ...CORS },
  });

// Constant-time comparison so the passphrase can't be guessed by timing.
function sameSecret(a, b) {
  const enc = new TextEncoder();
  const x = enc.encode(a), y = enc.encode(b);
  let diff = x.length ^ y.length;
  for (let i = 0; i < Math.max(x.length, y.length); i++) diff |= (x[i] ?? 0) ^ (y[i] ?? 0);
  return diff === 0;
}

const bumpVersion = (db) => db.prepare("UPDATE meta SET v = v + 1 WHERE k = 'ver'");

// Statements that drop the oldest unpinned items of one kind beyond the limit (image and file
// bytes first, while their items rows still say which ids are going).
function trim(db, kind) {
  const keep = kind === 'file' ? KEEP_FILES : KEEP_UNPINNED;
  const doomed = `SELECT id FROM items WHERE kind = ?1 AND pinned = 0 AND id NOT IN
                    (SELECT id FROM items WHERE kind = ?1 AND pinned = 0 ORDER BY ts DESC LIMIT ?2)`;
  const bytes = kind === 'img' ? 'images' : kind === 'file' ? 'file_parts' : null;
  const stmts = [
    ...(bytes ? [db.prepare(`DELETE FROM ${bytes} WHERE id IN (${doomed})`).bind(kind, keep)] : []),
    db.prepare(`DELETE FROM items WHERE id IN (${doomed})`).bind(kind, keep),
  ];
  if (kind === 'file') {
    // Files also share a size budget: pinned ones count first, then the newest; older unpinned ones go.
    const over = `SELECT id FROM (SELECT id, pinned, SUM(bytes) OVER (ORDER BY pinned DESC, ts DESC, id) AS run
                    FROM items WHERE kind = 'file') WHERE pinned = 0 AND run > ?1`;
    stmts.push(db.prepare(`DELETE FROM file_parts WHERE id IN (${over})`).bind(FILE_BUDGET),
               db.prepare(`DELETE FROM items WHERE id IN (${over})`).bind(FILE_BUDGET));
  }
  return stmts;
}

// File names are shown and used to save the file: no folders, no control characters.
const cleanName = (s) => String(s ?? '').replace(/[\\/:*?"<>|\u0000-\u001f]/g, '_').trim().slice(0, 200) || 'file';

async function snapshot(db) {
  const [ver, rows] = await db.batch([
    db.prepare("SELECT v FROM meta WHERE k = 'ver'"),
    db.prepare('SELECT id, kind, text, pinned, ts, device, w, h, bytes, mime FROM items ORDER BY pinned DESC, ts DESC'),
  ]);
  return {
    ver: ver.results[0]?.v ?? 0,
    items: rows.results.map(({ mime, ...r }) => ({ ...r, ...(mime ? { mime } : {}), pinned: !!r.pinned })),
  };
}

async function handle(request, env, url) {
  const db = env.DB;
  const path = url.pathname;

  // ----- lists -----
  let m = path.match(/^\/api\/items(?:\/([\w-]{1,64}))?$/);
  if (m) {
    const id = m[1];

    // With ?since=<ver>, answer a tiny {ver, unchanged} when nothing moved.
    if (request.method === 'GET' && !id) {
      const since = url.searchParams.get('since');
      if (since !== null) {
        const row = await db.prepare("SELECT v FROM meta WHERE k = 'ver'").first();
        if (String(row?.v ?? 0) === since) return json({ ver: row?.v ?? 0, unchanged: true });
      }
      return json(await snapshot(db));
    }

    // Add text. The client chooses the id, so a retried send is harmless (INSERT OR IGNORE).
    if (request.method === 'POST' && !id) {
      const body = await request.json();
      const text = String(body.text ?? '').slice(0, MAX_TEXT);
      const itemId = String(body.id ?? '');
      const kind = TEXT_KINDS.includes(body.kind) ? body.kind : 'msg';
      if (!text.trim() || !ID_RE.test(itemId)) return json({ error: 'bad item' }, 400);
      if (kind === 'clip') {
        // Text that is already in Clipboard (copied again on any device) is kept once: the existing
        // item moves to the top with the new time and device, keeping its id and pin.
        const same = await db.prepare("SELECT id FROM items WHERE kind = 'clip' AND text = ? ORDER BY pinned DESC, ts DESC LIMIT 1").bind(text).first();
        if (same) {
          await db.batch([
            db.prepare("UPDATE items SET ts = ?, device = ? WHERE id = ?")
              .bind(Number(body.ts) || Date.now(), String(body.device ?? '').slice(0, 40), same.id),
            db.prepare("DELETE FROM items WHERE kind = 'clip' AND text = ? AND id != ? AND pinned = 0").bind(text, same.id),
            bumpVersion(db),
          ]);
          return json(await snapshot(db));
        }
      }
      await db.batch([
        db.prepare('INSERT OR IGNORE INTO items (id, kind, text, pinned, ts, device) VALUES (?, ?, ?, 0, ?, ?)')
          .bind(itemId, kind, text, Number(body.ts) || Date.now(), String(body.device ?? '').slice(0, 40)),
        ...trim(db, kind),
        bumpVersion(db),
      ]);
      return json(await snapshot(db));
    }

    // Pin / unpin, edit text, or move a clip into Messages ("Keep").
    if (request.method === 'PATCH' && id) {
      const body = await request.json();
      const stmts = [];
      if (typeof body.pinned === 'boolean')
        stmts.push(db.prepare('UPDATE items SET pinned = ? WHERE id = ?').bind(body.pinned ? 1 : 0, id));
      if (typeof body.text === 'string' && body.text.trim())
        stmts.push(db.prepare("UPDATE items SET text = ? WHERE id = ? AND kind NOT IN ('img', 'file')").bind(body.text.slice(0, MAX_TEXT), id));
      if (TEXT_KINDS.includes(body.kind))
        stmts.push(db.prepare("UPDATE items SET kind = ? WHERE id = ? AND kind NOT IN ('img', 'file')").bind(body.kind, id));
      if (!stmts.length) return json({ error: 'nothing to change' }, 400);
      // Unpinning or moving can push a list over its limit again.
      for (const k of KINDS) stmts.push(...trim(db, k));
      stmts.push(bumpVersion(db));
      await db.batch(stmts);
      return json(await snapshot(db));
    }

    if (request.method === 'DELETE' && id) {
      await db.batch([
        db.prepare('DELETE FROM images WHERE id = ?').bind(id),
        db.prepare('DELETE FROM file_parts WHERE id = ?').bind(id),
        db.prepare('DELETE FROM items WHERE id = ?').bind(id),
        bumpVersion(db),
      ]);
      return json(await snapshot(db));
    }
    return json({ error: 'method not allowed' }, 405);
  }

  // ----- images -----
  // POST /api/images  multipart: id, full, thumb, w, h, ts, device
  if (path === '/api/images' && request.method === 'POST') {
    const form = await request.formData();
    const itemId = String(form.get('id') ?? '');
    const full = form.get('full'), thumb = form.get('thumb');
    if (!ID_RE.test(itemId) || !(full instanceof File) || !(thumb instanceof File))
      return json({ error: 'bad image' }, 400);
    if (!IMAGE_TYPES.includes(full.type) || !IMAGE_TYPES.includes(thumb.type))
      return json({ error: 'unsupported image type' }, 415);
    if (full.size > MAX_FULL || thumb.size > MAX_THUMB) return json({ error: 'image too large' }, 413);
    const fullBytes = await full.arrayBuffer(), thumbBytes = await thumb.arrayBuffer();
    // Retried upload of an id we already have: nothing to do.
    if (await db.prepare('SELECT 1 FROM items WHERE id = ?').bind(itemId).first()) return json(await snapshot(db));
    await db.batch([
      db.prepare('INSERT OR REPLACE INTO images (id, part, mime, data) VALUES (?, ?, ?, ?)').bind(itemId, 'full', full.type, fullBytes),
      db.prepare('INSERT OR REPLACE INTO images (id, part, mime, data) VALUES (?, ?, ?, ?)').bind(itemId, 'thumb', thumb.type, thumbBytes),
      db.prepare("INSERT OR IGNORE INTO items (id, kind, text, pinned, ts, device, w, h, bytes) VALUES (?, 'img', ?, 0, ?, ?, ?, ?, ?)")
        .bind(itemId, String(form.get('name') ?? '').slice(0, 200), Number(form.get('ts')) || Date.now(),
              String(form.get('device') ?? '').slice(0, 40), Number(form.get('w')) || null, Number(form.get('h')) || null, full.size),
      ...trim(db, 'img'),
      bumpVersion(db),
    ]);
    return json(await snapshot(db));
  }

  // GET /api/images/:id/thumb|full  (ids never change, so clients may cache forever)
  m = path.match(/^\/api\/images\/([\w-]{1,64})\/(thumb|full)$/);
  if (m && request.method === 'GET') {
    const row = await db.prepare('SELECT mime, data FROM images WHERE id = ? AND part = ?').bind(m[1], m[2]).first();
    if (!row) return json({ error: 'not found' }, 404);
    return new Response(new Uint8Array(row.data), {
      headers: { 'content-type': row.mime, 'cache-control': 'private, max-age=31536000, immutable', ...CORS },
    });
  }

  // ----- files -----
  // POST /api/files/:id/parts/:n  raw bytes of piece n (0-based, at most 1.9 MB). Safe to repeat.
  m = path.match(/^\/api\/files\/([\w-]{1,64})\/parts\/(\d{1,3})$/);
  if (m && request.method === 'POST') {
    const n = Number(m[2]);
    if (n >= MAX_PARTS) return json({ error: 'file too large' }, 413);
    const data = await request.arrayBuffer();
    if (data.byteLength > MAX_PART) return json({ error: 'piece too large' }, 413);
    if (!data.byteLength) return json({ error: 'empty piece' }, 400);
    await db.prepare('INSERT OR REPLACE INTO file_parts (id, n, data, ts) VALUES (?, ?, ?, ?)')
      .bind(m[1], n, data, Date.now()).run();
    return json({ ok: true });
  }

  m = path.match(/^\/api\/files\/([\w-]{1,64})$/);
  // POST /api/files/:id  {name, size, mime, parts, ts, device}: all pieces are up, add the file.
  if (m && request.method === 'POST') {
    const itemId = m[1];
    const body = await request.json();
    const size = Number(body.size), parts = Number(body.parts);
    if (!(size > 0) || !Number.isInteger(parts) || parts < 1) return json({ error: 'bad file' }, 400);
    if (size > MAX_FILE || parts > MAX_PARTS) return json({ error: 'file too large' }, 413);
    // Retried finish of a file we already have: nothing to do.
    if (await db.prepare('SELECT 1 FROM items WHERE id = ?').bind(itemId).first()) return json(await snapshot(db));
    const got = await db.prepare('SELECT COUNT(*) AS c, COALESCE(SUM(length(data)), 0) AS b FROM file_parts WHERE id = ? AND n < ?')
      .bind(itemId, parts).first();
    if (got.c !== parts || got.b !== size) return json({ error: 'missing pieces', have: got.c, bytes: got.b }, 400);
    const pinned = await db.prepare("SELECT COALESCE(SUM(bytes), 0) AS b FROM items WHERE kind = 'file' AND pinned = 1").first();
    if (pinned.b + size > FILE_BUDGET) {
      await db.prepare('DELETE FROM file_parts WHERE id = ?').bind(itemId).run();
      return json({ error: 'storage full' }, 409);   // pinned files fill the space: unpin some first
    }
    const mime = /^[\w.+-]+\/[\w.+-]+$/.test(String(body.mime ?? '')) ? String(body.mime) : 'application/octet-stream';
    await db.batch([
      db.prepare('DELETE FROM file_parts WHERE id = ? AND n >= ?').bind(itemId, parts),
      db.prepare("INSERT OR IGNORE INTO items (id, kind, text, pinned, ts, device, bytes, mime) VALUES (?, 'file', ?, 0, ?, ?, ?, ?)")
        .bind(itemId, cleanName(body.name), Number(body.ts) || Date.now(), String(body.device ?? '').slice(0, 40), size, mime),
      ...trim(db, 'file'),
      // pieces of uploads that were never finished, after a day
      db.prepare('DELETE FROM file_parts WHERE ts < ? AND id NOT IN (SELECT id FROM items)').bind(Date.now() - 86_400_000),
      bumpVersion(db),
    ]);
    return json(await snapshot(db));
  }

  // GET /api/files/:id  the whole file, streamed piece by piece.
  if (m && request.method === 'GET') {
    const id = m[1];
    const item = await db.prepare("SELECT text, bytes, mime FROM items WHERE id = ? AND kind = 'file'").bind(id).first();
    if (!item) return json({ error: 'not found' }, 404);
    const { results } = await db.prepare('SELECT n FROM file_parts WHERE id = ? ORDER BY n').bind(id).all();
    let i = 0;
    const body = new ReadableStream({
      async pull(ctl) {
        if (i >= results.length) { ctl.close(); return; }
        const row = await db.prepare('SELECT data FROM file_parts WHERE id = ? AND n = ?').bind(id, results[i++].n).first();
        if (!row) { ctl.error(new Error('piece missing')); return; }
        ctl.enqueue(new Uint8Array(row.data));
      },
    });
    const name = cleanName(item.text);
    const ascii = name.replace(/[^\x20-\x7e]/g, '_').replace(/"/g, '_');
    return new Response(body, {
      headers: {
        'content-type': item.mime || 'application/octet-stream',
        'content-length': String(item.bytes),
        'content-disposition': `attachment; filename="${ascii}"; filename*=UTF-8''${encodeURIComponent(name)}`,
        'cache-control': 'private, max-age=31536000, immutable',
        'access-control-expose-headers': 'content-disposition, content-length',
        ...CORS,
      },
    });
  }

  return json({ error: 'not found' }, 404);
}

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    if (!url.pathname.startsWith('/api/')) return env.ASSETS.fetch(request);
    if (request.method === 'OPTIONS') return new Response(null, { status: 204, headers: CORS });

    const token = (request.headers.get('authorization') || '').replace(/^Bearer\s+/i, '');
    if (!env.PASSPHRASE || !sameSecret(token, env.PASSPHRASE)) return json({ error: 'unauthorized' }, 401);

    try {
      return await handle(request, env, url);
    } catch (err) {
      return json({ error: 'server error', detail: String(err?.message || err) }, 500);
    }
  },
};
