# LinkDrop Widget: technical notes

## Pieces

- `LinkDropWidget.cs`: the whole Windows widget, one C# file (.NET Framework 4, no dependencies).
- `server/`: the LinkDrop server, a Cloudflare Worker + D1 database (`worker.js`, `migrations/`),
  plus the web page phones and other computers use (`server/public/`). See [server/README.md](../server/README.md).
- `install.ps1` / `uninstall.ps1`: the one-line installer and uninstaller.

## Install details

`install.ps1` downloads `LinkDropWidget.exe` from the latest release to
`%LOCALAPPDATA%\Programs\LinkDropWidget`, adds a Start Menu shortcut and a `HKCU\...\Run` entry,
and starts it. No admin rights. Running it again updates; sign-in and settings are kept.
`uninstall.ps1` removes the program, sign-in, settings and cache; items on the server stay.

## Sign-in and privacy

- Server address and device name are kept in `HKCU\Software\LinkDropWidget`. The passphrase is
  stored there **encrypted with Windows DPAPI**, so only your Windows account on this PC can read it.
- Every request sends the passphrase over HTTPS as `Authorization: Bearer …`.
- If the passphrase changes on the server, the widget shows "Passphrase changed – click to sign in
  again". Right-click → **Sign out** forgets it on this PC.
- If the LinkDrop desktop app was set up on this PC before, its sign-in is taken over automatically.
- Clipboard capture skips password-manager secrets (`ExcludeClipboardContentFromMonitorProcessing`,
  `CanIncludeInClipboardHistory=0`, `Clipboard Viewer Ignore`), copied files, empty text, text over
  20,000 characters and the widget's own copies. Copies made from the widget are marked the same way,
  so they stay out of Win+V history.

## Sync

- Changes wait in `%LOCALAPPDATA%\LinkDropWidget\outbox` (clock icon) until the server confirms
  them, so nothing is lost offline or across restarts.
- Lists refresh every 60 s and when you click the widget, only while it is visible.
  `GET /api/items?since=<ver>` answers a few bytes when nothing changed.
- Clipboard text already in the list is kept once: the server moves the existing item to the top
  (keeping its id and pin), and the widget shows it that way right away.
- Images are shrunk to at most 2560 px and 1.8 MB before upload; a thumbnail is uploaded too.
- Files (up to 25 MB) are copied into the outbox, then sent in pieces of 1.9 MB plus a final
  "finish" call. On a server without the files API (404) the file waits until the server is updated
  and **⟳** is clicked.

## Files

- Dropped or pasted files: pictures go to Images (unless the Files tab is open); everything else to Files.
- Clicking a file downloads it to `Downloads\LinkDrop` (once; a file with the same name and size is
  reused) and opens it. The folder button opens Explorer with the file selected instead.
- Downloads are marked as coming from the internet (`Zone.Identifier`, like a browser download), so
  Office opens them in Protected View and Windows warns before running them.
- Files that can run code (`.exe`, `.msi`, `.bat`, `.cmd`, `.ps1`, `.vbs`, `.js`, `.lnk`, `.reg`, …)
  are never opened by a click; Explorer shows them instead.

## Why it is so light (about 3–8 MB of RAM)

- one self-drawn window; the compose box is the only child control; menus exist only while open
- no web view and no JSON library: HttpWebRequest on one background thread and a small parser
- clipboard changes arrive as a Windows message, so it costs nothing between copies
- thumbnails are cached on disk (`%LOCALAPPDATA%\LinkDropWidget\thumbs`) and kept in memory only at
  row size, only for rows on screen
- WebP images (from phones) are decoded with WIC, loaded only the first time a WebP shows up
- after each sync it hands unused memory back to Windows

## Build from source

Needs nothing but Windows (it uses the C# compiler that ships with .NET Framework 4):

```powershell
.\build.ps1
```

To test against a local server instead of your real one, point the widget at a JSON file:
`$env:LINKDROP_WIDGET_CONFIG = 'C:\path\test.json'` with
`{"server":"http://127.0.0.1:8787","pass":"…","device":"Test"}`. Always rebuild first.
