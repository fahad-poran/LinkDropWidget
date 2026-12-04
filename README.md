# LinkDrop Widget

A tiny Windows 10/11 desktop widget for **LinkDrop**: your Messages, Clipboard and Images on the
desktop, synced with your other devices. Click an item to copy it. It uses about **3–8 MB of RAM**.

![screenshot](screenshot.png)

## Install

Open **PowerShell** and run:

```powershell
irm https://raw.githubusercontent.com/fahad-poran/LinkDropWidget/main/install.ps1 | iex
```

This installs it to `%LOCALAPPDATA%\Programs\LinkDropWidget`, adds it to the Start Menu, sets it to
start with Windows and launches it. No admin rights are needed. Run the same command again to update;
your sign-in and settings are kept.

Or download `LinkDropWidget.exe` from [Releases](https://github.com/fahad-poran/LinkDropWidget/releases/latest)
and double-click it.

> The exe is not code-signed, so Windows SmartScreen may say "Windows protected your PC". Click
> **More info → Run anyway**. Antivirus may also ask about it the first time.

**First start:** click **"Click here to sign in"** and enter your LinkDrop server address, your
passphrase and a name for this PC (how it shows on your other devices, e.g. `Home PC`). If the LinkDrop
desktop app was set up on this PC before, its sign-in is taken over automatically.

## Use

- **Tabs:** Messages / Clipboard / Images. Pinned items first, then newest. The mouse wheel scrolls.
- **Click an item** → copied (text, or the full image).
- Hover an item for **↗** (open link), **📌** (pin / unpin) and **🗑** (click twice to delete).
  Right-click an item for the same actions.
- **Type or paste** in the box and press **Enter** to send it as a Message (Shift+Enter = new line).
- **Paste image** (or Ctrl+V with an image copied) uploads it, shrunk to at most 2560 px and 1.8 MB.
  You can also **drop** image files or images from a browser onto the widget.
- **Saving what you copy:** text and images you copy anywhere show up in Clipboard / Images
  **straight away** on this PC and reach your other devices within a minute. Copying text that is
  already in the list moves it to the top instead of adding it twice.
  Skipped: password-manager secrets, copied files, empty text, text over 20,000 characters and the
  widget's own copies. **Untick "Save what I copy"** (right-click the widget or the tray icon) before
  copying something private, especially on a work PC.
- **Pin icon** (top right) keeps the widget on top of other windows; **⟳** syncs now; the dot shows
  synced / syncing / offline.
- Changes you make wait in `%LOCALAPPDATA%\LinkDropWidget\outbox` (clock icon) until the server
  confirms them, so nothing is lost offline or across restarts.
- The lists refresh every 60 s and when you click on the widget, **only while it is visible**.
- **Tray icon** (yellow note): left-click shows / hides; right-click for Save what I copy, Always on
  top and Exit. On Windows 11 new tray icons hide under **^**; drag it onto the taskbar to keep it visible.
- Drag the widget anywhere; it remembers where you put it. Right-click it for items to show,
  Sync now, Start with Windows, Sign out.

## Sign-in and privacy

- The server address and device name are kept in `HKCU\Software\LinkDropWidget`. The passphrase is
  stored there **encrypted with Windows DPAPI**, so only your Windows account on this PC can read it.
- Every request sends the passphrase over HTTPS as `Authorization: Bearer …`.
- If the passphrase changes on the server, the widget shows **"Passphrase changed – click to sign in
  again"**. Right-click → **Sign out** forgets it on this PC.
- Copies made from the widget are marked so clipboard watchers skip them (they also stay out of Win+V
  history).

## Uninstall

```powershell
irm https://raw.githubusercontent.com/fahad-poran/LinkDropWidget/main/uninstall.ps1 | iex
```

Removes the program, sign-in, settings and cache. Your items on the server stay.

## Build from source

Needs nothing but Windows (it uses the C# compiler that ships with .NET Framework 4):

```powershell
.\build.ps1
```

To test against a local server instead of your real one, point the widget at a JSON file:
`$env:LINKDROP_WIDGET_CONFIG = 'C:\path\test.json'` with
`{"server":"http://127.0.0.1:8787","pass":"…","device":"Test"}`. Always rebuild first.

## Why it is so light

- one self-drawn window; the compose box is the only child control; menus exist only while open
- no web view and no JSON library: HttpWebRequest on one background thread and a small parser
- `GET /api/items?since=<ver>` answers a few bytes when nothing changed
- clipboard changes arrive as a Windows message, so it costs nothing between copies
- thumbnails are cached on disk and kept in memory only at row size, only for rows on screen
- WebP images (from phones) are decoded with WIC, loaded only the first time a WebP shows up
- after each sync it hands unused memory back to Windows
