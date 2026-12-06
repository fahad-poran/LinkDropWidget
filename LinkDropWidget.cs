// LinkDropWidget - a tiny always-available Windows desktop widget for LinkDrop.
//
// Shows the Messages / Clipboard / Images lists from the LinkDrop server, click an item to copy it,
// pin or delete it, type or paste text to send it, paste or drop an image to upload it.
// It reuses the LinkDrop desktop app's saved sign-in (%APPDATA%\app.linkdrop.desktop\config.json)
// and never stores the passphrase anywhere else.
//
// Built for low RAM, like RamWidget:
//  * one owner-drawn window (the compose box is the only child control), menus exist only while open
//  * no web view, no JSON library: a 100-line parser, HttpWebRequest on one background thread
//  * polls once a minute only while visible, with ?since=<ver> so an unchanged list costs a few bytes
//  * image thumbnails are shrunk to row size in memory and cached on disk
//
// Build: run build.ps1 (uses the C# compiler that ships with Windows).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class Native
{
    [DllImport("ntdll.dll")] public static extern int NtQuerySystemInformation(int cls, IntPtr buf, int len, out int retLen);
    [DllImport("kernel32.dll")] public static extern bool SetProcessWorkingSetSize(IntPtr h, IntPtr min, IntPtr max);
    [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] public static extern int GetCurrentProcessId();
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool ReleaseCapture();
    [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, string l);
    [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
    [DllImport("user32.dll")] public static extern bool AddClipboardFormatListener(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsClipboardFormatAvailable(uint f);
    [DllImport("shell32.dll")] public static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern uint RegisterClipboardFormat(string name);
    [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);
}

// ---------------------------------------------------------------------------------------- JSON
// Just enough JSON for the LinkDrop API: objects -> Dictionary, arrays -> List, numbers -> double.
static class Json
{
    public static object Parse(string s) { int i = 0; return Val(s, ref i); }

    static void Ws(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }

    static object Val(string s, ref int i)
    {
        Ws(s, ref i);
        if (i >= s.Length) throw new FormatException("json: end");
        char c = s[i];
        if (c == '{')
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            i++; Ws(s, ref i);
            if (s[i] == '}') { i++; return d; }
            while (true)
            {
                Ws(s, ref i);
                string k = Str(s, ref i);
                Ws(s, ref i); i++; // ':'
                d[k] = Val(s, ref i);
                Ws(s, ref i);
                if (s[i++] == '}') return d; // else ','
            }
        }
        if (c == '[')
        {
            List<object> l = new List<object>();
            i++; Ws(s, ref i);
            if (s[i] == ']') { i++; return l; }
            while (true)
            {
                l.Add(Val(s, ref i));
                Ws(s, ref i);
                if (s[i++] == ']') return l;
            }
        }
        if (c == '"') return Str(s, ref i);
        if (string.CompareOrdinal(s, i, "true", 0, 4) == 0) { i += 4; return true; }
        if (string.CompareOrdinal(s, i, "false", 0, 5) == 0) { i += 5; return false; }
        if (string.CompareOrdinal(s, i, "null", 0, 4) == 0) { i += 4; return null; }
        int st = i;
        while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
        return double.Parse(s.Substring(st, i - st), CultureInfo.InvariantCulture);
    }

    static string Str(string s, ref int i)
    {
        i++; // opening quote
        StringBuilder sb = new StringBuilder();
        while (true)
        {
            char c = s[i++];
            if (c == '"') return sb.ToString();
            if (c != '\\') { sb.Append(c); continue; }
            char e = s[i++];
            switch (e)
            {
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'u': sb.Append((char)Convert.ToInt32(s.Substring(i, 4), 16)); i += 4; break;
                default: sb.Append(e); break; // " \ /
            }
        }
    }

    public static string Esc(string s)
    {
        StringBuilder sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (char c in s)
        {
            if (c == '"') sb.Append("\\\"");
            else if (c == '\\') sb.Append("\\\\");
            else if (c == '\n') sb.Append("\\n");
            else if (c == '\r') sb.Append("\\r");
            else if (c == '\t') sb.Append("\\t");
            else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
            else sb.Append(c);
        }
        return sb.Append('"').ToString();
    }

    public static string S(Dictionary<string, object> d, string k)
    {
        object o; return d.TryGetValue(k, out o) && o != null ? Convert.ToString(o, CultureInfo.InvariantCulture) : "";
    }
    public static long L(Dictionary<string, object> d, string k)
    {
        object o; return d.TryGetValue(k, out o) && o is double ? (long)(double)o : 0;
    }
    public static bool B(Dictionary<string, object> d, string k)
    {
        object o; return d.TryGetValue(k, out o) && o is bool && (bool)o;
    }
}

// ---------------------------------------------------------------------------------------- model
class Item
{
    public string Id, Kind, Text, Device, Mime;
    public bool Pinned;
    public long Ts, W, H, Bytes;
    public bool Pending;      // waiting in the outbox
    public string Line;       // first line, for drawing
    public bool IsLink;
}

// One queued change. Saved as outbox\<seq>-<id>.op so nothing is lost if the PC goes offline or restarts.
class Op
{
    public string Type;       // msg | clip | img | file | pin | del
    public string Id, Text, Name, Mime;
    public long Ts, W, H;
    public bool Pinned;
    public bool Waiting;      // not saved: a file the server can't take yet (old server), skipped until refresh
    public string File;       // path of the .op file
    public string FullPath { get { return Path.ChangeExtension(File, ".full"); } }
    public string ThumbPath { get { return Path.ChangeExtension(File, ".thumb"); } }

    public string ToJson()
    {
        return "{\"type\":" + Json.Esc(Type) + ",\"id\":" + Json.Esc(Id) + ",\"text\":" + Json.Esc(Text ?? "") +
               ",\"name\":" + Json.Esc(Name ?? "") + ",\"mime\":" + Json.Esc(Mime ?? "") + ",\"ts\":" + Ts + ",\"w\":" + W + ",\"h\":" + H +
               ",\"pinned\":" + (Pinned ? "true" : "false") + "}";
    }

    public static Op FromJson(string json, string file)
    {
        Dictionary<string, object> d = (Dictionary<string, object>)Json.Parse(json);
        Op o = new Op();
        o.Type = Json.S(d, "type"); o.Id = Json.S(d, "id"); o.Text = Json.S(d, "text"); o.Name = Json.S(d, "name"); o.Mime = Json.S(d, "mime");
        o.Ts = Json.L(d, "ts"); o.W = Json.L(d, "w"); o.H = Json.L(d, "h"); o.Pinned = Json.B(d, "pinned");
        o.File = file;
        return o;
    }

    public void DeleteFiles()
    {
        try { System.IO.File.Delete(File); } catch { }
        try { System.IO.File.Delete(FullPath); } catch { }
        try { System.IO.File.Delete(ThumbPath); } catch { }
    }
}

class ApiError : Exception
{
    public int Status;
    public ApiError(int status, string msg) : base(msg) { Status = status; }
}

// the server answers 404 to the files API: it runs an older LinkDrop and needs an update
class ServerTooOld : Exception { }

// ---------------------------------------------------------------------------------------- widget
class Widget : Form
{
    // ---- look (same palette as RamWidget, LinkDrop yellow as the accent) ----
    static readonly Color Bg = Color.FromArgb(28, 29, 35);
    static readonly Color Fg = Color.FromArgb(235, 236, 240);
    static readonly Color Dim = Color.FromArgb(140, 144, 156);
    static readonly Color Faint = Color.FromArgb(85, 88, 98);
    static readonly Color Accent = Color.FromArgb(255, 216, 77);
    static readonly Color Warm = Color.FromArgb(255, 193, 77);
    static readonly Color Good = Color.FromArgb(87, 199, 133);
    static readonly Color Bad = Color.FromArgb(255, 122, 122);
    static readonly Color BoxBg = Color.FromArgb(44, 46, 55);
    static readonly SolidBrush BBox = new SolidBrush(BoxBg);
    static readonly SolidBrush BHover = new SolidBrush(Color.FromArgb(40, 42, 50));
    static readonly SolidBrush BAccent = new SolidBrush(Accent);
    static readonly SolidBrush BRed = new SolidBrush(Color.FromArgb(229, 72, 77));
    static readonly SolidBrush BBtn = new SolidBrush(Color.FromArgb(58, 60, 70));
    static readonly SolidBrush BThumb = new SolidBrush(Color.FromArgb(50, 52, 62));
    static readonly Pen PLine = new Pen(Color.FromArgb(45, 47, 56));

    const string RegPath = @"Software\LinkDropWidget";
    const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static readonly string[] Tabs = { "msg", "clip", "img", "file" };
    static readonly string[] TabNames = { "Messages", "Clipboard", "Images", "Files" };
    const int FilesTab = 3;
    const long MaxFile = 25L * 1024 * 1024;   // same limits as the server
    const int PartSize = 1900000;

    float s;
    int pad, rowH, headH, footH, btnSz, W;
    Font fName, fSmall, fHead, fIcon, fIconSm;
    TextBox compose;
    NotifyIcon tray; Icon trayIcon; bool startHidden;
    System.Windows.Forms.Timer timer;
    int ticks;

    // settings
    int maxRows = 8, tab;
    bool onTop;
    bool compact, hoverCompress;   // compressed: narrow, 5 one-line rows, tab icons, no compose / footer
    const int CompactRows = 5;
    int Rows { get { return compact ? CompactRows : maxRows; } }
    static readonly string[] TabGlyphs = { "", "", "", "" };

    // ---- data (UI thread) ----
    List<Item> server = new List<Item>();          // last snapshot from the server
    readonly List<Item> shown = new List<Item>(16);
    int matches, scroll;
    bool haveSnapshot;
    DateTime lastSync = DateTime.MinValue;
    string syncState = "starting";                  // synced | syncing | offline | signin | nosetup
    readonly Dictionary<string, Bitmap> thumbs = new Dictionary<string, Bitmap>();
    long selfBytes;

    // ---- shared with the worker thread (lock gate) ----
    readonly object gate = new object();
    readonly List<Op> outbox = new List<Op>();
    readonly HashSet<string> thumbWanted = new HashSet<string>();
    string copyImageId;
    readonly List<KeyValuePair<Item, bool>> fileWanted = new List<KeyValuePair<Item, bool>>(); // file to download, true = show in folder
    bool wantRefresh;
    readonly AutoResetEvent wake = new AutoResetEvent(false);
    volatile bool closing;
    Thread worker;

    // ---- config (read from the LinkDrop app) ----
    string serverUrl, pass, device;
    static readonly string AppDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LinkDropWidget");
    static readonly string OutboxDir = Path.Combine(AppDir, "outbox");
    static readonly string ThumbDir = Path.Combine(AppDir, "thumbs");
    // LINKDROP_WIDGET_CONFIG points the widget at another config (used for tests against `wrangler dev`)
    static readonly string ConfigFile = Environment.GetEnvironmentVariable("LINKDROP_WIDGET_CONFIG") ??
        Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "app.linkdrop.desktop"), "config.json");

    // ---- interaction ----
    int hover = -1, hoverPart;      // hoverPart: 0 row, 1 open, 2 pin, 3 delete
    int hoverTab = -1; bool hoverPin, hoverRefresh, hoverSend, hoverFoot;
    string armedDel; DateTime armedUntil;
    string status; DateTime statusUntil; bool statusBad;
    Point pressAt; bool pressed; int pressRow = -1;

    int S(int v) { return (int)Math.Round(v * s); }

    public Widget()
    {
        Text = "LinkDrop Widget";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        MaximizeBox = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Bg;
        Opacity = 0.96;
        AllowDrop = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);

        using (Graphics g = CreateGraphics()) s = g.DpiX / 96f;
        pad = S(12); rowH = S(44); headH = S(104); W = S(310); footH = S(32); btnSz = S(22);
        fName = new Font("Segoe UI", 9f);
        fSmall = new Font("Segoe UI", 8f);
        fHead = new Font("Segoe UI Semibold", 10f);
        fIcon = new Font("Segoe Fluent Icons", 10f);
        if (fIcon.Name != "Segoe Fluent Icons") { fIcon.Dispose(); fIcon = new Font("Segoe MDL2 Assets", 10f); }
        fIconSm = new Font(fIcon.FontFamily, 8.5f);

        // compose box: the only child control
        compose = new TextBox();
        compose.Multiline = true; compose.AcceptsReturn = true; compose.WordWrap = false;
        compose.BorderStyle = BorderStyle.None;
        compose.BackColor = BoxBg; compose.ForeColor = Fg; compose.Font = fName;
        Rectangle cr = ComposeRect();
        int lh = TextRenderer.MeasureText("Ag", fName).Height;
        compose.SetBounds(cr.X + S(10), cr.Y + (cr.Height - lh) / 2, SendRect().Left - S(6) - cr.X - S(10), lh);
        compose.KeyDown += ComposeKeyDown;
        compose.AllowDrop = true;
        compose.DragEnter += delegate (object o, DragEventArgs de) { OnDragEnter(de); };
        compose.DragDrop += delegate (object o, DragEventArgs de) { OnDragDrop(de); };
        compose.TextChanged += delegate { Invalidate(SendRect()); };
        Controls.Add(compose);

        Directory.CreateDirectory(OutboxDir);
        Directory.CreateDirectory(ThumbDir);
        LoadSettings();
        compose.Visible = !compact;
        TopMost = onTop;
        ReadConfig();
        LoadOutbox();
        Rebuild();
        FitHeight();

        timer = new System.Windows.Forms.Timer();
        timer.Interval = 30000;
        timer.Tick += delegate
        {
            ticks++;
            if (!Visible) return;              // hidden: no polling at all
            if (ticks % 2 == 0) RequestRefresh(); // every 60 s, like the LinkDrop page
            ReadSelf();
            ExpireFlags();
            Invalidate();                       // refresh the "5m" labels
        };
        timer.Start();
        CreateTray();
    }

    protected override CreateParams CreateParams
    {
        get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x80; /* WS_EX_TOOLWINDOW */ return cp; }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int round = 2;
        try { Native.DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch { }
        Native.AddClipboardFormatListener(Handle);
        // the worker posts results back with BeginInvoke, so it starts once the window handle exists
        if (worker == null)
        {
            worker = new Thread(WorkerLoop);
            worker.IsBackground = true;
            worker.SetApartmentState(ApartmentState.STA); // image decoding (WIC) is happiest on STA
            worker.Start();
            RequestRefresh();
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        ActiveControl = null;
        Native.SendMessage(compose.Handle, 0x1501 /* EM_SETCUEBANNER */, (IntPtr)1, "Type or paste, Enter sends");
        ReadSelf();
        BeginInvoke((MethodInvoker)Trim);
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        // like the page: refresh when you come back to it (at most every 10 s)
        if ((DateTime.Now - lastSync).TotalSeconds > 10) RequestRefresh();
    }

    static void Trim()
    {
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Native.SetProcessWorkingSetSize(Native.GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1));
    }

    // the widget's own private working set (same number Task Manager shows)
    void ReadSelf()
    {
        int len = 1 << 19, ret, st;
        IntPtr buf = Marshal.AllocHGlobal(len);
        try
        {
            while ((st = Native.NtQuerySystemInformation(5, buf, len, out ret)) == unchecked((int)0xC0000004))
            {
                Marshal.FreeHGlobal(buf); len = Math.Max(ret + 65536, len * 2); buf = Marshal.AllocHGlobal(len);
            }
            if (st != 0) return;
            int me = Native.GetCurrentProcessId();
            long off = 0;
            while (true)
            {
                IntPtr p = new IntPtr(buf.ToInt64() + off);
                if ((int)Marshal.ReadInt64(p, 80) == me) { selfBytes = Marshal.ReadInt64(p, 8); return; }
                int next = Marshal.ReadInt32(p, 0);
                if (next == 0) return;
                off += next;
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    // ------------------------------------------------------------------ config
    // The widget keeps its own sign-in: server and device name in the registry, the passphrase
    // encrypted with Windows DPAPI (only this Windows user on this PC can decrypt it).
    // On first start it imports the LinkDrop app's sign-in once, if that app was ever set up here.
    static readonly bool TestConfig = Environment.GetEnvironmentVariable("LINKDROP_WIDGET_CONFIG") != null;
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LinkDropWidget.v1");

    void ReadConfig()
    {
        serverUrl = pass = null;
        if (TestConfig || ImportFile(ConfigFile, false))
        {
            if (TestConfig) ImportFile(ConfigFile, true);
            if (serverUrl == null) syncState = "nosetup";
            return;
        }
        try
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegPath))
            {
                byte[] enc = k == null ? null : k.GetValue("Pass") as byte[];
                if (enc != null)
                {
                    serverUrl = (k.GetValue("Server") as string ?? "").TrimEnd('/');
                    device = k.GetValue("Device") as string;
                    pass = Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(
                        enc, Entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser));
                }
            }
        }
        catch { serverUrl = pass = null; }
        if (string.IsNullOrEmpty(serverUrl) || string.IsNullOrEmpty(pass)) { serverUrl = pass = null; syncState = "nosetup"; }
        if (string.IsNullOrEmpty(device)) device = Environment.MachineName;
    }

    // test mode: read the given JSON every time; normal mode: import the app's config once
    bool ImportFile(string file, bool apply)
    {
        if (!apply)
        {
            // only import when the widget has no sign-in of its own yet
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegPath))
                if (k != null && k.GetValue("Pass") != null) return false;
            if (!File.Exists(file)) return false;
        }
        try
        {
            Dictionary<string, object> d = (Dictionary<string, object>)Json.Parse(File.ReadAllText(file, Encoding.UTF8));
            string sv = Json.S(d, "server").TrimEnd('/'), ps = Json.S(d, "pass"), dv = Json.S(d, "device");
            if (sv.Length == 0 || ps.Length == 0) return false;
            if (apply) { serverUrl = sv; pass = ps; device = dv.Length > 0 ? dv : Environment.MachineName; return true; }
            SaveSignIn(sv, ps, dv);
            serverUrl = sv; pass = ps; device = dv.Length > 0 ? dv : Environment.MachineName;
            return true;
        }
        catch { return false; }
    }

    static void SaveSignIn(string server, string passphrase, string dev)
    {
        byte[] enc = System.Security.Cryptography.ProtectedData.Protect(Encoding.UTF8.GetBytes(passphrase), Entropy,
            System.Security.Cryptography.DataProtectionScope.CurrentUser);
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RegPath))
        {
            k.SetValue("Server", server);
            k.SetValue("Device", dev ?? "");
            k.SetValue("Pass", enc, RegistryValueKind.Binary);
        }
    }

    void SignOut()
    {
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RegPath)) k.DeleteValue("Pass", false);
        serverUrl = pass = null; syncState = "nosetup";
        server = new List<Item>(); haveSnapshot = false;
        Rebuild(); FitHeight(); Invalidate();
    }

    // a small sign-in window, created only when needed
    void ShowSignIn()
    {
        // test mode shows the window but never reads or saves the real sign-in
        string curServer = "", curDevice = Environment.MachineName;
        using (RegistryKey k = TestConfig ? null : Registry.CurrentUser.OpenSubKey(RegPath))
            if (k != null)
            {
                curServer = k.GetValue("Server") as string ?? curServer;
                string dv = k.GetValue("Device") as string;
                if (!string.IsNullOrEmpty(dv)) curDevice = dv;
            }
        using (Form f = new Form())
        {
            f.Text = "Sign in to LinkDrop";
            f.FormBorderStyle = FormBorderStyle.FixedDialog; f.MaximizeBox = f.MinimizeBox = false;
            f.StartPosition = FormStartPosition.CenterScreen; f.TopMost = true;
            f.Font = fName; f.BackColor = Bg; f.ForeColor = Fg;
            f.AutoScaleMode = AutoScaleMode.Dpi;
            f.ClientSize = new Size(S(340), S(330));
            // new users don't have a server yet: the guide explains how to make one (free)
            LinkLabel setup = new LinkLabel(); setup.AutoSize = false; setup.SetBounds(S(16), S(10), S(308), S(36));
            setup.Text = "New here? First set up your own free server.\nShow me how (about 5 minutes)";
            setup.LinkArea = new LinkArea(setup.Text.IndexOf('\n') + 1, setup.Text.Length - setup.Text.IndexOf('\n') - 1);
            setup.ForeColor = Dim; setup.LinkColor = setup.ActiveLinkColor = setup.VisitedLinkColor = Accent;
            setup.LinkClicked += delegate { OpenUrl(GuideUrl + "#1-set-up-your-linkdrop-server-one-time"); };
            f.Controls.Add(setup);
            TextBox[] box = new TextBox[3];
            string[] labels = { "Server address", "Passphrase", "Name for this PC" };
            string[] hints = {
                "Like https://linkdrop.yourname.workers.dev",
                "The one you chose when you set up your server",
                "Any name, so your other devices know it came from here" };
            string[] values = { curServer, "", curDevice };
            int top = S(56);
            for (int i = 0; i < 3; i++)
            {
                Label l = new Label(); l.Text = labels[i]; l.ForeColor = Fg; l.AutoSize = true;
                l.Location = new Point(S(16), top + i * S(68));
                TextBox t = new TextBox(); t.Text = values[i]; t.BackColor = BoxBg; t.ForeColor = Fg; t.BorderStyle = BorderStyle.FixedSingle;
                t.SetBounds(S(16), top + S(18) + i * S(68), S(308), S(24));
                if (i == 1) t.UseSystemPasswordChar = true;
                Label h = new Label(); h.Text = hints[i]; h.ForeColor = Dim; h.AutoSize = false; h.Font = fSmall;
                h.SetBounds(S(16), top + S(44) + i * S(68), S(308), S(16));
                f.Controls.Add(l); f.Controls.Add(t); f.Controls.Add(h); box[i] = t;
            }
            Label msg = new Label(); msg.ForeColor = Bad; msg.AutoSize = false; msg.SetBounds(S(16), S(262), S(210), S(32));
            Button ok = new Button(); ok.Text = "Sign in"; ok.FlatStyle = FlatStyle.Flat; ok.BackColor = Accent; ok.ForeColor = Bg;
            ok.SetBounds(S(236), S(264), S(88), S(28));
            LinkLabel help = new LinkLabel(); help.Text = "Help with signing in"; help.AutoSize = true;
            help.Location = new Point(S(16), S(304)); help.Font = fSmall;
            help.LinkColor = help.ActiveLinkColor = help.VisitedLinkColor = Accent;
            help.LinkClicked += delegate { OpenUrl(GuideUrl + "#3-sign-in"); };
            f.Controls.Add(msg); f.Controls.Add(ok); f.Controls.Add(help);
            f.AcceptButton = ok;
            f.Shown += delegate { (box[0].Text.Length == 0 ? box[0] : box[1]).Focus(); };
            ok.Click += delegate
            {
                string sv = box[0].Text.Trim().TrimEnd('/'), ps = box[1].Text, dv = box[2].Text.Trim();
                if (!sv.StartsWith("https://") && !sv.StartsWith("http://127.0.0.1") && !sv.StartsWith("http://localhost"))
                { msg.Text = sv.Length == 0 ? "Enter your server address" : "The address must start with https://"; return; }
                if (ps.Length == 0) { msg.Text = "Enter your passphrase"; return; }
                msg.ForeColor = Dim; msg.Text = "Checking..."; msg.Refresh();
                string err = CheckSignIn(sv, ps);
                if (err != null) { msg.ForeColor = Bad; msg.Text = err; return; }
                if (!TestConfig) SaveSignIn(sv, ps, dv);
                f.DialogResult = DialogResult.OK;
            };
            if (f.ShowDialog(this) == DialogResult.OK)
            {
                ReadConfig();
                syncState = "starting";
                RequestRefresh();
                Invalidate();
            }
        }
        BeginInvoke((MethodInvoker)Trim);
    }

    static string CheckSignIn(string sv, string ps)
    {
        try
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            HttpWebRequest r = (HttpWebRequest)WebRequest.Create(sv + "/api/items?since=-1");
            r.Timeout = 15000;
            r.Headers["Authorization"] = "Bearer " + ps;
            using (r.GetResponse()) { }
            return null;
        }
        catch (WebException ex)
        {
            HttpWebResponse resp = ex.Response as HttpWebResponse;
            if (resp != null && resp.StatusCode == HttpStatusCode.Unauthorized) return "Wrong passphrase – check capitals and spaces";
            if (resp != null && resp.StatusCode == HttpStatusCode.NotFound) return "That address isn't a LinkDrop server";
            return resp != null ? "Server error " + (int)resp.StatusCode + " – try again later"
                                : "Can't reach that address – check it and your internet";
        }
        catch (Exception ex) { return ex.Message; }
    }

    // ------------------------------------------------------------------ outbox
    void LoadOutbox()
    {
        try
        {
            string[] files = Directory.GetFiles(OutboxDir, "*.op");
            Array.Sort(files, StringComparer.Ordinal);
            foreach (string f in files)
            {
                try { lock (gate) outbox.Add(Op.FromJson(File.ReadAllText(f, Encoding.UTF8), f)); }
                catch { try { File.Delete(f); } catch { } }
            }
        }
        catch { }
    }

    static string NewId()
    {
        // same shape as the page's ids: base36 time + random
        long t = DateTimeOffsetNowMs();
        const string a = "0123456789abcdefghijklmnopqrstuvwxyz";
        StringBuilder sb = new StringBuilder();
        while (t > 0) { sb.Insert(0, a[(int)(t % 36)]); t /= 36; }
        sb.Append('-');
        byte[] r = Guid.NewGuid().ToByteArray();
        for (int i = 0; i < 6; i++) sb.Append(a[r[i] % 36]);
        return sb.ToString();
    }

    static long DateTimeOffsetNowMs() { return (DateTime.UtcNow.Ticks - 621355968000000000L) / 10000; }

    // saves the op to disk first, then hands it to the uploader
    void Queue(Op op)
    {
        try
        {
            if (op.File == null) op.File = Path.Combine(OutboxDir, DateTime.UtcNow.Ticks.ToString("D20") + "-" + op.Id + ".op");
            File.WriteAllText(op.File, op.ToJson(), new UTF8Encoding(false));
        }
        catch { }
        lock (gate) outbox.Add(op);
        wake.Set();
        Rebuild(); FitHeight(); Invalidate();
    }

    void SendText(string text)
    {
        if (text == null || text.Trim().Length == 0) return;
        if (text.Length > 20000) { Say("Text is over 20,000 characters", true); return; }
        Op op = new Op(); op.Type = "msg"; op.Id = NewId(); op.Text = text; op.Ts = DateTimeOffsetNowMs();
        tab = 0; scroll = 0; SaveSettings();
        Queue(op);
        Say("Sending...", false);
    }

    // Shrinks an image like the desktop app does (JPEG, at most 2560 px and 1.8 MB, plus a 320 px thumb)
    // on a pool thread, then queues it. Takes ownership of img.
    void SendImage(Image img, string name) { SendImage(img, name, true); }

    void SendImage(Image img, string name, bool fromUser)
    {
        Say("Preparing image...", false);
        ThreadPool.QueueUserWorkItem(delegate
        {
            string err = null; Op op = null;
            try
            {
                op = new Op(); op.Type = "img"; op.Id = NewId(); op.Ts = DateTimeOffsetNowMs(); op.Name = name ?? "";
                op.File = Path.Combine(OutboxDir, DateTime.UtcNow.Ticks.ToString("D20") + "-" + op.Id + ".op");
                op.W = img.Width; op.H = img.Height;
                byte[] full = null;
                int max = 2560;
                for (int attempt = 0; attempt < 6 && full == null; attempt++)
                {
                    long q = attempt < 3 ? 85 - attempt * 10 : 60;
                    byte[] b = EncodeJpeg(img, max, q);
                    if (b.Length <= 1800000) full = b;
                    else if (attempt >= 2) max = max * 3 / 4;
                }
                if (full == null) throw new Exception("image is too large");
                byte[] thumb = EncodeJpeg(img, 320, 75);
                File.WriteAllBytes(op.FullPath, full);
                File.WriteAllBytes(op.ThumbPath, thumb);
                if (img.Width > 2560 || img.Height > 2560)
                {
                    double k = 2560.0 / Math.Max(img.Width, img.Height);
                    op.W = (long)Math.Round(img.Width * k); op.H = (long)Math.Round(img.Height * k);
                }
            }
            catch (Exception ex) { err = ex.Message; }
            finally { img.Dispose(); }
            try
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    if (err != null) { if (fromUser) Say("Image not sent: " + err, true); return; }
                    if (fromUser) { tab = 2; scroll = 0; SaveSettings(); }
                    Queue(op);
                    Say(fromUser ? "Sending image..." : "Image copy saved", false);
                    Trim();
                });
            }
            catch { }
        });
    }

    static ImageCodecInfo jpegCodec;
    static byte[] EncodeJpeg(Image img, int max, long quality)
    {
        double k = Math.Min(1.0, (double)max / Math.Max(img.Width, img.Height));
        int w = Math.Max(1, (int)Math.Round(img.Width * k)), h = Math.Max(1, (int)Math.Round(img.Height * k));
        if (jpegCodec == null)
            foreach (ImageCodecInfo c in ImageCodecInfo.GetImageEncoders()) if (c.MimeType == "image/jpeg") jpegCodec = c;
        using (Bitmap b = new Bitmap(w, h, PixelFormat.Format24bppRgb))
        {
            using (Graphics g = Graphics.FromImage(b))
            {
                g.Clear(Color.White); // transparent PNGs become white, not black
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(img, 0, 0, w, h);
            }
            using (MemoryStream ms = new MemoryStream())
            using (EncoderParameters ep = new EncoderParameters(1))
            {
                ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                b.Save(ms, jpegCodec, ep);
                return ms.ToArray();
            }
        }
    }

    // files that waited for a server update are tried again
    void RetryWaiting()
    {
        lock (gate) foreach (Op o in outbox) o.Waiting = false;
    }

    void TogglePinItem(Item it)
    {
        Op op = new Op(); op.Type = "pin"; op.Id = it.Id; op.Pinned = !it.Pinned; op.Ts = DateTimeOffsetNowMs();
        Queue(op);
    }

    void DeleteItem(Item it)
    {
        // an item that never reached the server: just drop it from the outbox
        lock (gate)
        {
            Op mine = outbox.Find(delegate (Op o) { return o.Id == it.Id && o.Type != "pin" && o.Type != "del"; });
            if (mine != null && (outbox.IndexOf(mine) > 0 || mine.Waiting)) { outbox.Remove(mine); mine.DeleteFiles(); mine = null; it = null; }
        }
        if (it == null) { Rebuild(); FitHeight(); Invalidate(); return; }
        Op op = new Op(); op.Type = "del"; op.Id = it.Id; op.Ts = DateTimeOffsetNowMs();
        Queue(op);
        Say("Deleted", false);
    }

    // ------------------------------------------------------------------ worker thread (all network I/O)
    void RequestRefresh()
    {
        lock (gate) wantRefresh = true;
        wake.Set();
    }

    long ver = -1; // worker thread only

    void WorkerLoop()
    {
        ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
        int backoff = 0;
        while (!closing)
        {
            wake.WaitOne(backoff > 0 ? backoff * 1000 : Timeout.Infinite);
            if (closing) break;
            if (serverUrl == null) { Post(delegate { ReadConfig(); if (serverUrl != null) RequestRefresh(); Invalidate(); }); continue; }
            try
            {
                bool any;
                lock (gate) any = outbox.Count > 0 || wantRefresh;
                if (any) Post(delegate { syncState = "syncing"; Invalidate(); });

                // 1) upload the outbox, oldest first
                while (!closing)
                {
                    Op op;
                    lock (gate) op = outbox.Find(delegate (Op o) { return !o.Waiting; });
                    if (op == null) break;
                    string snap = null;
                    try { snap = Send(op); }
                    catch (ServerTooOld)
                    {
                        // keep the file; try again after a refresh (or a restart) once the server is updated
                        op.Waiting = true;
                        Post(delegate { Say("Update your server for files", true); Invalidate(); });
                        continue;
                    }
                    catch (ApiError ex)
                    {
                        if (ex.Status == 401 || ex.Status >= 500) throw;
                        string what = ex.Status == 413 ? "That file is too large (up to 25 MB)"
                                    : ex.Status == 409 ? "File storage is full – unpin some files"
                                    : "Server refused an item: " + ex.Message;
                        Post(delegate { Say(what, true); }); // 4xx: dropping it is the only way forward
                    }
                    lock (gate) outbox.Remove(op);
                    op.DeleteFiles();
                    if (snap != null) Snapshot(snap);
                }

                // 2) refresh the lists
                bool refresh;
                lock (gate) { refresh = wantRefresh; wantRefresh = false; }
                if (refresh)
                {
                    try { Snapshot(Api("GET", "/api/items" + (ver >= 0 ? "?since=" + ver : ""), null, null)); }
                    catch { lock (gate) wantRefresh = true; throw; }
                }

                // 3) thumbnails the UI asked for
                while (!closing)
                {
                    string id = null;
                    lock (gate) foreach (string t in thumbWanted) { id = t; break; }
                    if (id == null) break;
                    try { SaveThumb(id, ApiBytes("/api/images/" + id + "/thumb")); }
                    catch (ApiError ex) { if (ex.Status == 401 || ex.Status >= 500) throw; }
                    lock (gate) thumbWanted.Remove(id);
                    string done = id;
                    Post(delegate { LoadThumb(done); Invalidate(); });
                }

                // 4) a full image to put on the clipboard
                string cid;
                lock (gate) { cid = copyImageId; copyImageId = null; }
                if (cid != null)
                {
                    try
                    {
                        Bitmap bmp = Decode(ApiBytes("/api/images/" + cid + "/full"));
                        Post(delegate { CopyImage(bmp); });
                    }
                    catch (ApiError ex)
                    {
                        if (ex.Status == 401 || ex.Status >= 500) throw;
                        Post(delegate { Say("That image is gone from the server", true); RequestRefresh(); });
                    }
                }

                // 5) files to download (and open, or show in their folder)
                while (!closing)
                {
                    KeyValuePair<Item, bool> want;
                    lock (gate) { if (fileWanted.Count == 0) break; want = fileWanted[0]; }
                    string path = null, err = null;
                    try { path = SavePathFor(want.Key); if (path == null) err = "Can't find the Downloads folder"; else if (!File.Exists(path)) DownloadFile(want.Key, path); }
                    catch (ApiError ex)
                    {
                        if (ex.Status == 401 || ex.Status >= 500) { lock (gate) fileWanted.RemoveAt(0); throw; }
                        err = ex.Status == 404 ? "That file is gone from the server" : "Download failed: " + ex.Message;
                    }
                    catch (IOException ex) { err = "Could not save the file: " + ex.Message; }
                    catch (UnauthorizedAccessException) { err = "Could not save the file (no permission)"; }
                    lock (gate) fileWanted.RemoveAt(0);
                    bool reveal = want.Value;
                    if (err != null) { string e2 = err; Post(delegate { Say(e2, true); RequestRefresh(); }); }
                    else { string p2 = path; Post(delegate { OpenSaved(p2, reveal); }); }
                }

                backoff = 0;
                Post(delegate { syncState = "synced"; lastSync = DateTime.Now; Invalidate(); });
            }
            catch (ApiError ex)
            {
                if (ex.Status == 401)
                {
                    backoff = 0;
                    Post(delegate { ReadConfig(); syncState = "signin"; Invalidate(); });
                }
                else { backoff = backoff == 0 ? 5 : Math.Min(300, backoff * 2); Post(delegate { syncState = "offline"; Invalidate(); }); }
            }
            catch (Exception)
            {
                // no network, DNS, timeout...: try again in 5 s, 10 s, ... up to 5 min
                backoff = backoff == 0 ? 5 : Math.Min(300, backoff * 2);
                Post(delegate { syncState = "offline"; Invalidate(); });
            }
            Trim();
        }
    }

    void Post(MethodInvoker m)
    {
        if (closing || !IsHandleCreated) return;
        try { BeginInvoke(m); } catch { }
    }

    string Send(Op op)
    {
        switch (op.Type)
        {
            case "msg":
            case "clip":
                return Api("POST", "/api/items", "{\"id\":" + Json.Esc(op.Id) + ",\"kind\":" + Json.Esc(op.Type) + ",\"text\":" + Json.Esc(op.Text) +
                           ",\"ts\":" + op.Ts + ",\"device\":" + Json.Esc(device) + "}", null);
            case "pin":
                return Api("PATCH", "/api/items/" + op.Id, "{\"pinned\":" + (op.Pinned ? "true" : "false") + "}", null);
            case "del":
                return Api("DELETE", "/api/items/" + op.Id, null, null);
            case "img":
                if (!File.Exists(op.FullPath) || !File.Exists(op.ThumbPath)) return null;
                return UploadImage(op);
            case "file":
                if (!File.Exists(op.FullPath)) return null;
                return UploadFile(op);
        }
        return null;
    }

    // A file goes up in pieces of 1.9 MB (the server's database row limit), then one "finish" call.
    string UploadFile(Op op)
    {
        long size = new FileInfo(op.FullPath).Length;
        int parts = (int)((size + PartSize - 1) / PartSize);
        byte[] buf = new byte[Math.Min(size, PartSize)];
        using (FileStream fs = new FileStream(op.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            for (int n = 0; n < parts && !closing; n++)
            {
                int len = (int)Math.Min(PartSize, size - (long)n * PartSize), got = 0;
                while (got < len) { int k = fs.Read(buf, got, len - got); if (k <= 0) throw new IOException("file changed"); got += k; }
                HttpWebRequest r = NewRequest("POST", "/api/files/" + op.Id + "/parts/" + n, 120000);
                r.ContentType = "application/octet-stream";
                r.ContentLength = len;
                using (Stream st = r.GetRequestStream()) st.Write(buf, 0, len);
                try { ReadText(r); }
                catch (ApiError ex) { if (ex.Status == 404) throw new ServerTooOld(); throw; }
                int done = n + 1;
                if (parts > 1) Post(delegate { Say("Sending " + op.Name + " " + (done * 100 / parts) + "%", false); });
            }
        }
        return Api("POST", "/api/files/" + op.Id, "{\"name\":" + Json.Esc(op.Name) + ",\"size\":" + size + ",\"mime\":" + Json.Esc(op.Mime ?? "") +
                   ",\"parts\":" + parts + ",\"ts\":" + op.Ts + ",\"device\":" + Json.Esc(device) + "}", null);
    }

    // worker thread: downloads a file to Downloads\LinkDrop (a ".part" file until it is complete)
    void DownloadFile(Item it, string path)
    {
        string tmp = path + ".part";
        HttpWebRequest r = NewRequest("GET", "/api/files/" + it.Id, 120000);
        try
        {
            using (HttpWebResponse resp = (HttpWebResponse)r.GetResponse())
            using (Stream st = resp.GetResponseStream())
            using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            {
                byte[] buf = new byte[81920]; int n; long total = 0;
                while ((n = st.Read(buf, 0, buf.Length)) > 0) { fs.Write(buf, 0, n); total += n; if (total > MaxFile) throw new IOException("too large"); }
            }
        }
        catch (WebException ex)
        {
            try { File.Delete(tmp); } catch { }
            HttpWebResponse resp = ex.Response as HttpWebResponse;
            if (resp == null) throw;
            int code = (int)resp.StatusCode; resp.Close();
            throw new ApiError(code, "HTTP " + code);
        }
        catch { try { File.Delete(tmp); } catch { } throw; }
        if (File.Exists(path)) File.Delete(path);
        File.Move(tmp, path);
        MarkFromInternet(path);
    }

    // Like a browser download: Windows and Office treat the file as from the internet
    // (Office opens it in Protected View, Windows warns before running it).
    static void MarkFromInternet(string path)
    {
        try
        {
            using (Microsoft.Win32.SafeHandles.SafeFileHandle h = Native.CreateFile(path + ":Zone.Identifier", 0x40000000, 0, IntPtr.Zero, 2, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) return;
                using (FileStream fs = new FileStream(h, FileAccess.Write))
                {
                    byte[] b = Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n");
                    fs.Write(b, 0, b.Length);
                }
            }
        }
        catch { }
    }

    HttpWebRequest NewRequest(string method, string path, int timeoutMs)
    {
        HttpWebRequest r = (HttpWebRequest)WebRequest.Create(serverUrl + path);
        r.Method = method;
        r.Timeout = timeoutMs; r.ReadWriteTimeout = timeoutMs;
        r.Headers["Authorization"] = "Bearer " + pass;
        r.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
        return r;
    }

    string Api(string method, string path, string json, byte[] raw)
    {
        HttpWebRequest r = NewRequest(method, path, 20000);
        byte[] body = json != null ? Encoding.UTF8.GetBytes(json) : raw;
        if (body != null)
        {
            r.ContentType = "application/json";
            r.ContentLength = body.Length;
            using (Stream st = r.GetRequestStream()) st.Write(body, 0, body.Length);
        }
        return ReadText(r);
    }

    static string ReadText(HttpWebRequest r)
    {
        try
        {
            using (HttpWebResponse resp = (HttpWebResponse)r.GetResponse())
            using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return sr.ReadToEnd();
        }
        catch (WebException ex)
        {
            HttpWebResponse resp = ex.Response as HttpWebResponse;
            if (resp == null) throw;
            string msg;
            try { using (StreamReader sr = new StreamReader(resp.GetResponseStream())) msg = sr.ReadToEnd(); } catch { msg = ""; }
            int code = (int)resp.StatusCode;
            resp.Close();
            try { msg = Json.S((Dictionary<string, object>)Json.Parse(msg), "error"); } catch { }
            throw new ApiError(code, msg.Length > 0 ? msg : "HTTP " + code);
        }
    }

    byte[] ApiBytes(string path)
    {
        HttpWebRequest r = NewRequest("GET", path, 60000);
        try
        {
            using (HttpWebResponse resp = (HttpWebResponse)r.GetResponse())
            using (Stream st = resp.GetResponseStream())
            using (MemoryStream ms = new MemoryStream())
            {
                st.CopyTo(ms);
                return ms.ToArray();
            }
        }
        catch (WebException ex)
        {
            HttpWebResponse resp = ex.Response as HttpWebResponse;
            if (resp == null) throw;
            int code = (int)resp.StatusCode; resp.Close();
            throw new ApiError(code, "HTTP " + code);
        }
    }

    string UploadImage(Op op)
    {
        string b = "----LinkDropWidget" + Guid.NewGuid().ToString("N");
        using (MemoryStream ms = new MemoryStream())
        {
            Action<string, string> field = delegate (string n, string v)
            {
                byte[] x = Encoding.UTF8.GetBytes("--" + b + "\r\nContent-Disposition: form-data; name=\"" + n + "\"\r\n\r\n" + v + "\r\n");
                ms.Write(x, 0, x.Length);
            };
            Action<string, string> file = delegate (string n, string path)
            {
                byte[] x = Encoding.UTF8.GetBytes("--" + b + "\r\nContent-Disposition: form-data; name=\"" + n + "\"; filename=\"" + n +
                                                  ".jpg\"\r\nContent-Type: image/jpeg\r\n\r\n");
                ms.Write(x, 0, x.Length);
                byte[] d = File.ReadAllBytes(path);
                ms.Write(d, 0, d.Length);
                ms.Write(new byte[] { 13, 10 }, 0, 2);
            };
            field("id", op.Id);
            field("w", op.W.ToString()); field("h", op.H.ToString());
            field("ts", op.Ts.ToString()); field("device", device);
            field("name", op.Name ?? "");
            file("full", op.FullPath);
            file("thumb", op.ThumbPath);
            byte[] end = Encoding.UTF8.GetBytes("--" + b + "--\r\n");
            ms.Write(end, 0, end.Length);

            HttpWebRequest r = NewRequest("POST", "/api/images", 120000);
            r.ContentType = "multipart/form-data; boundary=" + b;
            r.ContentLength = ms.Length;
            using (Stream st = r.GetRequestStream()) ms.WriteTo(st);
            return ReadText(r);
        }
    }

    // parses a server response on the worker thread, hands the result to the UI
    void Snapshot(string json)
    {
        Dictionary<string, object> d = (Dictionary<string, object>)Json.Parse(json);
        long v = Json.L(d, "ver");
        if (Json.B(d, "unchanged")) { ver = v; return; }
        object o;
        if (!d.TryGetValue("items", out o) || !(o is List<object>)) return;
        List<Item> list = new List<Item>();
        foreach (object x in (List<object>)o)
        {
            Dictionary<string, object> r = x as Dictionary<string, object>;
            if (r == null) continue;
            Item it = new Item();
            it.Id = Json.S(r, "id"); it.Kind = Json.S(r, "kind"); it.Text = Json.S(r, "text"); it.Device = Json.S(r, "device");
            it.Pinned = Json.B(r, "pinned"); it.Ts = Json.L(r, "ts");
            it.W = Json.L(r, "w"); it.H = Json.L(r, "h"); it.Bytes = Json.L(r, "bytes"); it.Mime = Json.S(r, "mime");
            list.Add(it);
        }
        ver = v;
        Post(delegate { server = list; haveSnapshot = true; Rebuild(); FitHeight(); Invalidate(); });
    }

    // ------------------------------------------------------------------ images
    // GDI+ reads JPEG/PNG/GIF/BMP. Phones upload WebP, which only WIC (WPF) can read; WPF is loaded
    // only the first time a WebP shows up.
    static Bitmap Decode(byte[] data)
    {
        if (data == null || data.Length == 0) return null;
        bool webp = data.Length > 12 && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F' &&
                    data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P';
        if (!webp)
        {
            try
            {
                using (MemoryStream ms = new MemoryStream(data))
                using (Image img = Image.FromStream(ms))
                    return new Bitmap(img);
            }
            catch { }
        }
        try { return WicDecode(data); } catch { return null; }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static Bitmap WicDecode(byte[] data)
    {
        using (MemoryStream ms = new MemoryStream(data))
        {
            System.Windows.Media.Imaging.BitmapDecoder dec = System.Windows.Media.Imaging.BitmapDecoder.Create(ms,
                System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            System.Windows.Media.Imaging.PngBitmapEncoder enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(dec.Frames[0]));
            using (MemoryStream png = new MemoryStream())
            {
                enc.Save(png);
                png.Position = 0;
                using (Image img = Image.FromStream(png)) return new Bitmap(img);
            }
        }
    }

    // worker thread: stores a thumbnail on disk as JPEG (so WebP is converted only once)
    static void SaveThumb(string id, byte[] data)
    {
        string path = Path.Combine(ThumbDir, id + ".jpg");
        bool webp = data.Length > 12 && data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P';
        if (!webp) { File.WriteAllBytes(path, data); return; }
        using (Bitmap b = Decode(data))
            if (b != null) File.WriteAllBytes(path, EncodeJpeg(b, 320, 80));
    }

    Size ThumbSize() { return compact ? new Size(S(32), rowH - S(8)) : new Size(S(56), rowH - S(10)); }

    // UI thread: loads a row-sized thumbnail into memory (from the outbox or the disk cache)
    void LoadThumb(string id)
    {
        string path = Path.Combine(ThumbDir, id + ".jpg");
        if (!File.Exists(path))
        {
            lock (gate)
            {
                Op op = outbox.Find(delegate (Op o) { return o.Id == id && o.Type == "img"; });
                if (op != null) path = op.ThumbPath;
            }
        }
        if (!File.Exists(path)) return;
        try
        {
            using (Bitmap src = Decode(File.ReadAllBytes(path)))
            {
                if (src == null) return;
                Size ts = ThumbSize();
                double k = Math.Min((double)ts.Width / src.Width, (double)ts.Height / src.Height);
                int w = Math.Max(1, (int)(src.Width * k)), h = Math.Max(1, (int)(src.Height * k));
                Bitmap b = new Bitmap(w, h);
                using (Graphics g = Graphics.FromImage(b))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(src, 0, 0, w, h);
                }
                Bitmap old;
                if (thumbs.TryGetValue(id, out old)) old.Dispose();
                thumbs[id] = b;
            }
        }
        catch { }
    }

    // ------------------------------------------------------------------ clipboard
    // LinkDrop's clipboard watcher skips anything carrying this format, so copying from the widget
    // never creates a duplicate "clip" item. (It also keeps it out of Win+V history.)
    const string NoMonitor = "ExcludeClipboardContentFromMonitorProcessing";

    void CopyText(Item it)
    {
        try
        {
            DataObject d = new DataObject();
            d.SetData(DataFormats.UnicodeText, it.Text);
            d.SetData(NoMonitor, new MemoryStream(new byte[4]));
            Clipboard.SetDataObject(d, true, 5, 60);
            Say("Copied", false);
        }
        catch { Say("Could not copy (clipboard busy)", true); }
    }

    void CopyImage(Bitmap b)
    {
        if (b == null) { Say("Could not read that image", true); return; }
        try
        {
            DataObject d = new DataObject();
            d.SetData(DataFormats.Bitmap, true, b);
            d.SetData(NoMonitor, new MemoryStream(new byte[4]));
            Clipboard.SetDataObject(d, true, 5, 60);
            Say("Image copied", false);
        }
        catch { Say("Could not copy (clipboard busy)", true); }
        finally { b.Dispose(); BeginInvoke((MethodInvoker)Trim); }
    }

    void CopyItem(Item it)
    {
        if (it.Kind == "file") { GetFile(it, false); return; }
        if (it.Kind != "img") { CopyText(it); return; }
        if (it.Pending) { Say("Still uploading", false); return; }
        lock (gate) copyImageId = it.Id;
        wake.Set();
        Say("Copying image...", false);
    }

    // ------------------------------------------------------------------ files
    // Click a file: download it to Downloads\LinkDrop (once) and open it. reveal = show it in its folder.
    void GetFile(Item it, bool reveal)
    {
        if (it.Pending) { Say("Still uploading", false); return; }
        string path = SavePathFor(it);
        if (path != null && File.Exists(path)) { OpenSaved(path, reveal); return; }
        lock (gate)
        {
            if (fileWanted.Exists(delegate (KeyValuePair<Item, bool> w) { return w.Key.Id == it.Id; })) return;
            fileWanted.Add(new KeyValuePair<Item, bool>(it, reveal));
        }
        wake.Set();
        Say("Downloading " + it.Text + "...", false);
    }

    static string downloadsDir;
    static string DownloadsDir()
    {
        if (downloadsDir != null) return downloadsDir;
        string d = null;
        try
        {
            Guid id = new Guid("374DE290-123F-4565-9164-39C4925E467B"); // FOLDERID_Downloads
            IntPtr p;
            if (Native.SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out p) == 0)
            {
                d = Marshal.PtrToStringUni(p);
                Marshal.FreeCoTaskMem(p);
            }
        }
        catch { }
        if (string.IsNullOrEmpty(d)) d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return downloadsDir = Path.Combine(d, "LinkDrop");
    }

    // Where a file is saved: its own name; if another file already has that name, "name (2).ext", ...
    // A file with the same name and size counts as already downloaded.
    static string SavePathFor(Item it)
    {
        string dir = DownloadsDir();
        Directory.CreateDirectory(dir);
        string name = SafeFileName(it.Text);
        string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
        for (int i = 1; i < 100; i++)
        {
            string p = Path.Combine(dir, i == 1 ? name : stem + " (" + i + ")" + ext);
            if (!File.Exists(p)) return p;
            try { if (new FileInfo(p).Length == it.Bytes) return p; } catch { }
        }
        return Path.Combine(dir, stem + " " + it.Id + ext);
    }

    static string SafeFileName(string s)
    {
        if (string.IsNullOrEmpty(s)) s = "file";
        foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        s = s.Trim().TrimEnd('.');
        if (s.Length == 0) s = "file";
        string stem = Path.GetFileNameWithoutExtension(s).ToUpperInvariant();
        if (Array.IndexOf(new string[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "LPT1", "LPT2", "LPT3" }, stem) >= 0) s = "_" + s;
        if (s.Length > 150) s = s.Substring(0, 150 - Path.GetExtension(s).Length) + Path.GetExtension(s);
        return s;
    }

    // types that can run code: saved, but never opened by a click
    static readonly string[] RunnableExts = { ".exe", ".msi", ".msix", ".appx", ".bat", ".cmd", ".com", ".ps1", ".psm1", ".vbs", ".vbe",
        ".js", ".jse", ".wsf", ".wsh", ".hta", ".scr", ".pif", ".lnk", ".url", ".reg", ".cpl", ".jar", ".dll", ".sys", ".inf", ".application", ".appref-ms", ".iso", ".img", ".vhd", ".vhdx" };

    void OpenSaved(string path, bool reveal)
    {
        bool runnable = Array.IndexOf(RunnableExts, Path.GetExtension(path).ToLowerInvariant()) >= 0;
        try
        {
            if (reveal || runnable)
            {
                Process.Start("explorer.exe", "/select,\"" + path + "\"");
                Say(runnable && !reveal ? "Saved to Downloads\\LinkDrop (not opened: it can run programs)" : "Saved to Downloads\\LinkDrop", false);
            }
            else
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                Say("Opened " + Path.GetFileName(path), false);
            }
        }
        catch (Exception ex) { Say("Could not open: " + ex.Message, true); }
    }

    static readonly string[] ImageExts = { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".tif", ".tiff" };

    static string MimeOf(string name)
    {
        switch (Path.GetExtension(name).ToLowerInvariant())
        {
            case ".pdf": return "application/pdf";
            case ".doc": return "application/msword";
            case ".docx": return "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
            case ".xls": return "application/vnd.ms-excel";
            case ".xlsx": return "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
            case ".ppt": return "application/vnd.ms-powerpoint";
            case ".pptx": return "application/vnd.openxmlformats-officedocument.presentationml.presentation";
            case ".md": return "text/markdown";
            case ".txt": case ".log": return "text/plain";
            case ".csv": return "text/csv";
            case ".json": return "application/json";
            case ".zip": return "application/zip";
            case ".jpg": case ".jpeg": return "image/jpeg";
            case ".png": return "image/png";
            case ".gif": return "image/gif";
            case ".webp": return "image/webp";
            case ".mp3": return "audio/mpeg";
            case ".mp4": return "video/mp4";
        }
        return "application/octet-stream";
    }

    // Dropped or pasted files: pictures go to Images (unless the Files tab is open), the rest to Files.
    void SendFiles(IEnumerable<string> paths)
    {
        int sent = 0, folders = 0;
        bool onFiles = tab == FilesTab; // decided once: sending switches to the Files tab
        foreach (string f in paths)
        {
            if (sent >= 10) { Say("Sent the first 10 files", false); break; }
            if (Directory.Exists(f)) { folders++; continue; }
            if (!onFiles && Array.IndexOf(ImageExts, Path.GetExtension(f).ToLowerInvariant()) >= 0 && TrySendImageFile(f)) { sent++; continue; }
            if (QueueFile(f)) sent++;
        }
        if (sent == 0 && folders > 0) Say("Folders can't be sent – zip it first", true);
    }

    bool QueueFile(string f)
    {
        try
        {
            FileInfo fi = new FileInfo(f);
            if (!fi.Exists) return false;
            if (fi.Length == 0) { Say(fi.Name + " is empty", true); return false; }
            if (fi.Length > MaxFile) { Say("Files can be up to 25 MB (" + fi.Name + " is " + FmtSize(fi.Length) + ")", true); return false; }
            Op op = new Op(); op.Type = "file"; op.Id = NewId(); op.Ts = DateTimeOffsetNowMs();
            op.Name = fi.Name; op.Mime = MimeOf(fi.Name);
            op.File = Path.Combine(OutboxDir, DateTime.UtcNow.Ticks.ToString("D20") + "-" + op.Id + ".op");
            File.Copy(f, op.FullPath, true); // our own copy: sending survives going offline, a restart, or the original moving
            tab = FilesTab; scroll = 0; SaveSettings();
            Queue(op);
            Say("Sending " + fi.Name + "...", false);
            return true;
        }
        catch (Exception ex) { Say("Could not read " + Path.GetFileName(f) + ": " + ex.Message, true); return false; }
    }

    void ChooseFiles()
    {
        using (OpenFileDialog d = new OpenFileDialog())
        {
            d.Title = "Send files to your devices (up to 25 MB each)";
            d.Multiselect = true;
            d.Filter = "All files (*.*)|*.*";
            if (d.ShowDialog(this) == DialogResult.OK) SendFiles(d.FileNames);
        }
    }

    void OpenLink(Item it)
    {
        string u = FirstUrl(it.Text);
        if (u == null) return;
        OpenUrl(u);
    }

    const string GuideUrl = "https://github.com/fahad-poran/LinkDropWidget";

    void OpenUrl(string u)
    {
        try { Process.Start(new ProcessStartInfo(u) { UseShellExecute = true }); }
        catch (Exception ex) { Say("Could not open: " + ex.Message, true); }
    }

    static string FirstUrl(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        foreach (string tok in text.Split(new char[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string t = tok.Trim('"', '\'', '<', '>', '(', ')', ',', ';');
            if (t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || t.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return t;
            if (t.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) return "https://" + t;
        }
        return null;
    }

    // ------------------------------------------------------------------ view model
    // server snapshot + queued changes applied on top (optimistic), filtered to the current tab
    void Rebuild()
    {
        List<Item> view = new List<Item>(server.Count + 4);
        Dictionary<string, Item> byId = new Dictionary<string, Item>();
        foreach (Item it in server)
        {
            Item c = new Item();
            c.Id = it.Id; c.Kind = it.Kind; c.Text = it.Text; c.Device = it.Device; c.Pinned = it.Pinned;
            c.Ts = it.Ts; c.W = it.W; c.H = it.H; c.Bytes = it.Bytes;
            view.Add(c); byId[c.Id] = c;
        }
        lock (gate)
        {
            foreach (Op op in outbox)
            {
                Item it;
                if (op.Type == "msg" || op.Type == "clip" || op.Type == "img" || op.Type == "file")
                {
                    if (byId.ContainsKey(op.Id)) { byId[op.Id].Pending = true; continue; }
                    it = new Item();
                    it.Id = op.Id; it.Kind = op.Type; it.Text = op.Type == "img" || op.Type == "file" ? op.Name : op.Text; it.Device = device;
                    it.Ts = op.Ts; it.W = op.W; it.H = op.H; it.Pending = true; it.Mime = op.Mime;
                    try { if (op.Type == "img" || op.Type == "file") it.Bytes = new FileInfo(op.FullPath).Length; } catch { }
                    view.Add(it); byId[it.Id] = it;
                }
                else if (byId.TryGetValue(op.Id, out it))
                {
                    if (op.Type == "pin") { it.Pinned = op.Pinned; it.Pending = true; }
                    else if (op.Type == "del") { view.Remove(it); byId.Remove(op.Id); }
                }
            }
        }
        // the same text copied again shows once, at the time of the newest copy (the server merges them too)
        Dictionary<string, Item> clipByText = new Dictionary<string, Item>();
        List<Item> merged = new List<Item>(view.Count);
        foreach (Item it in view)
        {
            Item cur;
            if (it.Kind != "clip" || it.Text == null || !clipByText.TryGetValue(it.Text, out cur))
            {
                if (it.Kind == "clip" && it.Text != null) clipByText[it.Text] = it;
                merged.Add(it);
                continue;
            }
            // keep the pinned copy's identity; take the newest time and device
            Item keep = cur, other = it;
            if (it.Pinned && !cur.Pinned) { keep = it; other = cur; merged[merged.IndexOf(cur)] = it; clipByText[it.Text] = it; }
            if (other.Ts > keep.Ts) { keep.Ts = other.Ts; keep.Device = other.Device; }
            keep.Pending |= other.Pending;
        }
        view = merged;

        view.Sort(delegate (Item a, Item b)
        {
            if (a.Pinned != b.Pinned) return a.Pinned ? -1 : 1;
            return b.Ts.CompareTo(a.Ts);
        });

        string kind = Tabs[tab];
        shown.Clear();
        foreach (Item it in view)
            if (it.Kind == kind)
            {
                string t = it.Text ?? "";
                int nl = t.IndexOfAny(new char[] { '\r', '\n' });
                string first = (nl >= 0 ? t.Substring(0, nl) : t).Trim();
                if (first.Length > 300) first = first.Substring(0, 300);
                if (nl >= 0 && first.Length < 300) first += "  ↵";
                it.Line = kind == "img" ? (first.Length > 0 ? first : "Image") : kind == "file" ? (first.Length > 0 ? first : "File") : first;
                it.IsLink = (kind == "msg" || kind == "clip") && FirstUrl(t) != null;
                shown.Add(it);
            }
        matches = shown.Count;
        int rows = Rows;
        scroll = Math.Max(0, Math.Min(scroll, shown.Count - rows));
        if (scroll > 0) shown.RemoveRange(0, scroll);
        if (shown.Count > rows) shown.RemoveRange(rows, shown.Count - rows);

        // keep only the thumbnails on screen in memory; fetch missing ones
        if (kind == "img")
        {
            HashSet<string> keep = new HashSet<string>();
            foreach (Item it in shown)
            {
                keep.Add(it.Id);
                if (thumbs.ContainsKey(it.Id)) continue;
                LoadThumb(it.Id);
                if (!thumbs.ContainsKey(it.Id) && !it.Pending)
                {
                    lock (gate) thumbWanted.Add(it.Id);
                    wake.Set();
                }
            }
            FreeThumbs(keep);
        }
        else FreeThumbs(null);
        ExpireFlags();
    }

    void FreeThumbs(HashSet<string> keep)
    {
        List<string> drop = new List<string>();
        foreach (string k in thumbs.Keys) if (keep == null || !keep.Contains(k)) drop.Add(k);
        foreach (string k in drop) { thumbs[k].Dispose(); thumbs.Remove(k); }
    }

    void ExpireFlags()
    {
        if (armedDel != null && DateTime.Now > armedUntil) armedDel = null;
        if (status != null && DateTime.Now > statusUntil) status = null;
    }

    void Say(string msg, bool bad)
    {
        status = msg; statusBad = bad; statusUntil = DateTime.Now.AddSeconds(bad ? 6 : 3);
        Invalidate();
        // clear it even if nothing else repaints
        System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
        t.Interval = (bad ? 6 : 3) * 1000 + 100;
        t.Tick += delegate { t.Stop(); t.Dispose(); ExpireFlags(); Invalidate(); };
        t.Start();
    }

    void FitHeight()
    {
        int h = headH + Math.Max(shown.Count, 1) * rowH + footH;
        if (ClientSize.Height != h || ClientSize.Width != W) ClientSize = new Size(W, h);
    }

    // ------------------------------------------------------------------ layout
    Rectangle PinRect() { return new Rectangle(W - pad - S(22), S(8), S(22), S(22)); }
    Rectangle CompressRect() { return new Rectangle(PinRect().Left - S(4) - S(22), S(8), S(22), S(22)); }
    Rectangle RefreshRect() { return new Rectangle(CompressRect().Left - S(4) - S(22), S(8), S(22), S(22)); }
    Rectangle TabRect(int i)
    {
        if (compact) return new Rectangle(pad + i * S(30), S(8), S(26), S(22)); // icons in the header line
        int[] ws = { S(70), S(70), S(58), S(40) };
        int x = pad;
        for (int k = 0; k < i; k++) x += ws[k] + S(10);
        return new Rectangle(x, S(38), ws[i], S(22));
    }
    Rectangle ComposeRect() { return compact ? Rectangle.Empty : new Rectangle(pad, S(66), W - 2 * pad, S(28)); }
    Rectangle SendRect()
    {
        if (compact) return Rectangle.Empty;
        Rectangle c = ComposeRect(); return new Rectangle(c.Right - S(28), c.Y + S(2), S(26), c.Height - S(4));
    }

    // sizes for the full and the compressed widget
    void SetDims()
    {
        W = compact ? S(240) : S(310);
        headH = compact ? S(40) : S(104);
        rowH = compact ? S(30) : S(44);
        footH = compact ? 0 : S(32);
    }

    // the compress button: tap = small widget, tap again = full widget
    void ToggleCompress()
    {
        int right = Left + Width;
        compact = !compact;
        SetDims();
        if (compact && compose.Focused) ActiveControl = null;
        compose.Visible = !compact;
        hover = -1; hoverPart = 0; hoverTab = -1; armedDel = null; scroll = 0;
        foreach (Bitmap b in thumbs.Values) b.Dispose(); // thumbnails are made at row size
        thumbs.Clear();
        Rebuild(); FitHeight();
        Left = right - Width; // keep the right edge where it was
        SaveSettings();
        Invalidate();
        BeginInvoke((MethodInvoker)Trim);
    }

    Rectangle FootBtnRect()
    {
        if (compact) return Rectangle.Empty;
        int fy = headH + Math.Max(shown.Count, 1) * rowH;
        int bw = S(92), bh = S(20);
        return new Rectangle(W - pad - bw, fy + (footH - bh) / 2, bw, bh);
    }

    // row buttons, right to left: delete (3), pin (2), open link (1)
    Rectangle PartRect(int row, int part)
    {
        int y = headH + row * rowH + (rowH - btnSz) / 2;
        bool armed = armedDel != null && shown[row].Id == armedDel;
        int delW = armed ? S(40) : btnSz;
        int x = W - pad - delW;
        if (part == 3) return new Rectangle(x, y, delW, btnSz);
        x -= S(2) + btnSz;
        if (part == 2) return new Rectangle(x, y, btnSz, btnSz);
        x -= S(2) + btnSz;
        return new Rectangle(x, y, btnSz, btnSz);
    }

    // the first hover button: open link (links) or show in folder (files); not in the mini view
    bool HasPart1(Item it) { return !compact && (it.IsLink || it.Kind == "file"); }

    int RowAt(Point p)
    {
        if (p.Y < headH) return -1;
        int i = (p.Y - headH) / rowH;
        return i < shown.Count ? i : -1;
    }

    int PartAt(int row, Point p)
    {
        if (row < 0) return 0;
        for (int part = 3; part >= 1; part--)
        {
            if (part == 1 && !HasPart1(shown[row])) continue;
            if (PartRect(row, part).Contains(p)) return part;
        }
        return 0;
    }

    // ------------------------------------------------------------------ paint
    static void RoundFill(Graphics g, Brush b, Rectangle r, int rad)
    {
        if (r.Width <= 0) return;
        rad = Math.Min(rad, Math.Min(r.Width, r.Height) / 2);
        if (rad < 1) { g.FillRectangle(b, r); return; }
        using (GraphicsPath gp = new GraphicsPath())
        {
            int d = rad * 2;
            gp.AddArc(r.X, r.Y, d, d, 180, 90);
            gp.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            gp.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            gp.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            gp.CloseFigure();
            g.FillPath(b, gp);
        }
    }

    static string Ago(long ts)
    {
        double sec = (DateTimeOffsetNowMs() - ts) / 1000.0;
        if (sec < 60) return "now";
        if (sec < 3600) return (int)(sec / 60) + "m";
        if (sec < 86400) return (int)(sec / 3600) + "h";
        return (int)(sec / 86400) + "d";
    }

    static string FmtSize(long b)
    {
        return b >= 1048576 ? (b / 1048576.0).ToString("0.0") + " MB" : Math.Max(1, b / 1024) + " KB";
    }

    const TextFormatFlags L = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine;
    const TextFormatFlags R = TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
    const TextFormatFlags C = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        int w = ClientSize.Width;
        g.Clear(Bg);

        // ---- header: title, sync state, refresh, pin
        if (!compact) TextRenderer.DrawText(g, "LinkDrop", fHead, new Rectangle(pad, S(8), S(90), S(22)), Fg, L);
        Color dot; string st;
        switch (syncState)
        {
            case "synced":
                double sec = (DateTime.Now - lastSync).TotalSeconds;
                st = sec < 60 ? "synced" : "synced " + (sec < 3600 ? (int)(sec / 60) + "m ago" : (int)(sec / 3600) + "h ago");
                dot = Good; break;
            case "syncing": st = "syncing"; dot = Warm; break;
            case "offline": st = "offline"; dot = Bad; break;
            case "signin": st = "password changed"; dot = Bad; break;
            case "nosetup": st = "not signed in"; dot = Bad; break;
            default: st = "connecting"; dot = Warm; break;
        }
        int pendingCount; lock (gate) pendingCount = outbox.Count;
        if (pendingCount > 0 && syncState != "syncing") st = pendingCount + " waiting · " + st;
        Rectangle rr = RefreshRect();
        if (compact)
        {
            // tab icons + sync dot; a short message ("Copied") briefly takes their place
            Rectangle tabsR = new Rectangle(pad, S(8), rr.Left - S(6) - pad, S(22));
            if (status != null)
                TextRenderer.DrawText(g, status, fSmall, tabsR, statusBad ? Bad : Warm, L | TextFormatFlags.EndEllipsis);
            else
            {
                for (int i = 0; i < Tabs.Length; i++)
                {
                    Rectangle t = TabRect(i);
                    bool act = i == tab;
                    if (hoverTab == i && !act) RoundFill(g, BBtn, t, S(4));
                    TextRenderer.DrawText(g, TabGlyphs[i], fIcon, t, act ? Accent : hoverTab == i ? Color.White : Dim, C);
                    if (act) RoundFill(g, BAccent, new Rectangle(t.X + S(5), t.Bottom + S(1), t.Width - S(10), S(2)), S(1));
                }
                using (SolidBrush db = new SolidBrush(dot))
                    g.FillEllipse(db, TabRect(Tabs.Length - 1).Right + S(8), S(8) + S(22) / 2 - S(3), S(6), S(6));
            }
        }
        else
        {
            Rectangle str = new Rectangle(pad + S(80), S(8), rr.Left - S(6) - pad - S(80), S(22));
            int tw = Math.Min(str.Width - S(12), TextRenderer.MeasureText(g, st, fSmall, Size.Empty, TextFormatFlags.NoPadding).Width);
            TextRenderer.DrawText(g, st, fSmall, str, Dim, R | TextFormatFlags.EndEllipsis);
            using (SolidBrush db = new SolidBrush(dot))
                g.FillEllipse(db, str.Right - tw - S(11), S(8) + S(22) / 2 - S(3), S(6), S(6));
        }

        // compress / expand toggle, beside the pin
        Rectangle cpr = CompressRect();
        if (hoverCompress) RoundFill(g, BBtn, cpr, S(4));
        TextRenderer.DrawText(g, compact ? "" : "", fIconSm, cpr, hoverCompress ? Color.White : Dim, C);

        if (hoverRefresh) RoundFill(g, BBtn, rr, S(4));
        TextRenderer.DrawText(g, "", fIconSm, rr, hoverRefresh ? Color.White : Dim, C);
        Rectangle pr = PinRect();
        if (onTop || hoverPin) RoundFill(g, onTop ? BAccent : BBtn, pr, S(4));
        TextRenderer.DrawText(g, onTop ? "" : "", fIcon, pr, onTop ? Bg : hoverPin ? Color.White : Dim, C);

        // ---- tabs (full widget; the compressed one shows icons above)
        for (int i = 0; i < Tabs.Length && !compact; i++)
        {
            Rectangle t = TabRect(i);
            bool act = i == tab;
            TextRenderer.DrawText(g, TabNames[i], act ? fHead : fName, t, act ? Fg : hoverTab == i ? Dim : Faint, L);
            if (act)
            {
                int uw = TextRenderer.MeasureText(g, TabNames[i], fHead, Size.Empty, TextFormatFlags.NoPadding).Width;
                RoundFill(g, BAccent, new Rectangle(t.X, t.Bottom, uw, S(2)), S(1));
            }
        }

        // ---- compose box
        Rectangle cr = ComposeRect();
        RoundFill(g, BBox, cr, S(5));
        Rectangle sr = SendRect();
        bool canSend = compose.Text.Trim().Length > 0;
        if (canSend && hoverSend) RoundFill(g, BAccent, sr, S(4));
        TextRenderer.DrawText(g, "", fIconSm, sr, canSend ? (hoverSend ? Bg : Accent) : Faint, C);

        g.SmoothingMode = SmoothingMode.None;
        g.DrawLine(PLine, 0, headH - S(4), w, headH - S(4));
        g.SmoothingMode = SmoothingMode.AntiAlias;

        // ---- rows
        if (shown.Count == 0)
        {
            string empty = syncState == "nosetup" ? "Click here to sign in"
                : syncState == "signin" ? "Passphrase changed – click to sign in again"
                : !haveSnapshot ? (syncState == "offline" ? "Offline – will retry" : "Loading...")
                : tab == 2 ? "No images yet – paste or drop one"
                : tab == FilesTab ? "No files yet – drop one here (up to 25 MB)" : "Nothing here yet";
            if (syncState == "nosetup" && compact)
                TextRenderer.DrawText(g, empty, fName, new Rectangle(pad, headH, w - 2 * pad, rowH), Accent, L);
            else if (syncState == "nosetup")
            {
                TextRenderer.DrawText(g, empty, fName, new Rectangle(pad, headH + S(4), w - 2 * pad, rowH / 2), Accent, L);
                TextRenderer.DrawText(g, "New here? It also shows how to set up LinkDrop", fSmall,
                    new Rectangle(pad, headH + rowH / 2, w - 2 * pad, rowH / 2 - S(4)), Dim, L);
            }
            else TextRenderer.DrawText(g, empty, fName, new Rectangle(pad, headH, w - 2 * pad, rowH), Dim, L);
        }
        for (int i = 0; i < shown.Count; i++) PaintRow(g, i, w);

        // ---- footer (not in the compressed widget)
        if (compact) return;
        int fy = headH + Math.Max(shown.Count, 1) * rowH;
        g.SmoothingMode = SmoothingMode.None;
        g.DrawLine(PLine, 0, fy, w, fy);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Rectangle fb = FootBtnRect();
        string left = status ?? (matches > Rows ? string.Format("{0}–{1} of {2} · scroll", scroll + 1, scroll + shown.Count, matches)
                                                  : "widget uses " + FmtSize(selfBytes));
        TextRenderer.DrawText(g, left, fSmall, new Rectangle(pad, fy, fb.Left - S(8) - pad, footH),
            status != null ? (statusBad ? Bad : Warm) : Faint, L);
        RoundFill(g, hoverFoot ? BAccent : BBtn, fb, S(4));
        TextRenderer.DrawText(g, tab == FilesTab ? "Send file..." : "Paste image", fSmall, fb, hoverFoot ? Bg : Color.White, C);
    }

    void PaintRow(Graphics g, int i, int w)
    {
        Item it = shown[i];
        int y = headH + i * rowH;
        bool hov = i == hover;
        if (hov) g.FillRectangle(BHover, 0, y, w, rowH);

        int textX;
        if (it.Kind == "img")
        {
            Size ts = ThumbSize();
            Rectangle tr = new Rectangle(pad, y + (rowH - ts.Height) / 2, ts.Width, ts.Height);
            Bitmap b;
            if (thumbs.TryGetValue(it.Id, out b))
                g.DrawImageUnscaled(b, tr.X + (tr.Width - b.Width) / 2, tr.Y + (tr.Height - b.Height) / 2);
            else
            {
                RoundFill(g, BThumb, tr, S(4));
                TextRenderer.DrawText(g, "", fIcon, tr, Faint, C);
            }
            textX = tr.Right + S(10);
        }
        else
        {
            string glyph = it.Kind == "file" ? "" : it.IsLink ? "" : it.Kind == "clip" ? "" : "";
            TextRenderer.DrawText(g, glyph, fIconSm, new Rectangle(pad, y, S(16), rowH), hov ? Accent : Dim, C);
            textX = pad + S(16) + S(10);
        }

        // right side: buttons on hover, otherwise pinned / pending markers
        int right = w - pad;
        if (hov)
        {
            right = (HasPart1(it) ? PartRect(i, 1) : PartRect(i, 2)).Left - S(6);
            if (HasPart1(it)) DrawBtn(g, PartRect(i, 1), it.Kind == "file" ? "" : "", hoverPart == 1, false);
            DrawBtn(g, PartRect(i, 2), it.Pinned ? "" : "", hoverPart == 2, it.Pinned);
            bool armed = armedDel == it.Id;
            Rectangle dr = PartRect(i, 3);
            if (armed)
            {
                RoundFill(g, BRed, dr, S(4));
                TextRenderer.DrawText(g, "Del?", fSmall, dr, Color.White, C);
            }
            else DrawBtn(g, dr, "", hoverPart == 3, false, true);
        }
        else
        {
            if (it.Pending)
            {
                TextRenderer.DrawText(g, "", fIconSm, new Rectangle(right - S(16), y, S(16), rowH), Warm, C);
                right -= S(20);
            }
            if (it.Pinned)
            {
                TextRenderer.DrawText(g, "", fIconSm, new Rectangle(right - S(16), y, S(16), rowH), Accent, C);
                right -= S(20);
            }
        }

        if (compact)
        {
            // one line only: no device / time
            TextRenderer.DrawText(g, it.Line, fName, new Rectangle(textX, y, right - textX, rowH), Fg, L);
            return;
        }
        int line1 = y + S(5), lineH = S(18);
        TextRenderer.DrawText(g, it.Line, fName, new Rectangle(textX, line1, right - textX, lineH), Fg, L);
        string meta = it.Kind == "img"
            ? (it.W > 0 ? it.W + "×" + it.H + " · " : "") + (it.Bytes > 0 ? FmtSize(it.Bytes) + " · " : "") + it.Device + " · " + Ago(it.Ts)
            : it.Kind == "file"
            ? (it.Bytes > 0 ? FmtSize(it.Bytes) + " · " : "") + (string.IsNullOrEmpty(it.Device) ? "" : it.Device + " · ") + Ago(it.Ts)
            : (string.IsNullOrEmpty(it.Device) ? "" : it.Device + " · ") + Ago(it.Ts);
        if (it.Pending) meta = "waiting to upload · " + meta;
        TextRenderer.DrawText(g, meta, fSmall, new Rectangle(textX, line1 + lineH, right - textX, S(16)), Faint, L);
    }

    void DrawBtn(Graphics g, Rectangle r, string glyph, bool hot, bool on, bool danger = false)
    {
        if (hot) RoundFill(g, danger ? BRed : BBtn, r, S(4));
        TextRenderer.DrawText(g, glyph, fIconSm, r, hot ? Color.White : on ? Accent : Dim, C);
    }

    // ------------------------------------------------------------------ input
    void SetTab(int t)
    {
        if (t == tab) return;
        tab = t; scroll = 0; hover = -1; armedDel = null;
        Rebuild(); FitHeight(); Invalidate(); SaveSettings();
        BeginInvoke((MethodInvoker)Trim);
    }

    void SendCompose()
    {
        string t = compose.Text;
        if (t.Trim().Length == 0) return;
        compose.Text = "";
        SendText(t);
    }

    void ComposeKeyDown(object o, KeyEventArgs ke)
    {
        if (ke.KeyCode == Keys.Enter && !ke.Shift) { ke.SuppressKeyPress = true; SendCompose(); }
        else if (ke.KeyCode == Keys.Escape) { ke.SuppressKeyPress = true; compose.Text = ""; ActiveControl = null; }
        else if (ke.KeyData == (Keys.Control | Keys.V) && ClipboardHasImageOnly()) { ke.SuppressKeyPress = true; PasteImage(); }
        else if (ke.KeyData == (Keys.Control | Keys.V) && ClipboardHasFiles()) { ke.SuppressKeyPress = true; PasteImage(); }
    }

    static bool ClipboardHasFiles()
    {
        try { return Clipboard.ContainsFileDropList(); } catch { return false; }
    }

    static bool ClipboardHasImageOnly()
    {
        try { return Clipboard.ContainsImage() && !Clipboard.ContainsText(); } catch { return false; }
    }

    void PasteImage()
    {
        Image img = null;
        try { if (Clipboard.ContainsImage()) img = Clipboard.GetImage(); } catch { }
        if (img == null)
        {
            try
            {
                if (Clipboard.ContainsFileDropList())
                {
                    List<string> files = new List<string>();
                    foreach (string f in Clipboard.GetFileDropList()) files.Add(f);
                    SendFiles(files);
                    return;
                }
            }
            catch { }
            Say(tab == FilesTab ? "Nothing to send – copy a file first" : "No image on the clipboard", true);
            return;
        }
        SendImage(img, "");
    }

    bool TrySendImageFile(string f)
    {
        string ext = Path.GetExtension(f).ToLowerInvariant();
        if (Array.IndexOf(new string[] { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".tif", ".tiff" }, ext) < 0) return false;
        try
        {
            FileInfo fi = new FileInfo(f);
            if (fi.Length > 60L * 1024 * 1024) { Say("Image file is too big", true); return true; }
            Bitmap b = Decode(File.ReadAllBytes(f));
            if (b == null) { Say("Could not read " + fi.Name, true); return true; }
            SendImage(b, Path.GetFileNameWithoutExtension(f));
            return true;
        }
        catch { return false; }
    }

    // A picture dragged from a web page: take the address from the page snippet and download it.
    bool TrySendWebImage(string html)
    {
        System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(html,
            @"<img[^>]*?\ssrc\s*=\s*[""']([^""']+)[""']", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        string src = WebUtility.HtmlDecode(m.Groups[1].Value);
        if (src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            int comma = src.IndexOf(',');
            if (comma < 0 || src.IndexOf(";base64", 0, comma, StringComparison.OrdinalIgnoreCase) < 0) return false;
            Bitmap b = null;
            try { b = Decode(Convert.FromBase64String(src.Substring(comma + 1))); } catch { }
            if (b == null) return false;
            SendImage(b, "");
            return true;
        }
        if (!src.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !src.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return false;
        Say("Downloading image...", false);
        ThreadPool.QueueUserWorkItem(delegate
        {
            Bitmap b = null;
            try
            {
                HttpWebRequest r = (HttpWebRequest)WebRequest.Create(src);
                r.Timeout = 20000; r.ReadWriteTimeout = 20000; r.UserAgent = "Mozilla/5.0";
                using (WebResponse resp = r.GetResponse())
                using (Stream st = resp.GetResponseStream())
                using (MemoryStream ms = new MemoryStream())
                {
                    byte[] buf = new byte[65536]; int n;
                    while ((n = st.Read(buf, 0, buf.Length)) > 0) { ms.Write(buf, 0, n); if (ms.Length > 60L * 1024 * 1024) throw new Exception(); }
                    b = Decode(ms.ToArray());
                }
            }
            catch { }
            try
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    if (b != null) SendImage(b, "");
                    else Say("Could not download that image", true);
                });
            }
            catch { if (b != null) b.Dispose(); }
        });
        return true;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.V) && !compose.Focused)
        {
            string t = null;
            try { if (Clipboard.ContainsText()) t = Clipboard.GetText(); } catch { }
            if (t != null) { compose.Focus(); compose.Text = t; compose.SelectionStart = t.Length; }
            else PasteImage();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnDragEnter(DragEventArgs e)
    {
        base.OnDragEnter(e);
        bool ok;
        try
        {
            ok = e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.Bitmap) ||
                 e.Data.GetDataPresent(DataFormats.UnicodeText) || e.Data.GetDataPresent(DataFormats.Text);
        }
        catch { ok = false; }
        e.Effect = ok ? (e.AllowedEffect & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy : DragDropEffects.Link : DragDropEffects.None;
    }

    protected override void OnDragDrop(DragEventArgs e)
    {
        base.OnDragDrop(e);
        try
        {
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files != null) { Activate(); SendFiles(files); return; }
            Image img = e.Data.GetData(DataFormats.Bitmap) as Image;
            if (img != null) { SendImage(new Bitmap(img), ""); return; }
            // a picture dragged from a browser arrives as a virtual file, not a real one
            if (e.Data.GetDataPresent("FileContents"))
            {
                MemoryStream ms = e.Data.GetData("FileContents") as MemoryStream;
                Bitmap b = ms != null && ms.Length > 0 && ms.Length <= 60L * 1024 * 1024 ? Decode(ms.ToArray()) : null;
                if (b != null) { SendImage(b, ""); return; }
            }
            string html = e.Data.GetData(DataFormats.Html) as string;
            if (html != null && TrySendWebImage(html)) return;
            string t = (e.Data.GetData(DataFormats.UnicodeText) ?? e.Data.GetData(DataFormats.Text)) as string;
            // the mini view has no typing box, so dropped text is sent straight away
            if (!string.IsNullOrEmpty(t) && compact) { SendText(t); return; }
            if (!string.IsNullOrEmpty(t))
            {
                Activate(); compose.Focus();
                compose.Text = t; compose.SelectionStart = t.Length;
                Say("Press Enter to send", false);
            }
        }
        catch { Say("Could not read what was dropped", true); }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (pressed && e.Button == MouseButtons.Left &&
            (Math.Abs(e.X - pressAt.X) > SystemInformation.DragSize.Width || Math.Abs(e.Y - pressAt.Y) > SystemInformation.DragSize.Height))
        {
            pressed = false; pressRow = -1;
            Native.ReleaseCapture();
            Native.SendMessage(Handle, 0xA1 /* WM_NCLBUTTONDOWN */, (IntPtr)2 /* HTCAPTION */, IntPtr.Zero);
            return;
        }
        int r = RowAt(e.Location);
        int part = PartAt(r, e.Location);
        int ht = -1;
        for (int i = 0; i < Tabs.Length; i++) if (TabRect(i).Contains(e.Location)) ht = i;
        bool hp = PinRect().Contains(e.Location), hr = RefreshRect().Contains(e.Location);
        bool hs = SendRect().Contains(e.Location), hf = FootBtnRect().Contains(e.Location);
        bool hk = CompressRect().Contains(e.Location);
        if (hk != hoverCompress) { hoverCompress = hk; Invalidate(); }
        if (r != hover || part != hoverPart || ht != hoverTab || hp != hoverPin || hr != hoverRefresh || hs != hoverSend || hf != hoverFoot)
        {
            hover = r; hoverPart = part; hoverTab = ht; hoverPin = hp; hoverRefresh = hr; hoverSend = hs; hoverFoot = hf;
            Cursor = r >= 0 || (ht >= 0 && ht != tab) || hp || hr || hf || hs || hk ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hover = -1; hoverPart = 0; hoverTab = -1; hoverPin = hoverRefresh = hoverSend = hoverFoot = hoverCompress = false;
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (matches <= Rows) return;
        int old = scroll;
        scroll -= Math.Sign(e.Delta) * 2;
        Rebuild();
        if (scroll != old) { hover = -1; Invalidate(); }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Right) { ShowMenu(e.Location); return; }
        if (e.Button != MouseButtons.Left) return;
        Point p = e.Location;

        if (PinRect().Contains(p)) { TogglePin(); return; }
        if (CompressRect().Contains(p)) { ToggleCompress(); return; }
        if (RefreshRect().Contains(p)) { ReadConfig(); RetryWaiting(); RequestRefresh(); Invalidate(); return; }
        for (int i = 0; i < Tabs.Length; i++) if (TabRect(i).Contains(p)) { SetTab(i); return; }
        if (SendRect().Contains(p)) { SendCompose(); return; }
        if (ComposeRect().Contains(p)) { compose.Focus(); return; }
        if (FootBtnRect().Contains(p)) { if (tab == FilesTab) ChooseFiles(); else PasteImage(); return; }
        if ((syncState == "nosetup" || syncState == "signin") && (p.Y >= headH || p.Y < S(32))) { ShowSignIn(); return; }

        int r = RowAt(p);
        int part = PartAt(r, p);
        if (part != 0)
        {
            Item it = shown[r];
            if (part == 1) { if (it.Kind == "file") GetFile(it, true); else OpenLink(it); }
            else if (part == 2) TogglePinItem(it);
            else if (armedDel == it.Id) { armedDel = null; DeleteItem(it); }
            else { armedDel = it.Id; armedUntil = DateTime.Now.AddSeconds(3); Say("Click again to delete", false); }
            Invalidate();
            return;
        }
        if (armedDel != null) { armedDel = null; Invalidate(); }
        // a row is copied on mouse-up, unless the press turned into dragging the widget
        pressRow = r >= 0 && e.Clicks == 1 ? r : -1;
        pressed = true; pressAt = p;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        bool click = pressed && pressRow >= 0 && pressRow < shown.Count && RowAt(e.Location) == pressRow;
        Item it = click ? shown[pressRow] : null;
        pressed = false; pressRow = -1;
        if (it != null) CopyItem(it);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0xA3 /* WM_NCLBUTTONDBLCLK: never maximize */) return;
        if (m.Msg == 0x031D /* WM_CLIPBOARDUPDATE */) OnClipboardUpdate();
        base.WndProc(ref m);
    }

    protected override void OnResizeEnd(EventArgs e) { base.OnResizeEnd(e); SaveSettings(); }

    void TogglePin() { onTop = !onTop; TopMost = onTop; SaveSettings(); Invalidate(); }

    // ------------------------------------------------------------------ clipboard capture
    // Event-driven (WM_CLIPBOARDUPDATE), so it costs nothing between copies. Same rules as the app:
    // skips password-manager secrets, copied files, empty or >20,000-character text, repeats and our
    // own copies; text wins over an image; "Save what I copy" pauses it.
    bool capture = true;
    string lastClipText; long lastClipImage;
    System.Windows.Forms.Timer clipDelay;

    void SetCapture(bool on)
    {
        capture = on; SaveSettings();
        Say(on ? "Saving what you copy" : "Paused: copies are not saved", false);
        UpdateTrayText();
    }

    void UpdateTrayText()
    {
        if (tray != null) tray.Text = capture ? "LinkDrop widget" : "LinkDrop widget (copy saving paused)";
    }

    void OnClipboardUpdate()
    {
        if (!capture || serverUrl == null) return;
        // apps often write the clipboard in several steps: read it once things settle
        if (clipDelay == null)
        {
            clipDelay = new System.Windows.Forms.Timer();
            clipDelay.Interval = 300;
            clipDelay.Tick += delegate { clipDelay.Stop(); CaptureClipboard(); };
        }
        clipDelay.Stop(); clipDelay.Start();
    }

    static bool HasFormat(string name) { return Native.IsClipboardFormatAvailable(Native.RegisterClipboardFormat(name)); }

    static bool ShouldSkip()
    {
        if (Native.IsClipboardFormatAvailable(15 /* CF_HDROP: copied files */)) return true;
        if (HasFormat(NoMonitor) || HasFormat("Clipboard Viewer Ignore")) return true;
        if (HasFormat("CanIncludeInClipboardHistory"))
        {
            try
            {
                MemoryStream ms = Clipboard.GetData("CanIncludeInClipboardHistory") as MemoryStream;
                if (ms != null && ms.Length >= 4) { byte[] b = ms.ToArray(); if (BitConverter.ToInt32(b, 0) == 0) return true; }
            }
            catch { return true; } // unsure: treat as secret
        }
        return false;
    }

    void CaptureClipboard()
    {
        if (!capture || serverUrl == null) return;
        // Always capture, even when the LinkDrop app runs too, so the copy shows here at once.
        // If both upload it, the server merges the same text into one item.
        try
        {
            if (ShouldSkip()) return;
            if (Clipboard.ContainsText())
            {
                string t = Clipboard.GetText();
                if (t.Trim().Length == 0 || t.Length > 20000 || t == lastClipText) return;
                lastClipText = t;
                Op op = new Op(); op.Type = "clip"; op.Id = NewId(); op.Text = t; op.Ts = DateTimeOffsetNowMs();
                Queue(op);
                return;
            }
            if (Clipboard.ContainsImage())
            {
                Image img = Clipboard.GetImage();
                if (img == null) return;
                long sig = ImageSig(img);
                if (sig == lastClipImage) { img.Dispose(); return; }
                lastClipImage = sig;
                SendImage(img, "", false);
            }
        }
        catch { } // clipboard busy: skip this copy
    }

    // a cheap fingerprint so the same screenshot isn't saved twice in a row
    static long ImageSig(Image img)
    {
        long h = img.Width * 31L + img.Height;
        using (Bitmap b = new Bitmap(img, 8, 8))
            for (int y = 0; y < 8; y++) for (int x = 0; x < 8; x++) h = h * 1099511628211L ^ b.GetPixel(x, y).ToArgb();
        return h;
    }

    // ------------------------------------------------------------------ tray
    void CreateTray()
    {
        int sz = SystemInformation.SmallIconSize.Width;
        using (Bitmap b = new Bitmap(sz, sz))
        {
            using (Graphics g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (SolidBrush dark = new SolidBrush(Color.FromArgb(31, 35, 40)))
                    RoundFill(g, dark, new Rectangle(0, 0, sz - 1, sz - 1), sz / 4);
                // the yellow note with a folded corner, like the LinkDrop icon
                int m = sz / 4, x0 = m, y0 = sz * 15 / 64, x1 = sz - m, y1 = sz - sz * 15 / 64, f = sz / 5;
                g.FillPolygon(BAccent, new Point[] { new Point(x0, y0), new Point(x1, y0), new Point(x1, y1 - f), new Point(x1 - f, y1), new Point(x0, y1) });
                using (Pen pn = new Pen(Color.FromArgb(31, 35, 40), Math.Max(1.5f, sz / 12f)))
                {
                    int cx = (x0 + x1) / 2;
                    g.DrawLine(pn, cx, y0 + sz / 8, cx, y1 - sz / 6);
                    g.DrawLine(pn, cx - sz / 8, y1 - sz / 6 - sz / 8, cx, y1 - sz / 6);
                    g.DrawLine(pn, cx + sz / 8, y1 - sz / 6 - sz / 8, cx, y1 - sz / 6);
                }
            }
            trayIcon = Icon.FromHandle(b.GetHicon());
        }
        tray = new NotifyIcon();
        tray.Icon = trayIcon;
        UpdateTrayText();
        tray.MouseClick += delegate (object o, MouseEventArgs me) { if (me.Button == MouseButtons.Left) ToggleVisible(); };
        tray.MouseDown += delegate (object o, MouseEventArgs me) { if (me.Button == MouseButtons.Right) tray.ContextMenuStrip = BuildTrayMenu(); };
        tray.Visible = true;
    }

    ContextMenuStrip BuildTrayMenu()
    {
        ContextMenuStrip m = new ContextMenuStrip();
        ToolStripMenuItem show = new ToolStripMenuItem(Visible ? "Hide widget" : "Show widget");
        show.Font = new Font(show.Font, FontStyle.Bold);
        show.Click += delegate { ToggleVisible(); };
        m.Items.Add(show);
        ToolStripMenuItem cap = new ToolStripMenuItem("Save what I copy");
        cap.Checked = capture;
        cap.Click += delegate { SetCapture(!capture); };
        m.Items.Add(cap);
        ToolStripMenuItem pin = new ToolStripMenuItem("Always on top");
        pin.Checked = onTop;
        pin.Click += delegate { TogglePin(); };
        m.Items.Add(pin);
        ToolStripMenuItem cmp = new ToolStripMenuItem("Compress");
        cmp.Checked = compact;
        cmp.Click += delegate { ToggleCompress(); };
        m.Items.Add(cmp);
        m.Items.Add(new ToolStripSeparator());
        ToolStripMenuItem exit = new ToolStripMenuItem("Exit");
        exit.Click += delegate { Close(); };
        m.Items.Add(exit);
        m.Closed += delegate { BeginInvoke((MethodInvoker)delegate { if (tray != null) tray.ContextMenuStrip = null; m.Dispose(); Trim(); }); };
        return m;
    }

    void ToggleVisible()
    {
        if (Visible) { Hide(); FreeThumbs(null); }
        else
        {
            Rebuild(); FitHeight();
            Show(); TopMost = onTop; Activate();
            RequestRefresh();
            Invalidate();
        }
        SaveSettings();
        BeginInvoke((MethodInvoker)Trim);
    }

    protected override void SetVisibleCore(bool value)
    {
        if (startHidden && !IsHandleCreated) { startHidden = false; CreateHandle(); value = false; }
        base.SetVisibleCore(value);
    }

    // ------------------------------------------------------------------ menu & settings
    void ShowMenu(Point at)
    {
        ContextMenuStrip m = new ContextMenuStrip();
        int row = RowAt(at);
        if (row >= 0)
        {
            Item it = shown[row];
            ToolStripMenuItem copy = new ToolStripMenuItem(it.Kind == "img" ? "Copy image" : "Copy");
            copy.Font = new Font(copy.Font, FontStyle.Bold);
            copy.Click += delegate { CopyItem(it); };
            m.Items.Add(copy);
            if (it.IsLink)
            {
                ToolStripMenuItem open = new ToolStripMenuItem("Open link");
                open.Click += delegate { OpenLink(it); };
                m.Items.Add(open);
            }
            ToolStripMenuItem pinIt = new ToolStripMenuItem(it.Pinned ? "Unpin" : "Pin");
            pinIt.Click += delegate { TogglePinItem(it); };
            m.Items.Add(pinIt);
            ToolStripMenuItem del = new ToolStripMenuItem("Delete");
            del.Click += delegate { DeleteItem(it); };
            m.Items.Add(del);
            m.Items.Add(new ToolStripSeparator());
        }

        ToolStripMenuItem itTop = new ToolStripMenuItem("Always on top");
        itTop.Checked = onTop;
        itTop.Click += delegate { TogglePin(); };
        m.Items.Add(itTop);
        ToolStripMenuItem itCmp = new ToolStripMenuItem("Compress");
        itCmp.Checked = compact;
        itCmp.Click += delegate { ToggleCompress(); };
        m.Items.Add(itCmp);

        ToolStripMenuItem itRows = new ToolStripMenuItem("Items to show");
        foreach (int n in new int[] { 6, 8, 10, 12 })
        {
            int v = n;
            ToolStripMenuItem x = new ToolStripMenuItem(v.ToString());
            x.Checked = maxRows == v;
            x.Click += delegate { maxRows = v; SaveSettings(); Rebuild(); FitHeight(); Invalidate(); };
            itRows.DropDownItems.Add(x);
        }
        m.Items.Add(itRows);

        ToolStripMenuItem itCap = new ToolStripMenuItem("Save what I copy");
        itCap.Checked = capture;
        itCap.Click += delegate { SetCapture(!capture); };
        m.Items.Add(itCap);

        ToolStripMenuItem itSync = new ToolStripMenuItem("Sync now");
        itSync.Click += delegate { ReadConfig(); RequestRefresh(); };
        m.Items.Add(itSync);

        ToolStripMenuItem itRun = new ToolStripMenuItem("Start with Windows");
        itRun.Checked = IsAutoStart();
        itRun.Click += delegate { SetAutoStart(!IsAutoStart()); };
        m.Items.Add(itRun);

        ToolStripMenuItem itAcct = new ToolStripMenuItem(serverUrl == null ? "Sign in..." : "Sign out");
        itAcct.Click += delegate { if (serverUrl == null) ShowSignIn(); else SignOut(); };
        m.Items.Add(itAcct);

        m.Items.Add(new ToolStripSeparator());
        ToolStripMenuItem itHide = new ToolStripMenuItem("Hide to tray");
        itHide.Click += delegate { ToggleVisible(); };
        m.Items.Add(itHide);
        ToolStripMenuItem itExit = new ToolStripMenuItem("Exit");
        itExit.Click += delegate { Close(); };
        m.Items.Add(itExit);

        m.Closed += delegate { BeginInvoke((MethodInvoker)delegate { m.Dispose(); Trim(); }); };
        m.Show(this, at);
    }

    bool IsAutoStart()
    {
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunPath))
            return k != null && k.GetValue("LinkDropWidget") != null;
    }

    void SetAutoStart(bool on)
    {
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunPath))
        {
            if (on) k.SetValue("LinkDropWidget", "\"" + Application.ExecutablePath + "\"");
            else k.DeleteValue("LinkDropWidget", false);
        }
    }

    void LoadSettings()
    {
        int x = int.MinValue, y = int.MinValue;
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegPath))
        {
            if (k != null)
            {
                x = (int)k.GetValue("X", int.MinValue);
                y = (int)k.GetValue("Y", int.MinValue);
                onTop = (int)k.GetValue("OnTop", 0) == 1;
                startHidden = (int)k.GetValue("Hidden", 0) == 1;
                tab = Math.Max(0, Math.Min(Tabs.Length - 1, (int)k.GetValue("Tab", 0)));
                maxRows = Math.Max(4, Math.Min(12, (int)k.GetValue("Rows", 8)));
                capture = (int)k.GetValue("Capture", 1) == 1;
                compact = (int)k.GetValue("Compact", 0) == 1;
            }
        }
        SetDims();
        bool visible = false;
        foreach (Screen sc in Screen.AllScreens)
            if (sc.WorkingArea.Contains(x + S(40), y + S(20)))
            {
                visible = true;
                if (x + W > sc.WorkingArea.Right) x = sc.WorkingArea.Right - W;
            }
        if (!visible)
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            x = wa.Right - W - S(24) - S(330); y = wa.Top + S(24); // left of where RamWidget sits by default
        }
        Location = new Point(x, y);
    }

    void SaveSettings()
    {
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RegPath))
        {
            k.SetValue("X", Left); k.SetValue("Y", Top);
            k.SetValue("OnTop", onTop ? 1 : 0);
            k.SetValue("Hidden", Visible ? 0 : 1);
            k.SetValue("Tab", tab);
            k.SetValue("Rows", maxRows);
            k.SetValue("Capture", capture ? 1 : 0);
            k.SetValue("Compact", compact ? 1 : 0);
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        SaveSettings();
        closing = true; wake.Set();
        timer.Stop();
        if (tray != null) { tray.Visible = false; tray.Dispose(); tray = null; }
        if (trayIcon != null) { Native.DestroyIcon(trayIcon.Handle); trayIcon = null; }
        base.OnFormClosed(e);
    }
}

static class Program
{
    [STAThread]
    static void Main()
    {
        bool first;
        using (Mutex mx = new Mutex(true, "LinkDropWidget_SingleInstance", out first))
        {
            if (!first) return;
            Native.SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new Widget());
        }
    }
}
