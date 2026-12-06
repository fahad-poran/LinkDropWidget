# LinkDrop Widget

A small note on your Windows desktop that keeps what you copy and send, and shares it with your
phone and your other computers. Copy something on your PC, and a minute later it's on your phone.

![screenshot](screenshot.png)

- **Messages**: notes and links you send to your own devices
- **Clipboard**: text you copy is saved here automatically
- **Images**: pictures you paste or drop on it
- **Files**: PDF, Word, Excel and other files, up to 25 MB each

It's free. Your things are stored in **your own** free Cloudflare account, not on someone else's server.

**Setting it up takes three steps, and you only do them once:**

1. [Set up your LinkDrop server](#1-set-up-your-linkdrop-server-one-time): about 5 minutes
2. [Install the widget](#2-install-the-widget): one minute
3. [Sign in](#3-sign-in): type in what you got in step 1

---

## 1. Set up your LinkDrop server (one time)

Your devices need one place on the internet where they all meet. This is your **LinkDrop server**.
It runs for free on Cloudflare, a big internet company. You don't need to know anything about servers.

**You need:**
- a free **Cloudflare** account: sign up at [dash.cloudflare.com/sign-up](https://dash.cloudflare.com/sign-up)
- a free **GitHub** account: sign up at [github.com/signup](https://github.com/signup)
  (Cloudflare keeps a copy of the server there for you)

**Then:**

1. Click this button:

   [![Deploy to Cloudflare](https://deploy.workers.cloudflare.com/button)](https://deploy.workers.cloudflare.com/?url=https://github.com/fahad-poran/LinkDropWidget/tree/main/server)

2. Sign in to Cloudflare if it asks, and connect your GitHub account when it asks.
3. You'll see a page with a few boxes. You can leave everything as it is, except:
   - **PASSPHRASE**: make up a passphrase. It works like a password for all your devices. Make it
     long (for example four random words: `purple-river-tiger-lamp`).
     **Write it down**, you'll type it on every device.
4. Click **Create and deploy** (or **Deploy**). Wait a minute or two until it says it's done.
5. Find your **server address**: in Cloudflare, open **Workers & Pages**, click **linkdrop**.
   The address looks like this:

   ```
   https://linkdrop.yourname.workers.dev
   ```

   Click it: you should see the LinkDrop page. **Write this address down** next to your passphrase.

> The first time you use Workers, Cloudflare may ask you to pick a name for your address
> (the `yourname` part). Any name is fine.

You now have two things: your **server address** and your **passphrase**. That's all every
device needs.

## 2. Install the widget

1. Click the **Start** button, type **PowerShell** and open **Windows PowerShell**.
2. Copy this line, paste it into the blue window (right-click pastes) and press **Enter**:

   ```powershell
   irm https://raw.githubusercontent.com/fahad-poran/LinkDropWidget/main/install.ps1 | iex
   ```

3. The widget appears on your desktop. It also starts by itself whenever you turn on the PC.
   You don't need to be an administrator.

> **"Windows protected your PC"?** The widget is new and not known to Windows yet. Click
> **More info**, then **Run anyway**. Your antivirus may also ask about it the first time.

Prefer not to use PowerShell? Download **LinkDropWidget.exe** from the
[latest release](https://github.com/fahad-poran/LinkDropWidget/releases/latest) and double-click it.

## 3. Sign in

Click **"Click here to sign in"** on the widget. Fill in the three boxes:

| Box | What to type |
|---|---|
| **Server address** | your address from step 1, like `https://linkdrop.yourname.workers.dev` |
| **Passphrase** | the passphrase you made up in step 1 |
| **Name for this PC** | anything, like `Home PC` or `Work laptop`. Your other devices show it next to things you send from here |

Click **Sign in**. Done: the widget remembers this, you won't be asked again.

**If it doesn't work:**
- **"Wrong passphrase"**: check capital letters and spaces. Forgot it? See
  [Problems](#problems) below.
- **"Can't reach that address"**: check the address (it must start with `https://`) and that
  you're online. Open it in your browser: you should see the LinkDrop page.
- **"That address isn't a LinkDrop server"**: the address is wrong; copy it again from Cloudflare.

## Add your other devices

Every device uses the **same server address and passphrase**.

- **Another Windows PC**: do steps 2 and 3 on it.
- **Phone (iPhone or Android)**: open your server address in the browser, type your passphrase and a
  name like `Phone`. Then add it to your home screen so it opens like an app:
  iPhone: **Share → Add to Home Screen**; Android: **⋮ → Add to Home screen**.
- **Mac or any other computer**: open your server address in the browser, the same way.

## Everyday use

- **Click** anything in the list to copy it. Then paste it wherever you like.
- **Send a note**: type in the box at the top and press **Enter**.
- **Send a picture**: click **Paste image**, or drag a picture onto the widget.
- **Send a file** (PDF, Word, Excel, .md, anything up to 25 MB): drag it onto the widget, or copy it
  in File Explorer and press **Ctrl+V** on the widget, or open **Files** and click **Send file...**.
  On the phone, open **Files** and tap **📎**.
- **Open a file** someone sent: click it in **Files**. It is saved to your **Downloads\LinkDrop**
  folder and opens. The folder button next to it shows it in File Explorer instead. Programs
  (`.exe`, `.bat` and the like) are only saved, never opened by a click.
- **Everything you copy** on this PC is saved in **Clipboard** and reaches your other devices
  within a minute. Copying the same thing twice keeps just one, moved to the top.
- Point at an item to see buttons: **open link**, **pin** (keeps it at the top and never removed),
  **delete** (click twice).
- **Copying something private?** Right-click the widget and untick **Save what I copy** first.
  Passwords from password managers are never saved.
- Move the widget by dragging it. The **pin** at the top right keeps it above other windows.
- The **compress button** next to the pin switches to the small mini view (see below) and back.
- The small yellow icon near the clock shows or hides the widget. Right-click it to quit.

Each list keeps the newest 100 items (Files: the newest 50, up to 250 MB in all); older ones disappear
by themselves unless pinned.

### Mini view

Click the **compress button** (next to the pin) to fold the widget into a small strip that shows
only your newest 5 items. Click it again to get the full widget back. The widget remembers which
view you left it in.

![mini view](screenshot-compact.png)

- The four tabs become small icons at the top: **Messages**, **Clipboard**, **Images**, **Files**.
- Each item takes one line. Click it to copy; point at it to pin or delete.
- To type a note or use **Paste image**, open the full view. Pasting a picture with
  **Ctrl+V** or dragging one onto the widget still works in the mini view.

## Problems

- **Forgot the passphrase?** In Cloudflare open **Workers & Pages → linkdrop → Settings →
  Variables and Secrets**, edit **PASSPHRASE** and type a new one. Then sign in again on each
  device with the new one.
- **The widget is gone**: open the Start menu and search **LinkDrop Widget**.
- **Nothing syncs**: the small dot at the top shows whether it's synced, syncing or offline.
  When offline it keeps your changes and retries by itself. Click **⟳** to try now.
- **Sign in on this PC again / change server**: right-click the widget → **Sign out**.
- **"Update your server for files"**: your LinkDrop server was set up before the Files tab existed.
  The file waits on this PC until the server is updated; see
  [Updating an existing server](server/README.md#updating-an-existing-server). Everything else keeps working.
- **"File storage is full"**: pinned files use all 250 MB. Unpin or delete some files.

## Uninstall

Open PowerShell (like in step 2) and run:

```powershell
irm https://raw.githubusercontent.com/fahad-poran/LinkDropWidget/main/uninstall.ps1 | iex
```

This removes the widget from this PC. Your saved items stay on your server for your other devices.

---

For developers and the curious: [how it works, privacy details and building it yourself](docs/TECHNICAL.md).
