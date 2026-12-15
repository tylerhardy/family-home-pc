// PC companion, Windows app. Every 15 s it tells the server what is in front, which apps have windows open, how long
// since the keyboard, mouse or a controller was used, and whether the screen is locked. The server answers with the
// time left today, whether the timer is paused, and any commands a parent sent from the page; a long poll
// (GET /pc/wait) brings commands at once between reports.
//
// Nothing is timed or controlled outside a session, which a parent starts from the page. The kids see a round tray
// icon: the minutes left, II paused, ! time's up, a dash with no session. A kid starts their own session from its window
// (today's default length, one button per kid); the menu asks for more time or a pause, resumes, or ends the session. It warns at 5 and 1 minutes left; at time up a grace follows (the sound off, a
// countdown pill that can be dragged but not closed, the screen covered in its last minute), and then the apps used in the session close and the PC locks.
//
// It runs in the signed-in user's session (a scheduled task at sign-in, from install.ps1) because only a program in
// that session can see the foreground window and the input. A hidden window receives Windows' sign-out, shutdown and
// sleep notices, so the PC says goodbye and the server doesn't mistake a shutdown for the app being closed.
//
// A parent can do most of what the page does on the PC itself: the Parent button in the status window asks for the
// parent PIN set on the page (not the Windows PIN), checked by the server; with the server down, the PIN (checked
// against the copy the server last sent) can still close the app. The "PC time" desktop shortcut opens the status
// window: a second copy of the app signals the running one and exits.
//
// Config: %LOCALAPPDATA%\PcCompanion\config.json, {"url": "https://pc.example", "token": "..."}.
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace PcAgent;

static class Native
{
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, StringBuilder s, int n);
    [StructLayout(LayoutKind.Sequential)] public struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
    [DllImport("user32.dll")] public static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);
    [DllImport("user32.dll")] public static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] public static extern bool SwitchDesktop(IntPtr hDesktop);
    [DllImport("user32.dll")] public static extern bool CloseDesktop(IntPtr hDesktop);
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr hWnd, int index);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hWnd, int attr, out int value, int size);
    [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hWnd, int attr, ref int value, int size);
    [DllImport("kernel32.dll")] public static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder s, ref int size);
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
    [DllImport("user32.dll")] public static extern bool LockWorkStation();
    [DllImport("user32.dll")] public static extern bool ExitWindowsEx(uint flags, uint reason);
    [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
    [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int pid);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct PROCESSENTRY32
    {
        public uint dwSize, cntUsage, th32ProcessID; public IntPtr th32DefaultHeapID; public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase; public uint dwFlags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }
    [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32 e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32 e);

    /// Every process's parent, from one snapshot. A parent id can be reused after the parent exits, so a caller
    /// checks start times before trusting it.
    public static Dictionary<int, int> Parents()
    {
        var map = new Dictionary<int, int>();
        var snap = CreateToolhelp32Snapshot(0x2 /* TH32CS_SNAPPROCESS */, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return map;
        try
        {
            var e = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
            for (var ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e)) map[(int)e.th32ProcessID] = (int)e.th32ParentProcessID;
        }
        finally { CloseHandle(snap); }
        return map;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XINPUT_GAMEPAD { public ushort wButtons; public byte bLeftTrigger, bRightTrigger; public short sThumbLX, sThumbLY, sThumbRX, sThumbRY; }
    [StructLayout(LayoutKind.Sequential)]
    public struct XINPUT_STATE { public uint dwPacketNumber; public XINPUT_GAMEPAD Gamepad; }
    [DllImport("xinput1_4.dll")] public static extern int XInputGetState(int user, out XINPUT_STATE state);

    /// Seconds since the keyboard or mouse was last used. Windows' own idle clock: controllers don't move it.
    public static double KeyboardMouseIdle()
    {
        var i = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        return GetLastInputInfo(ref i) ? unchecked((uint)Environment.TickCount - i.dwTime) / 1000.0 : 0;
    }

    /// The lock screen (and the UAC prompt) is a different desktop: switching to the input desktop fails then.
    public static bool Locked()
    {
        var d = OpenInputDesktop(0, false, 0x0100 /* DESKTOP_SWITCHDESKTOP */);
        if (d == IntPtr.Zero) return true;
        try { return !SwitchDesktop(d); } finally { CloseDesktop(d); }
    }
}

/// A process's program file name and its own description ("Minecraft Launcher"), cached by process id.
/// QueryFullProcessImageName works on an elevated process too, where Process.MainModule is refused.
static class Procs
{
    static readonly Dictionary<uint, (string exe, string? name)> cache = new();

    /// Windows' own parts and this app: never listed, never closed.
    public static readonly HashSet<string> Hidden = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "PcAgent.exe", "ApplicationFrameHost.exe", "TextInputHost.exe", "ShellExperienceHost.exe",
        "StartMenuExperienceHost.exe", "ShellHost.exe", "SearchHost.exe", "SearchApp.exe", "LockApp.exe", "SystemSettings.exe",
        "dwm.exe", "csrss.exe", "winlogon.exe", "svchost.exe", "sihost.exe", "ctfmon.exe", "RuntimeBroker.exe",
    };

    public static (string exe, string? name)? Of(uint pid, bool fresh = false)
    {
        if (!fresh && cache.TryGetValue(pid, out var c)) return c;
        if (cache.Count > 500) cache.Clear();
        string? path = null;
        var h = Native.OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (h != IntPtr.Zero)
        {
            try { var sb = new StringBuilder(1024); int n = sb.Capacity; if (Native.QueryFullProcessImageName(h, 0, sb, ref n)) path = sb.ToString(); }
            finally { Native.CloseHandle(h); }
        }
        string exe;
        string? name = null;
        if (path != null)
        {
            exe = Path.GetFileName(path);
            try { name = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim(); } catch { }
        }
        else
        {
            try { exe = Process.GetProcessById((int)pid).ProcessName + ".exe"; } catch { return null; }
        }
        var r = (exe, string.IsNullOrEmpty(name) ? null : name);
        cache[pid] = r;
        return r;
    }
}

/// Watches up to four XInput controllers (Xbox, and most others through Steam Input) once a second. A stick resting
/// off-centre or drifting would change the packet number forever, so only a button, a trigger pulled past a small
/// step, or a stick moved past the deadzone counts as use.
sealed class Pads
{
    const int Dead = 7849, TriggerStep = 30, StickStep = 3000;
    readonly Native.XINPUT_GAMEPAD?[] last = new Native.XINPUT_GAMEPAD?[4];
    DateTime lastUse = DateTime.MinValue;
    public bool Any { get; private set; }

    public void Poll()
    {
        bool any = false;
        for (int i = 0; i < 4; i++)
        {
            int r;
            Native.XINPUT_STATE s;
            try { r = Native.XInputGetState(i, out s); } catch (DllNotFoundException) { return; }
            if (r != 0) { last[i] = null; continue; }
            any = true;
            var g = s.Gamepad;
            if (last[i] is { } p && Used(p, g)) lastUse = DateTime.UtcNow;
            last[i] = g;
        }
        Any = any;
    }

    static bool Used(Native.XINPUT_GAMEPAD p, Native.XINPUT_GAMEPAD g) =>
        p.wButtons != g.wButtons
        || Math.Abs(p.bLeftTrigger - g.bLeftTrigger) > TriggerStep || Math.Abs(p.bRightTrigger - g.bRightTrigger) > TriggerStep
        || Moved(p.sThumbLX, p.sThumbLY, g.sThumbLX, g.sThumbLY) || Moved(p.sThumbRX, p.sThumbRY, g.sThumbRX, g.sThumbRY);

    static bool Moved(short px, short py, short gx, short gy)
    {
        bool outside = Math.Abs((int)gx) > Dead || Math.Abs((int)gy) > Dead;
        return outside && (Math.Abs(px - gx) > StickStep || Math.Abs(py - gy) > StickStep);
    }

    /// Seconds since a controller was last used, or null with none connected.
    public double? Idle => !Any ? null : lastUse == DateTime.MinValue ? 86400 : (DateTime.UtcNow - lastUse).TotalSeconds;
}

sealed record Config(string url, string token);
sealed class Req { public string? kind { get; set; } public double at { get; set; } }
sealed class Cmd { public long id { get; set; } public string action { get; set; } = ""; public JsonElement value { get; set; } public bool brief { get; set; } }
sealed class Sess
{
    public string id { get; set; } = "";
    public string? kid { get; set; }
    public double start { get; set; }
    public string state { get; set; } = "running";        // running, paused or grace
    public double allowed_s { get; set; }
    public double counted_s { get; set; }
    public double left_s { get; set; }
    public double? grace_left_s { get; set; }
    public List<string> apps { get; set; } = new();
}
sealed record AppInfo(string exe, int pid, string title, string? name);
sealed class Rules
{
    public List<string> kids { get; set; } = new();
    public int session_weekday { get; set; } = 30;
    public int session_weekend { get; set; } = 60;
    public int grace_minutes { get; set; } = 5;
    public int idle_seconds { get; set; } = 120;
    public List<string> browsers { get; set; } = new();
    public List<string> free_apps { get; set; } = new();
    public bool weekly_summary { get; set; } = true;
}
sealed class SessRow
{
    public string? kid { get; set; }
    public string? pc { get; set; }
    public double start { get; set; }
    public double end { get; set; }
    public string why { get; set; } = "";
    public double counted_s { get; set; }
}
sealed class ParentInfo
{
    public Rules settings { get; set; } = new();
    public Dictionary<string, double> week { get; set; } = new();
    public Dictionary<string, double> today { get; set; } = new();
    public List<SessRow> sessions { get; set; } = new();
    public string? update { get; set; }
}
sealed class PinRec { public string salt { get; set; } = ""; public int iter { get; set; } public string hash { get; set; } = ""; }
sealed class Reply
{
    public Sess? session { get; set; }
    public Req? request { get; set; }
    public List<Cmd> commands { get; set; } = new();
    public int grace_minutes { get; set; } = 5;
    public List<string> kids { get; set; } = new();
    public int default_minutes { get; set; } = 30;
    public PinRec? pin { get; set; }
    public ParentInfo? parent { get; set; }
    public bool counting { get; set; } = true;
}

/// The default speakers' mute switch (Core Audio), so the grace can silence a game without touching its own volume.
static class Audio
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int mask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr p);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr p);
        [PreserveSig] int GetChannelCount(out uint n);
        [PreserveSig] int SetMasterVolumeLevel(float l, IntPtr ctx);
        [PreserveSig] int SetMasterVolumeLevelScalar(float l, IntPtr ctx);
        [PreserveSig] int GetMasterVolumeLevel(out float l);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float l);
        [PreserveSig] int SetChannelVolumeLevel(uint ch, float l, IntPtr ctx);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint ch, float l, IntPtr ctx);
        [PreserveSig] int GetChannelVolumeLevel(uint ch, out float l);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint ch, out float l);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, IntPtr ctx);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    static IAudioEndpointVolume? Endpoint()
    {
        try
        {
            var e = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            if (e.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eMultimedia */, out var d) != 0) return null;
            var iid = typeof(IAudioEndpointVolume).GUID;
            return d.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out var o) == 0 ? (IAudioEndpointVolume)o : null;
        }
        catch { return null; }
    }

    public static bool Muted() { try { return Endpoint() is { } v && v.GetMute(out var m) == 0 && m; } catch { return false; } }
    public static void Mute(bool on) { try { Endpoint()?.SetMute(on, IntPtr.Zero); } catch { } }
}

/// The app's look: the page's dark colours, Windows 11 rounded corners, sizes scaled for the screen's DPI.
static class Theme
{
    public static readonly Color Bg = Color.FromArgb(23, 27, 34), Card = Color.FromArgb(31, 36, 45), Line = Color.FromArgb(48, 54, 66),
        Fg = Color.FromArgb(232, 235, 240), Mut = Color.FromArgb(152, 160, 173), Accent = Color.FromArgb(91, 140, 255),
        Green = Color.FromArgb(52, 178, 102), Yellow = Color.FromArgb(222, 172, 0), Orange = Color.FromArgb(230, 140, 30), Red = Color.FromArgb(220, 60, 60), Grey = Color.FromArgb(95, 103, 117);
    static Icon? app;

    /// The app's own icon at about the size asked for, from the copy built into the exe.
    public static Icon AppIcon(int size)
    {
        using var s = typeof(Theme).Assembly.GetManifestResourceStream("app.ico");
        return s != null ? new Icon(s, size, size) : (app ??= SystemIcons.Application);
    }

    public static void Round(Form f)
    {
        try { int v = 2; Native.DwmSetWindowAttribute(f.Handle, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref v, 4); } catch { }
    }

    public static Color ForLeft(double leftS) => leftS <= 300 ? Red : leftS <= 600 ? Orange : Green;

    public static Button Btn(string text, bool primary, float k, EventHandler click)
    {
        var b = new Button
        {
            Text = text, FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 11f, primary ? FontStyle.Bold : FontStyle.Regular),
            BackColor = primary ? Accent : Card, ForeColor = primary ? Color.White : Fg, Height = (int)(42 * k), Cursor = Cursors.Hand,
            Margin = new Padding(0, 0, 0, (int)(8 * k)),
        };
        b.FlatAppearance.BorderColor = primary ? Accent : Line;
        b.FlatAppearance.BorderSize = 1;
        b.Click += click;
        return b;
    }
}

/// A small card in the corner of the main screen, on top but without taking the keyboard from a game.
sealed class Note : Form
{
    static Note? current;
    protected override bool ShowWithoutActivation => true;

    Note(string text, int seconds, bool warn)
    {
        Text = "PC time"; FormBorderStyle = FormBorderStyle.None; TopMost = true; ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual; BackColor = Theme.Bg; AutoScaleMode = AutoScaleMode.None;
        float k = DeviceDpi / 96f;
        ClientSize = new Size((int)(400 * k), (int)(120 * k));
        var wa = Screen.PrimaryScreen!.WorkingArea;
        Location = new Point(wa.Right - Width - (int)(16 * k), wa.Bottom - Height - (int)(16 * k));
        Controls.Add(new Panel { BackColor = warn ? Theme.Orange : Theme.Accent, Bounds = new Rectangle(0, 0, (int)(6 * k), Height) });
        Controls.Add(new PictureBox { Image = Theme.AppIcon(32).ToBitmap(), SizeMode = PictureBoxSizeMode.Zoom, Bounds = new Rectangle((int)(20 * k), (int)(16 * k), (int)(24 * k), (int)(24 * k)) });
        Controls.Add(new Label { Text = "PC time", Font = new Font("Segoe UI", 10f, FontStyle.Bold), ForeColor = Theme.Mut, AutoSize = false,
            Bounds = new Rectangle((int)(52 * k), (int)(18 * k), (int)(200 * k), (int)(22 * k)) });
        Controls.Add(new Label { Text = text, Font = new Font("Segoe UI", 12.5f), ForeColor = Theme.Fg, AutoSize = false,
            Bounds = new Rectangle((int)(20 * k), (int)(46 * k), (int)(364 * k), (int)(66 * k)) });
        var x = new Label { Text = "✕", Font = new Font("Segoe UI", 11f), ForeColor = Theme.Mut, AutoSize = false, TextAlign = ContentAlignment.MiddleCenter,
            Bounds = new Rectangle(Width - (int)(36 * k), (int)(10 * k), (int)(28 * k), (int)(28 * k)), Cursor = Cursors.Hand };
        x.Click += (_, _) => Close();
        Controls.Add(x);
        Theme.Round(this);
        var t = new System.Windows.Forms.Timer { Interval = seconds * 1000 };
        t.Tick += (_, _) => { t.Stop(); t.Dispose(); Close(); };
        t.Start();
    }

    public static void Show(string text, int seconds = 20, bool warn = false)
    {
        current?.Close();
        current = new Note(text, seconds, warn);
        current.Show();
    }
}

/// The window a click on the tray icon opens: the time left as a ring, and what the kid can do from here.
sealed class StatusPanel : Form
{
    readonly Agent agent;
    readonly FlowLayoutPanel buttons;
    readonly Label title, sub, line;
    readonly float k;
    string btnKey = "";
    (string big, string small, double frac, Color color) ring = ("", "", 0, Theme.Grey);

    public StatusPanel(Agent agent)
    {
        this.agent = agent;
        FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual; TopMost = true; ShowInTaskbar = false;
        BackColor = Theme.Bg; AutoScaleMode = AutoScaleMode.None; KeyPreview = true; DoubleBuffered = true;
        k = DeviceDpi / 96f;
        ClientSize = new Size((int)(320 * k), (int)(470 * k));
        Controls.Add(new PictureBox { Image = Theme.AppIcon(48).ToBitmap(), SizeMode = PictureBoxSizeMode.Zoom, Bounds = new Rectangle((int)(20 * k), (int)(20 * k), (int)(32 * k), (int)(32 * k)) });
        title = new Label { Font = new Font("Segoe UI", 13f, FontStyle.Bold), ForeColor = Theme.Fg, AutoSize = false, Bounds = new Rectangle((int)(62 * k), (int)(16 * k), (int)(150 * k), (int)(24 * k)) };
        sub = new Label { Font = new Font("Segoe UI", 9.5f), ForeColor = Theme.Mut, AutoSize = false, Bounds = new Rectangle((int)(62 * k), (int)(40 * k), (int)(190 * k), (int)(20 * k)) };
        var parent = new Label { Text = "Parent", Font = new Font("Segoe UI", 9.5f, FontStyle.Underline), ForeColor = Theme.Mut, AutoSize = false,
            TextAlign = ContentAlignment.MiddleRight, Bounds = new Rectangle((int)(214 * k), (int)(16 * k), (int)(58 * k), (int)(24 * k)), Cursor = Cursors.Hand };
        parent.Click += (_, _) => { Hide(); ParentWindow.Open(agent); };
        var x = new Label { Text = "✕", Font = new Font("Segoe UI", 11f), ForeColor = Theme.Mut, AutoSize = false, TextAlign = ContentAlignment.MiddleCenter,
            Bounds = new Rectangle((int)(278 * k), (int)(14 * k), (int)(28 * k), (int)(28 * k)), Cursor = Cursors.Hand };
        x.Click += (_, _) => Hide();
        Controls.Add(parent); Controls.Add(x);
        line = new Label { Font = new Font("Segoe UI", 10.5f), ForeColor = Theme.Mut, AutoSize = false, TextAlign = ContentAlignment.TopCenter,
            Bounds = new Rectangle((int)(20 * k), (int)(262 * k), (int)(280 * k), (int)(46 * k)) };
        buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, Bounds = new Rectangle((int)(20 * k), (int)(312 * k), (int)(280 * k), (int)(150 * k)) };
        Controls.AddRange(new Control[] { title, sub, line, buttons });
        Deactivate += (_, _) => { hiddenAt = DateTime.UtcNow; Hide(); };
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Hide(); };
        Theme.Round(this);
    }

    DateTime hiddenAt;

    public void Toggle()
    {
        if (Visible) { Hide(); return; }
        if (DateTime.UtcNow - hiddenAt < TimeSpan.FromMilliseconds(400)) return;   // the click that closed it
        Open();
    }

    /// Shows it in the corner of the screen the mouse is on (the desktop shortcut comes here too).
    public void Open()
    {
        Refill();
        var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(wa.Right - Width - (int)(12 * k), wa.Bottom - Height - (int)(12 * k));
        Show();
        Activate();
    }

    /// Sets what the window shows from the app's last word from the server.
    public void Refill()
    {
        var (r, online, graceLeft) = agent.Snapshot();
        var s = r?.session;
        var asked = r?.request?.kind;
        title.Text = s?.kid ?? "PC time";
        sub.Text = !online ? "Can't reach the server" : s == null ? "No session" : s.state == "paused" ? "Paused" : $"{Agent.Mins(s.allowed_s)} session";
        var list = new List<(string text, bool primary, Action act)>();
        if (s == null)
        {
            ring = ("–", "no session", 0, Theme.Grey);
            var len = Agent.Mins((r?.default_minutes ?? 30) * 60);
            var kids = r?.kids ?? new List<string>();
            line.Text = !online ? "Can't reach the server, so a session can't start." : kids.Count > 0 ? $"Who's playing? Your session is {len}." : $"Start when it's your turn: {len}.";
            if (online)
            {
                if (kids.Count == 0) list.Add(($"Start my time · {len}", true, () => _ = agent.StartNow(null)));
                foreach (var kid in kids) list.Add(($"Start: {kid} · {len}", true, () => _ = agent.StartNow(kid)));
            }
        }
        else if (s.state == "grace")
        {
            ring = ($"{(int)graceLeft / 60}:{(int)graceLeft % 60:00}", "to save", graceLeft / (agent.GraceMinutes * 60.0), Theme.Red);
            line.Text = "Time's up. Save your game: then it closes and the PC locks.";
            list.Add((asked == "more" ? "Asked for more time" : "Ask for more time", false, () => _ = agent.Ask("more")));
            list.Add(("I've saved: lock now", true, () => _ = agent.Done()));
        }
        else
        {
            var m = (int)Math.Ceiling(Math.Max(0, s.left_s) / 60);
            ring = (s.state == "paused" ? "II" : m.ToString(), s.state == "paused" ? "paused" : m == 1 ? "minute left" : "minutes left",
                    s.allowed_s > 0 ? s.left_s / s.allowed_s : 0, s.state == "paused" || !(r?.counting ?? true) ? Theme.Yellow : Theme.ForLeft(s.left_s));
            if (s.state != "paused" && !(r?.counting ?? true)) ring.small = "not counting";
            line.Text = asked == "more" ? "You asked for more time." : asked == "pause" ? "You asked to pause." : s.state == "paused" ? "The timer is stopped." : "Time counts while you play, and stops when you don't.";
            list.Add((asked == "more" ? "Asked for more time" : "Ask for more time", false, () => _ = agent.Ask("more")));
            list.Add(s.state == "paused" ? ("Resume", true, () => _ = agent.Ask("resume")) : (asked == "pause" ? "Asked to pause" : "Ask to pause", false, () => _ = agent.Ask("pause")));
            list.Add(("I'm done: close my games and lock", false, () => { if (MessageBox.Show("Close your games and lock the PC now?", "PC time", MessageBoxButtons.YesNo) == DialogResult.Yes) _ = agent.Done(); }));
        }
        var key = string.Join("|", list.Select(x => x.text));
        if (key != btnKey)
        {
            btnKey = key;
            buttons.Controls.Clear();
            // The window grows with its buttons (one per kid at the start), keeping its bottom edge where it was.
            int bh = (int)(50 * k) * Math.Max(1, list.Count), bottom = Bottom;
            buttons.Height = bh;
            ClientSize = new Size(ClientSize.Width, buttons.Top + bh + (int)(8 * k));
            if (Visible) Top = bottom - Height;
            foreach (var (text, primary, act) in list)
            {
                var b = Theme.Btn(text, primary, k, (_, _) => { act(); BeginInvoke(Refill); });
                b.Width = buttons.Width;
                b.Enabled = !text.StartsWith("Asked");
                buttons.Controls.Add(b);
            }
        }
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        float d = 170 * k, w = 14 * k, x = (ClientSize.Width - d) / 2, y = 78 * k;
        var box = new RectangleF(x + w / 2, y + w / 2, d - w, d - w);
        using (var track = new Pen(Theme.Line, w)) g.DrawEllipse(track, box);
        if (ring.frac > 0)
            using (var arc = new Pen(ring.color, w) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round })
                g.DrawArc(arc, box, -90, (float)(360 * Math.Min(1, ring.frac)));
        using var big = new Font("Segoe UI", ring.big.Length > 3 ? 30f : 40f, FontStyle.Bold);
        using var small = new Font("Segoe UI", 10f);
        using var fg = new SolidBrush(Theme.Fg);
        using var mut = new SolidBrush(Theme.Mut);
        using var c = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(ring.big, big, fg, new RectangleF(x, y - 10 * k, d, d), c);
        g.DrawString(ring.small, small, mut, new RectangleF(x, y + 38 * k, d, d), c);
    }
}

/// The parent's window on the PC: the PIN first, then tabs with most of what the page does (Session, Apps, Rules,
/// Activity, PC). The PIN stays in memory only while the window is open, and the window closes itself after a few
/// idle minutes. With the server down, the PIN checked against the hash it last sent only closes or locks.
sealed class ParentWindow : Form
{
    static ParentWindow? current;
    readonly Agent agent;
    readonly float k;
    readonly Label head, msg;
    readonly FlowLayoutPanel tabs, body;
    readonly System.Windows.Forms.Timer idle = new() { Interval = 180_000 };
    string? pin;
    bool offline;
    string tab = "Session";
    ParentInfo? info;

    public static void Open(Agent agent)
    {
        if (current is { IsDisposed: false }) { current.Activate(); return; }
        current = new ParentWindow(agent);
        current.Show();
        current.Activate();
    }

    ParentWindow(Agent agent)
    {
        this.agent = agent;
        Text = "PC time: parent"; FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen; TopMost = true; BackColor = Theme.Bg; ForeColor = Theme.Fg;
        AutoScaleMode = AutoScaleMode.None; Icon = Theme.AppIcon(32); KeyPreview = true;
        k = DeviceDpi / 96f;
        ClientSize = new Size((int)(400 * k), (int)(600 * k));
        head = new Label { Font = new Font("Segoe UI", 13f, FontStyle.Bold), AutoSize = false, Bounds = new Rectangle((int)(20 * k), (int)(14 * k), (int)(360 * k), (int)(26 * k)) };
        msg = new Label { Font = new Font("Segoe UI", 10f), ForeColor = Theme.Mut, AutoSize = false, Bounds = new Rectangle((int)(20 * k), (int)(42 * k), (int)(360 * k), (int)(40 * k)) };
        tabs = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Visible = false,
            Bounds = new Rectangle((int)(16 * k), (int)(86 * k), (int)(370 * k), (int)(36 * k)) };
        body = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true,
            Bounds = new Rectangle((int)(20 * k), (int)(88 * k), (int)(370 * k), (int)(500 * k)) };
        Controls.AddRange(new Control[] { head, msg, tabs, body });
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };
        idle.Tick += (_, _) => Close();
        idle.Start();
        FormClosed += (_, _) => { pin = null; idle.Dispose(); };
        Theme.Round(this);
        AskPin();
    }

    void Touch() { idle.Stop(); idle.Start(); }
    int W => body.ClientSize.Width - (int)(22 * k);

    Button Btn(string text, bool primary, Func<Task> act)
    {
        var b = Theme.Btn(text, primary, k, async (_, _) => { Touch(); Enabled = false; try { await act(); } finally { if (!IsDisposed) Enabled = true; } });
        b.Width = W;
        return b;
    }

    Label Lbl(string text, bool strong = false) => new()
    {
        Text = text, AutoSize = false, Width = W, Height = (int)((strong ? 28 : 22) * k), ForeColor = strong ? Theme.Fg : Theme.Mut,
        Font = new Font("Segoe UI", strong ? 11.5f : 9.5f, strong ? FontStyle.Bold : FontStyle.Regular), Margin = new Padding(0, (int)((strong ? 8 : 2) * k), 0, 0),
    };

    TextBox Txt(string value) => new()
    {
        Text = value, Font = new Font("Segoe UI", 11f), Width = W, BackColor = Theme.Card, ForeColor = Theme.Fg,
        BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 0, 0, (int)(6 * k)),
    };

    NumericUpDown Num(int value, int min, int max) => new()
    {
        Minimum = min, Maximum = max, Value = Math.Clamp(value, min, max), Font = new Font("Segoe UI", 11f), Width = (int)(90 * k),
        BackColor = Theme.Card, ForeColor = Theme.Fg, Margin = new Padding(0, 0, 0, (int)(6 * k)),
    };

    bool Sure(string q) => MessageBox.Show(this, q, "PC time", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;

    void AskPin()
    {
        head.Text = "Parent";
        msg.Text = "Enter the parent PIN from the page (not the Windows PIN).";
        tabs.Visible = false;
        body.Top = (int)(88 * k);
        var box = new TextBox { UseSystemPasswordChar = true, Font = new Font("Segoe UI", 14f), Width = W,
            BackColor = Theme.Card, ForeColor = Theme.Fg, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 0, 0, (int)(10 * k)) };
        var go = Btn("Unlock", true, async () => await TryPin(box.Text));
        box.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; go.PerformClick(); } };
        body.Controls.Clear();
        body.Controls.Add(box); body.Controls.Add(go);
        ActiveControl = box;
    }

    async Task TryPin(string entered)
    {
        if (entered.Length < 4) { msg.Text = "The PIN is at least 4 characters."; return; }
        var (code, r, err) = await agent.AsParent(entered, "check");
        if (code == 200) { pin = entered; offline = false; info = r?.parent; Fill(); return; }
        if (code == 0)
        {
            if (agent.PinOffline(entered, out var why)) { pin = entered; offline = true; tab = "PC"; Fill(); }
            else msg.Text = why;
            return;
        }
        msg.Text = err;
    }

    /// The tab row and the open tab, from the app's last word from the server.
    void Fill()
    {
        var (r, _, _) = agent.Snapshot();
        var s = r?.session;
        head.Text = offline ? "Parent (offline)" : s == null ? "Parent · no session" : $"Parent · {s.kid ?? "session"}: " +
            (s.state == "paused" ? "paused" : s.state == "grace" ? "time's up" : $"{Agent.Mins(s.left_s)} left");
        msg.Text = offline ? "The server can't be reached: only closing the app or locking works from here." : "";
        tabs.Visible = true;
        body.Top = (int)(128 * k);
        body.Height = ClientSize.Height - body.Top - (int)(10 * k);
        tabs.Controls.Clear();
        foreach (var name in offline ? new[] { "PC" } : new[] { "Session", "Apps", "Rules", "Activity", "PC" })
        {
            var t = new Button { Text = name, FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 9.5f, name == tab ? FontStyle.Bold : FontStyle.Regular),
                BackColor = name == tab ? Theme.Accent : Theme.Card, ForeColor = name == tab ? Color.White : Theme.Fg,
                Width = (int)(70 * k), Height = (int)(32 * k), Margin = new Padding(0, 0, (int)(4 * k), 0), Cursor = Cursors.Hand };
            t.FlatAppearance.BorderColor = name == tab ? Theme.Accent : Theme.Line;
            t.Click += (_, _) => { Touch(); tab = name; Fill(); };
            tabs.Controls.Add(t);
        }
        body.SuspendLayout();
        body.Controls.Clear();
        switch (tab)
        {
            case "Session": SessionTab(r, s); break;
            case "Apps": AppsTab(); break;
            case "Rules": RulesTab(); break;
            case "Activity": ActivityTab(); break;
            default: PcTab(); break;
        }
        body.ResumeLayout();
    }

    void SessionTab(Reply? r, Sess? s)
    {
        if (s == null)
        {
            var kids = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Font = new Font("Segoe UI", 12f), Width = W,
                BackColor = Theme.Card, ForeColor = Theme.Fg, FlatStyle = FlatStyle.Flat, Margin = new Padding(0, 0, 0, (int)(8 * k)) };
            foreach (var kid in r?.kids ?? new()) kids.Items.Add(kid);
            if (kids.Items.Count > 0) { kids.SelectedIndex = 0; body.Controls.Add(Lbl("Who")); body.Controls.Add(kids); }
            body.Controls.Add(Lbl("Minutes"));
            var minutes = Num(r?.default_minutes ?? 30, 1, 600);
            minutes.Increment = 5;
            body.Controls.Add(minutes);
            body.Controls.Add(Btn("Start session", true, () => Do("start", new() { ["kid"] = kids.SelectedItem as string, ["minutes"] = (int)minutes.Value })));
            return;
        }
        body.Controls.Add(Lbl($"{Agent.Mins(s.allowed_s)} session, {Agent.Mins(s.counted_s)} played."));
        body.Controls.Add(Btn("+15 minutes", true, () => Do("add", new() { ["add"] = 15 })));
        body.Controls.Add(Btn("+5 minutes", false, () => Do("add", new() { ["add"] = 5 })));
        body.Controls.Add(Btn("−15 minutes", false, () => Do("add", new() { ["add"] = -15 })));
        body.Controls.Add(s.state == "paused" ? Btn("Resume the timer", false, () => Do("resume", new()))
                                              : Btn("Pause the timer", false, () => Do("pause", new())));
        body.Controls.Add(Btn("End now: close the games and lock", false, async () =>
        {
            if (Sure("End the session now? The apps used in it close and the PC locks.")) { await Do("end", new()); Close(); }
        }));
    }

    void AppsTab()
    {
        var apps = Agent.Apps();
        body.Controls.Add(Lbl(apps.Count == 0 ? "No programs with a window are open." : "Open programs. Close asks the program to close, then ends it after 5 s: unsaved work is lost."));
        foreach (var a in apps.OrderBy(a => a.name ?? a.exe))
        {
            var label = a.name ?? Path.GetFileNameWithoutExtension(a.exe);
            body.Controls.Add(Btn($"Close {label}", false, async () =>
            {
                if (Sure($"Close {label}? Unsaved work in it is lost.")) { await Do("command", new() { ["command"] = "close", ["value"] = a.pid }); tab = "Apps"; Fill(); }
            }));
        }
    }

    void RulesTab()
    {
        var st = info?.settings ?? new Rules();
        body.Controls.Add(Lbl("Changes here apply to every PC, as on the page's Rules tab."));
        body.Controls.Add(Lbl("Kids (comma-separated)", true));
        var kids = Txt(string.Join(", ", st.kids)); body.Controls.Add(kids);
        body.Controls.Add(Lbl("Session length, Monday to Friday (minutes)"));
        var wd = Num(st.session_weekday, 1, 600); body.Controls.Add(wd);
        body.Controls.Add(Lbl("Session length, Saturday and Sunday (minutes)"));
        var we = Num(st.session_weekend, 1, 600); body.Controls.Add(we);
        body.Controls.Add(Lbl("Time to save after time's up (minutes)"));
        var grace = Num(st.grace_minutes, 1, 15); body.Controls.Add(grace);
        body.Controls.Add(Lbl("A game pauses after no input for (seconds, 15 or more)"));
        var idleS = Num(st.idle_seconds, 15, 1800); idleS.Increment = 5; body.Controls.Add(idleS);
        body.Controls.Add(Lbl("Browsers: always count", true));
        var browsers = Txt(string.Join(", ", st.browsers)); body.Controls.Add(browsers);
        body.Controls.Add(Lbl("Free apps: never count", true));
        var free = Txt(string.Join(", ", st.free_apps)); body.Controls.Add(free);
        var weekly = new CheckBox { Text = "Weekly summary to Discord on Sunday", Checked = st.weekly_summary, ForeColor = Theme.Fg,
            Font = new Font("Segoe UI", 10.5f), AutoSize = true, Margin = new Padding(0, (int)(6 * k), 0, (int)(8 * k)) };
        body.Controls.Add(weekly);
        static List<string> List(TextBox t) => t.Text.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        body.Controls.Add(Btn("Save rules", true, () => Do("settings", new()
        {
            ["settings"] = new Dictionary<string, object?>
            {
                ["kids"] = List(kids), ["session_weekday"] = (int)wd.Value, ["session_weekend"] = (int)we.Value,
                ["grace_minutes"] = (int)grace.Value, ["idle_seconds"] = (int)idleS.Value, ["browsers"] = List(browsers),
                ["free_apps"] = List(free), ["weekly_summary"] = weekly.Checked,
            },
        }, "Saved.")));
    }

    void ActivityTab()
    {
        var i = info ?? new ParentInfo();
        var kids = i.settings.kids.Concat(i.week.Keys).Concat(i.today.Keys).Distinct().ToList();
        body.Controls.Add(Lbl("Per kid", true));
        if (kids.Count == 0) body.Controls.Add(Lbl("No sessions yet."));
        foreach (var kid in kids)
            body.Controls.Add(Lbl($"{(kid == "" ? "No name" : kid)}: today {Agent.Mins(i.today.GetValueOrDefault(kid))} · 7 days {Agent.Mins(i.week.GetValueOrDefault(kid))}"));
        body.Controls.Add(Lbl("Recent sessions", true));
        if (i.sessions.Count == 0) body.Controls.Add(Lbl("None yet."));
        var why = new Dictionary<string, string> { ["time"] = "time ran out", ["parent"] = "ended by a parent", ["kid"] = "stopped on their own",
            ["away"] = "left locked or asleep", ["logoff"] = "signed out", ["shutdown"] = "shut down", ["replaced"] = "a new one started" };
        foreach (var x in i.sessions)
        {
            var at = DateTimeOffset.FromUnixTimeSeconds((long)x.start).LocalDateTime;
            var l = Lbl($"{at:ddd h:mm tt} · {x.kid ?? "no name"} · {Agent.Mins(x.counted_s)} · {why.GetValueOrDefault(x.why, x.why)}");
            body.Controls.Add(l);
        }
    }

    void PcTab()
    {
        if (!offline && info?.update is { } v)
            body.Controls.Add(Btn($"Update the app to {v}", true, async () =>
            {
                if (Sure($"Update PC time to {v}? It restarts in a few seconds; a session keeps going.")) { await Do("command", new() { ["command"] = "update" }); Close(); }
            }));
        else if (!offline)
            body.Controls.Add(Btn("Check for updates", false, async () =>
            {
                await Do("check", new());                    // asks the server again: a newer app turns this into Update
                if (!IsDisposed && pin != null)
                    msg.Text = info?.update is { } nv ? $"PC time {nv} is ready: press Update." : $"PC time {Agent.Version} is the newest.";
            }));
        body.Controls.Add(Btn("Lock the PC", false, () => { Close(); Native.LockWorkStation(); return Task.CompletedTask; }));
        if (!offline)
        {
            body.Controls.Add(Btn("Sign out", false, async () => { if (Sure("Sign out of Windows in 15 seconds? Unsaved work is lost.")) { await Do("command", new() { ["command"] = "signout" }); Close(); } }));
            body.Controls.Add(Btn("Restart", false, async () => { if (Sure("Restart the PC in 30 seconds? Unsaved work is lost.")) { await Do("command", new() { ["command"] = "restart" }); Close(); } }));
            body.Controls.Add(Btn("Shut down", false, async () => { if (Sure("Shut the PC down in 30 seconds? Unsaved work is lost.")) { await Do("command", new() { ["command"] = "shutdown" }); Close(); } }));
        }
        body.Controls.Add(Btn("Close PC time until the next sign-in", false, async () =>
        {
            if (MessageBox.Show(this, "Close the PC time app? Nothing is timed until the next Windows sign-in, and the page shows this PC as closed by a parent.",
                    "PC time", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            if (!offline) await agent.AsParent(pin!, "quit");
            Close();
            agent.Quit();
        }));
        body.Controls.Add(Lbl($"PC time {Agent.Version}"));
    }

    async Task Do(string action, Dictionary<string, object?> extra, string? ok = null)
    {
        var (code, r, err) = await agent.AsParent(pin!, action, extra);
        if (IsDisposed) return;
        if (code == 200) { if (r?.parent != null) info = r.parent; Fill(); if (ok != null) msg.Text = ok; }
        else if (code == 403 || code == 429) { pin = null; AskPin(); msg.Text = err; }
        else { Fill(); msg.Text = code == 0 ? "Can't reach the server." : err; }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        if (current == this) current = null;
        base.OnFormClosed(e);
    }
}

/// The grace's countdown: a red pill on top of everything that can be dragged anywhere (so it never hides a window's
/// close button) but not closed, and never takes the keyboard from the game. It remembers where it was dragged.
sealed class GraceBar : Form
{
    static Point? placed;
    string text = "";
    readonly float k;
    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 /* WS_EX_NOACTIVATE */ | 0x00000080 /* WS_EX_TOOLWINDOW: not in Alt+Tab */;
            return cp;
        }
    }

    public GraceBar()
    {
        FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual; TopMost = true; ShowInTaskbar = false;
        MaximizeBox = false; MinimizeBox = false; AutoScaleMode = AutoScaleMode.None; DoubleBuffered = true;
        BackColor = Color.FromArgb(190, 30, 30); Cursor = Cursors.SizeAll;
        k = DeviceDpi / 96f;
        Size = new Size((int)(460 * k), (int)(56 * k));
        using (var path = Pill(new Rectangle(Point.Empty, Size))) Region = new Region(path);
        var wa = Screen.PrimaryScreen!.WorkingArea;
        Location = placed ?? new Point(wa.Left + (wa.Width - Width) / 2, wa.Top + (int)(12 * k));
        LocationChanged += (_, _) => { Keep(); placed = Location; };
    }

    static System.Drawing.Drawing2D.GraphicsPath Pill(Rectangle r)
    {
        var p = new System.Drawing.Drawing2D.GraphicsPath();
        int d = r.Height;
        p.AddArc(r.Left, r.Top, d, d, 90, 180);
        p.AddArc(r.Right - d, r.Top, d, d, 270, 180);
        p.CloseFigure();
        return p;
    }

    /// Dragged past the edge, it comes back: some of it always shows on a screen.
    void Keep()
    {
        var wa = Screen.FromPoint(new Point(Left + Width / 2, Top + Height / 2)).WorkingArea;
        var x = Math.Clamp(Left, wa.Left, wa.Right - Width);
        var y = Math.Clamp(Top, wa.Top, wa.Bottom - Height);
        if (x != Left || y != Top) Location = new Point(x, y);
    }

    public void SetLeft(double s)
    {
        var t = $"Time's up: save and quit · {(int)s / 60}:{(int)s % 60:00}";
        if (t != text) { text = t; Invalidate(); }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        using var grip = new SolidBrush(Color.FromArgb(150, 255, 255, 255));
        for (int row = 0; row < 3; row++)                   // a grip: drag here (anywhere works)
            for (int col = 0; col < 2; col++)
                g.FillEllipse(grip, (22 + col * 7) * k, (19 + row * 7) * k, 4 * k, 4 * k);
        using var f = new Font("Segoe UI", 15f, FontStyle.Bold);
        using var c = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(text, f, Brushes.White, new RectangleF(30 * k, 0, Width - 44 * k, Height), c);
    }

    /// The whole pill is a handle: Windows moves it, without activating it.
    protected override void WndProc(ref Message m)
    {
        const int WM_NCHITTEST = 0x84, HTCAPTION = 2, WM_NCLBUTTONDBLCLK = 0xA3, WM_MOUSEACTIVATE = 0x21, MA_NOACTIVATE = 3;
        if (m.Msg == WM_MOUSEACTIVATE) { m.Result = MA_NOACTIVATE; return; }
        if (m.Msg == WM_NCLBUTTONDBLCLK) return;            // no maximize on a double-click
        base.WndProc(ref m);
        if (m.Msg == WM_NCHITTEST) m.Result = HTCAPTION;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && Tag == null) e.Cancel = true;
        base.OnFormClosing(e);
    }
}

/// Covers one screen in the last minute of the grace. Alt+F4 is refused; only the app closes it.
sealed class Cover : Form
{
    readonly Label sub;
    readonly Button? ask;

    public Cover(Screen s, Action done, Action askMore)
    {
        FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual; Bounds = s.Bounds;
        TopMost = true; ShowInTaskbar = false; BackColor = Color.FromArgb(14, 17, 22); ForeColor = Color.White;
        int w = s.Bounds.Width, h = s.Bounds.Height;
        Controls.Add(new Label { Text = "Time's up", Font = new Font("Segoe UI", 44, FontStyle.Bold), AutoSize = false,
            TextAlign = ContentAlignment.MiddleCenter, Bounds = new Rectangle(0, h / 2 - 170, w, 100) });
        sub = new Label { Font = new Font("Segoe UI", 20), AutoSize = false, TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = Color.FromArgb(220, 224, 232), Bounds = new Rectangle(0, h / 2 - 60, w, 80) };
        Controls.Add(sub);
        if (s.Primary)
        {
            var lockNow = new Button { Text = "I've saved, lock now", Font = new Font("Segoe UI", 16), Size = new Size(320, 64),
                Location = new Point(w / 2 - 330, h / 2 + 50), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(44, 107, 224), ForeColor = Color.White };
            lockNow.Click += (_, _) => done();
            ask = new Button { Text = "Ask for more time", Font = new Font("Segoe UI", 16), Size = new Size(320, 64),
                Location = new Point(w / 2 + 10, h / 2 + 50), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(40, 44, 52), ForeColor = Color.White };
            ask.Click += (_, _) => askMore();
            Controls.Add(lockNow); Controls.Add(ask);
        }
    }

    public void SetLeft(double s, bool asked)
    {
        sub.Text = $"Save now. Games close and the PC locks in {(int)s / 60}:{(int)s % 60:00}.";
        if (ask != null) { ask.Enabled = !asked; ask.Text = asked ? "Asked: waiting" : "Ask for more time"; }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && Tag == null) e.Cancel = true;
        base.OnFormClosing(e);
    }
}

sealed class Agent : Form
{
    public const string Version = "0.8.5";
    readonly Config cfg;
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
    readonly HttpClient wait = new() { Timeout = TimeSpan.FromSeconds(45) };
    readonly Pads pads = new();
    readonly System.Windows.Forms.Timer padTimer = new() { Interval = 1000 };
    readonly System.Windows.Forms.Timer reportTimer = new() { Interval = 15000 };
    readonly System.Windows.Forms.Timer second = new() { Interval = 1000 };
    readonly NotifyIcon tray = new();
    readonly ToolStripMenuItem itLeft = new() { Enabled = false }, itStart = new("Start my time…"),
        itMore = new("Ask for more time"), itPause = new("Ask to pause"), itResume = new("Resume"), itDone = new("I'm done: close my games and lock");
    readonly HashSet<long> done = new();
    readonly StatusPanel panel;
    readonly bool updated;
    readonly SynchronizationContext ui;
    Reply? last;
    DateTime lastOk = DateTime.MinValue, graceEnds;
    List<GraceBar>? bars;
    List<Cover>? covers;
    double sessionStart;
    bool sending, asleep, greeted, warned5, warned1, muted, wasMuted;
    string warnedFor = "", endedFor = "", iconKey = "";

    public Agent(Config cfg, bool updated)
    {
        this.cfg = cfg;
        this.updated = updated;
        ui = SynchronizationContext.Current!;
        foreach (var c in new[] { http, wait })
        {
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", cfg.token);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("PcAgent/" + Version);
        }
        ShowInTaskbar = false; FormBorderStyle = FormBorderStyle.None; Opacity = 0; Size = new Size(1, 1);

        panel = new StatusPanel(this);
        var menu = new ContextMenuStrip();
        itLeft.Font = new Font(itLeft.Font, FontStyle.Bold);
        itLeft.Enabled = true;
        itLeft.Click += (_, _) => panel.Toggle();
        itStart.Click += (_, _) => panel.Open();
        itMore.Click += async (_, _) => await Ask("more");
        itPause.Click += async (_, _) => await Ask("pause");
        itResume.Click += async (_, _) => await Ask("resume");
        itDone.Click += async (_, _) =>
        {
            if (MessageBox.Show("Close your games and lock the PC now?", "PC time", MessageBoxButtons.YesNo) == DialogResult.Yes) await Done();
        };
        menu.Items.AddRange(new ToolStripItem[] { itLeft, new ToolStripSeparator(), itStart, itMore, itPause, itResume, itDone,
            new ToolStripSeparator(), new ToolStripMenuItem("PC companion " + Version) { Enabled = false } });
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) panel.Toggle(); };
        tray.Visible = true;
        UpdateTray();

        padTimer.Tick += (_, _) => pads.Poll();
        reportTimer.Tick += async (_, _) => await Report(null);
        second.Tick += (_, _) => Second();
        SystemEvents.SessionEnding += (_, e) => Goodbye(e.Reason == SessionEndReasons.Logoff ? "logoff" : "shutdown");
        SystemEvents.PowerModeChanged += (_, e) =>
        {
            if (e.Mode == PowerModes.Suspend) { asleep = true; Goodbye("sleep"); }
            else if (e.Mode == PowerModes.Resume) { asleep = false; _ = Report(null); }
        };
        padTimer.Start(); reportTimer.Start(); second.Start();
        Shortcut();
        _ = Report(null);
        _ = PollLoop();
    }

    protected override void SetVisibleCore(bool value) => base.SetVisibleCore(false);   // never shown

    protected override void Dispose(bool disposing)
    {
        if (disposing) { Sound(false); tray.Visible = false; tray.Dispose(); }
        base.Dispose(disposing);
    }

    string Url(string path) => cfg.url.TrimEnd('/') + path;
    bool Online => DateTime.UtcNow - lastOk < TimeSpan.FromSeconds(60);
    Sess? S => last?.session;
    double GraceLeft => Math.Max(0, (graceEnds - DateTime.UtcNow).TotalSeconds);

    public int GraceMinutes => last?.grace_minutes ?? 5;
    public (Reply? reply, bool online, double graceLeft) Snapshot() => (last, Online, GraceLeft);

    public static string Mins(double s)
    {
        var m = (int)Math.Round(Math.Max(0, s) / 60);
        return m < 60 ? $"{m} min" : $"{m / 60} h" + (m % 60 > 0 ? $" {m % 60} min" : "");
    }

    string Status()
    {
        if (last == null) return Online ? "PC time is on." : "PC time can't reach the server yet.";
        var s = S;
        var t = s == null ? "No session: nothing is being timed."
            : s.state == "grace" ? $"Time's up. Save now: closing in {(int)GraceLeft / 60}:{(int)GraceLeft % 60:00}."
            : s.state == "paused" ? "The session is paused."
            : !last.counting ? $"{Mins(s.left_s)} left, not counting now (no input, or a free app)."
            : $"{Mins(s.left_s)} left" + (s.kid != null ? $" for {s.kid}." : ".");
        if (last.request != null) t += last.request.kind switch { "start" => " You asked to start.", "more" => " You asked for more time.", _ => " You asked for a pause." };
        if (!Online) t += " (Can't reach the server.)";
        return t;
    }

    // Tray -----------------------------------------------------------------------------------------------------------
    void UpdateTray()
    {
        var s = S;
        string text; Color bg;
        var grey = Color.FromArgb(95, 103, 117);
        if (last == null || !Online) { text = "?"; bg = grey; }
        else if (s == null) { text = ""; bg = grey; }
        else if (s.state == "grace") { text = "!"; bg = Color.FromArgb(190, 40, 40); }
        else if (s.state == "paused") { text = "II"; bg = Theme.Yellow; }
        else
        {
            var m = (int)Math.Ceiling(Math.Max(0, s.left_s) / 60);
            text = m >= 100 ? $"{m / 60}h" : m.ToString();
            // Yellow while the time isn't counting (idle, locked, a free app); otherwise by the time left.
            bg = !last.counting ? Theme.Yellow : m <= 5 ? Color.FromArgb(190, 40, 40) : m <= 10 ? Color.FromArgb(200, 110, 0) : Color.FromArgb(31, 138, 76);
        }
        var key = text + bg.ToArgb();
        if (key != iconKey)
        {
            var old = tray.Icon;
            tray.Icon = text == "" ? Theme.AppIcon(SystemInformation.SmallIconSize.Width) : MakeIcon(text, bg);
            old?.Dispose();
            iconKey = key;
        }
        var tip = "PC time: " + Status();
        tray.Text = tip.Length > 127 ? tip[..127] : tip;
        itLeft.Text = "Open PC time · " + (s == null ? "no session" : s.state == "grace" ? "time's up" : s.state == "paused" ? "paused" : Mins(s.left_s) + " left");
        var asked = last?.request?.kind;
        itStart.Visible = s == null;
        itStart.Enabled = last != null;
        itStart.Text = "Start my time…";
        itMore.Visible = s != null;
        itMore.Enabled = asked != "more";
        itMore.Text = asked == "more" ? "Asked for more time" : "Ask for more time";
        itPause.Visible = s?.state == "running";
        itPause.Enabled = asked != "pause";
        itResume.Visible = s?.state == "paused";
        itDone.Visible = s != null;
    }

    static Icon MakeIcon(string text, Color bg)
    {
        int sz = Math.Max(16, SystemInformation.SmallIconSize.Width);
        using var bmp = new Bitmap(sz, sz);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var b = new SolidBrush(bg);
            g.FillEllipse(b, 0, 0, sz - 1, sz - 1);
            using var f = new Font("Segoe UI", sz * (text.Length <= 1 ? 0.72f : text.Length == 2 ? 0.6f : 0.44f), FontStyle.Bold, GraphicsUnit.Pixel);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            using var ink = new SolidBrush(bg == Theme.Yellow ? Color.FromArgb(30, 30, 30) : Color.White);   // dark on yellow reads better
            g.DrawString(text, f, ink, new RectangleF(0, sz / 16f, sz, sz), sf);
        }
        var h = bmp.GetHicon();
        try { return (Icon)Icon.FromHandle(h).Clone(); } finally { Native.DestroyIcon(h); }
    }

    // Talking to the server ------------------------------------------------------------------------------------------
    /// Synchronous on purpose: Windows gives a program a few seconds at sign-out or shutdown.
    void Goodbye(string why)
    {
        try { Send(why).Wait(TimeSpan.FromSeconds(3)); } catch { }
    }

    async Task Report(string? bye)
    {
        if (sending || asleep) return;
        sending = true;
        try { if (await Send(bye) is { } r) Apply(r); }
        catch { /* the network or the server is down: try again on the next tick */ }
        finally { sending = false; UpdateTray(); }
    }

    async Task<Reply?> Send(string? bye)
    {
        string? exe = null, name = null, title = null;
        var w = Native.GetForegroundWindow();
        if (w != IntPtr.Zero)
        {
            Native.GetWindowThreadProcessId(w, out var pid);
            if (Procs.Of(pid) is { } p) { exe = p.exe; name = p.name; }
            var sb = new StringBuilder(256);
            Native.GetWindowText(w, sb, sb.Capacity);
            title = sb.ToString();
        }
        var body = new Dictionary<string, object?>
        {
            ["exe"] = exe, ["name"] = name, ["title"] = title, ["idle_s"] = Math.Round(Native.KeyboardMouseIdle()),
            ["pad_idle_s"] = pads.Idle is { } pi ? Math.Round(pi) : null, ["pad"] = pads.Any, ["locked"] = Native.Locked(),
            ["user"] = Environment.UserName, ["version"] = Version, ["bye"] = bye, ["apps"] = bye == null ? Apps() : null,
        };
        var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var r = await http.PutAsync(Url("/pc/report"), content).ConfigureAwait(false);
        return r.IsSuccessStatusCode ? await r.Content.ReadFromJsonAsync<Reply>().ConfigureAwait(false) : null;
    }

    /// The programs with a window on the taskbar: what a parent might want to close.
    public static List<AppInfo> Apps()
    {
        var seen = new Dictionary<uint, AppInfo>();
        Native.EnumWindows((h, _) =>
        {
            if (!Native.IsWindowVisible(h) || Native.GetWindow(h, 4 /* GW_OWNER */) != IntPtr.Zero) return true;
            if ((Native.GetWindowLong(h, -20 /* GWL_EXSTYLE */) & 0x80 /* WS_EX_TOOLWINDOW */) != 0) return true;
            if (Native.DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out var cloaked, 4) == 0 && cloaked != 0) return true;
            var sb = new StringBuilder(256);
            if (Native.GetWindowText(h, sb, sb.Capacity) == 0) return true;
            Native.GetWindowThreadProcessId(h, out var pid);
            if (seen.ContainsKey(pid) || Procs.Of(pid) is not { } p || Procs.Hidden.Contains(p.exe)) return true;
            seen[pid] = new AppInfo(p.exe, (int)pid, sb.ToString(), p.name);
            return seen.Count < 40;
        }, IntPtr.Zero);
        return seen.Values.ToList();
    }

    async Task PollLoop()
    {
        while (true)
        {
            try
            {
                if (asleep) { await Task.Delay(5000); continue; }
                using var r = await wait.GetAsync(Url("/pc/wait"));
                if (r.StatusCode == HttpStatusCode.Unauthorized) { await Task.Delay(60000); continue; }
                if (r.IsSuccessStatusCode && await r.Content.ReadFromJsonAsync<Reply>() is { } rep) { Apply(rep); UpdateTray(); }
                else await Task.Delay(10000);
            }
            catch { await Task.Delay(10000); }
        }
    }

    /// The Parent window's call: the PIN and one action. Returns the HTTP status (0: the server can't be reached),
    /// the reply, and a sentence for the parent when it didn't work.
    public async Task<(int code, Reply? reply, string error)> AsParent(string pin, string action, Dictionary<string, object?>? extra = null)
    {
        var b = new Dictionary<string, object?>(extra ?? new()) { ["pin"] = pin, ["action"] = action };
        try
        {
            using var r = await http.PostAsJsonAsync(Url("/pc/parent"), b);
            var code = (int)r.StatusCode;
            var text = await r.Content.ReadAsStringAsync();
            if (r.IsSuccessStatusCode)
            {
                var rep = JsonSerializer.Deserialize<Reply>(text);
                if (rep != null) { Apply(rep); UpdateTray(); }
                return (code, rep, "");
            }
            string error = "That didn't work.";
            try
            {
                using var j = JsonDocument.Parse(text);
                var root = j.RootElement;
                error = code switch
                {
                    400 => root.TryGetProperty("error", out var bad) ? "Not saved: " + bad.GetString() : error,
                    403 => root.TryGetProperty("tries_left", out var n) ? $"Wrong PIN. {n.GetInt32()} more tries before it locks for 10 minutes." : "Wrong PIN.",
                    429 => root.TryGetProperty("wait_s", out var w) ? $"Too many wrong PINs. Try again in {Math.Ceiling(w.GetDouble() / 60)} min." : "Too many wrong PINs.",
                    409 => root.TryGetProperty("error", out var e) ? char.ToUpper(e.GetString()![0]) + e.GetString()![1..] + "." : "Not now.",
                    _ => error,
                };
            }
            catch { }
            return (code, null, error);
        }
        catch { return (0, null, "Can't reach the server."); }
    }

    int offlineFails;
    DateTime offlineLockedUntil;

    /// With the server down: checks the PIN against the hash the server last sent, with its own limit on tries.
    public bool PinOffline(string pin, out string why)
    {
        why = "";
        if (DateTime.UtcNow < offlineLockedUntil) { why = "Too many wrong PINs. Try again in a few minutes."; return false; }
        var rec = last?.pin ?? LoadPin();
        if (rec == null) { why = "Can't reach the server, and no parent PIN is known on this PC yet."; return false; }
        try
        {
            var h = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pin), Convert.FromHexString(rec.salt),
                rec.iter, System.Security.Cryptography.HashAlgorithmName.SHA256, 32);
            if (System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(h, Convert.FromHexString(rec.hash))) { offlineFails = 0; return true; }
        }
        catch { }
        if (++offlineFails >= 5) { offlineFails = 0; offlineLockedUntil = DateTime.UtcNow.AddMinutes(10); }
        why = "Wrong PIN.";
        return false;
    }

    static string PinPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PcCompanion", "pin.json");
    string pinSaved = "";

    /// Keeps the server's copy of the PIN hash on disk, so it's there for a parent when the app starts offline.
    void SavePin(PinRec? rec)
    {
        var json = rec == null ? "" : JsonSerializer.Serialize(rec);
        if (json == pinSaved) return;
        pinSaved = json;
        try { if (rec == null) File.Delete(PinPath); else File.WriteAllText(PinPath, json); } catch { }
    }

    /// Puts the "PC time" shortcut on the desktop once (an app updated from the page never ran the new install.ps1).
    /// A marker file remembers it, so a shortcut someone deleted stays deleted.
    static void Shortcut()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PcCompanion");
        var marker = Path.Combine(dir, "shortcut.done");
        if (File.Exists(marker)) return;
        try
        {
            var lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "PC time.lnk");
            if (!File.Exists(lnk))
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
                dynamic sc = shell.CreateShortcut(lnk);
                sc.TargetPath = Environment.ProcessPath; sc.Arguments = "--show"; sc.IconLocation = Environment.ProcessPath + ",0";
                sc.WorkingDirectory = dir; sc.Description = "PC time: how long is left, and the parent controls";
                sc.Save();
            }
            File.WriteAllText(marker, "");
        }
        catch { }
    }

    static PinRec? LoadPin() { try { return JsonSerializer.Deserialize<PinRec>(File.ReadAllText(PinPath)); } catch { return null; } }

    /// A parent closed the app from the Parent window: say goodbye so the page doesn't raise the silent alert.
    public void Quit()
    {
        Goodbye("parent");
        HideGrace();
        tray.Visible = false;
        Application.Exit();
    }

    /// Opens the status window from any thread (the shortcut's signal arrives on its own): the hidden main form may
    /// never get a window handle, so this posts to the UI thread's context instead of BeginInvoke.
    public void ShowPanel() => ui.Post(_ => panel.Open(), null);

    /// A kid starts their own session from the window: today's default length, no parent needed (from 0.7.0).
    public async Task StartNow(string? kid)
    {
        try
        {
            using var r = await http.PostAsJsonAsync(Url("/pc/start"), new { kid });
            if (r.IsSuccessStatusCode && await r.Content.ReadFromJsonAsync<Reply>() is { } rep) { Apply(rep); UpdateTray(); }
            else await Report(null);
        }
        catch { Note.Show("Couldn't reach the server. Try again in a minute.", 8); }
    }

    public async Task Ask(string kind)
    {
        try
        {
            using var r = await http.PostAsJsonAsync(Url("/pc/request"), new { kind });
            if (await r.Content.ReadFromJsonAsync<Reply>() is { } rep) { Apply(rep); UpdateTray(); }
            if (r.IsSuccessStatusCode)
                Note.Show(kind == "resume" ? "The session is running again." : "Asked. A parent will answer from their phone.", 8);
        }
        catch { Note.Show("Couldn't reach the server. Try again in a minute.", 8); }
    }

    /// The kid stops: the server ends the session, and this PC closes the session's games and locks.
    public async Task Done()
    {
        var apps = S?.apps ?? new List<string>();
        try { using var r = await http.PostAsJsonAsync(Url("/pc/request"), new { kind = "done" }); } catch { }
        EndSession(apps);
        await Report(null);
    }

    // What the server says -------------------------------------------------------------------------------------------
    void Apply(Reply r)
    {
        last = r;
        lastOk = DateTime.UtcNow;
        SavePin(r.pin);
        foreach (var c in r.commands)
            if (done.Add(c.id)) { try { Run(c); } catch { } }
        if (done.Count > 200) done.Clear();
        var s = r.session;
        if (s != null) sessionStart = s.start;
        if (s?.state == "grace" && s.grace_left_s is { } g) graceEnds = DateTime.UtcNow.AddSeconds(g);
        if (s == null || s.state != "grace") HideGrace();
        if (!greeted)
        {
            greeted = true;
            if (updated) Note.Show($"PC time updated to {Version}.", 8);
            else tray.ShowBalloonTip(8000, "PC time is on", Status() + " Click the icon by the clock for more.", ToolTipIcon.Info);
        }
        if (s != null && s.state == "running")
        {
            if (warnedFor != s.id) { warnedFor = s.id; warned5 = s.left_s <= 300; warned1 = s.left_s <= 60; }
            if (s.left_s > 300) warned5 = false;
            if (s.left_s > 60) warned1 = false;
            if (s.left_s <= 60 && !warned1) { warned1 = warned5 = true; Warn("1 minute left. Get to a save point now."); }
            else if (s.left_s <= 300 && !warned5) { warned5 = true; Warn("5 minutes left. Find a place to save."); }
        }
        Second();
        if (panel.Visible) panel.Refill();
    }

    void Run(Cmd c)
    {
        switch (c.action)
        {
            case "message":
                if (c.value.ValueKind == JsonValueKind.String) Note.Show(c.value.GetString()!, c.brief ? 8 : 30);   // a parent's own message stays longer
                break;
            case "close":
                if (c.value.ValueKind == JsonValueKind.Number) CloseApp(c.value.GetInt32());
                break;
            case "end":
                var apps = c.value.ValueKind == JsonValueKind.Array
                    ? c.value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
                    : new List<string>();
                EndSession(apps);
                break;
            case "lock":
                Native.LockWorkStation();
                break;
            case "screenshot":
                _ = Screenshot();
                break;
            case "update":
                if (c.value.ValueKind == JsonValueKind.Object && c.value.TryGetProperty("sha256", out var sha) && c.value.TryGetProperty("version", out var ver))
                    _ = Update(ver.GetString() ?? "", sha.GetString() ?? "");
                break;
            case "signout":
                Note.Show("A parent is signing this PC out in 15 seconds. Save your work.", 15);
                Later(15, () => Native.ExitWindowsEx(0 /* EWX_LOGOFF */, 0));
                break;
            case "restart":
            case "shutdown":
                var restart = c.action == "restart";
                var psi = new ProcessStartInfo("shutdown.exe") { CreateNoWindow = true, UseShellExecute = false };
                foreach (var a in new[] { restart ? "/r" : "/s", "/t", "30", "/c",
                    $"A parent is {(restart ? "restarting" : "shutting down")} this PC in 30 seconds. Save your work." })
                    psi.ArgumentList.Add(a);
                Process.Start(psi);
                break;
        }
    }

    static void Later(int seconds, Action a)
    {
        var t = new System.Windows.Forms.Timer { Interval = seconds * 1000 };
        t.Tick += (_, _) => { t.Stop(); t.Dispose(); a(); };
        t.Start();
    }

    static void CloseApp(int pid)
    {
        if (pid == Environment.ProcessId) return;
        var p = Process.GetProcessById(pid);
        var info = Procs.Of((uint)pid, fresh: true);
        if (info is { } i && Procs.Hidden.Contains(i.exe)) return;
        Note.Show($"A parent closed {info?.name ?? info?.exe ?? "an app"}.", 15);
        Close(new List<Process> { p });
    }

    /// Asks each window to close, then ends whatever is still running 5 s later (and its child processes).
    static void Close(List<Process> procs)
    {
        foreach (var p in procs) { try { p.CloseMainWindow(); } catch { } }
        _ = Task.Run(async () =>
        {
            await Task.Delay(5000);
            foreach (var p in procs) { try { if (!p.HasExited) p.Kill(true); } catch { } }
        });
    }

    /// The end of a session: the apps used in it close, the PC locks, and the sound comes back for whoever's next.
    /// What closes: every program that was in front during the session; every program with a window that started
    /// during it (a game whose window Windows never reported as in front); and everything those started (Minecraft is
    /// javaw.exe, started by its launcher: closing the launcher alone leaves the game running). Never Windows' own
    /// parts or this app.
    void EndSession(List<string> apps)
    {
        HideGrace();
        var set = new HashSet<string>(apps, StringComparer.OrdinalIgnoreCase);
        var me = Process.GetCurrentProcess().SessionId;
        var since = sessionStart > 0 ? DateTimeOffset.FromUnixTimeSeconds((long)sessionStart).LocalDateTime.AddSeconds(-5) : DateTime.MaxValue;
        var all = Process.GetProcesses().Where(p => p.SessionId == me && p.Id != Environment.ProcessId).ToDictionary(p => p.Id);
        static DateTime? Started(Process p) { try { return p.StartTime; } catch { return null; } }
        bool Closable(Process p) => Procs.Of((uint)p.Id, fresh: true) is { } i && !Procs.Hidden.Contains(i.exe);
        var pick = new HashSet<int>();
        foreach (var p in all.Values)
            if (Procs.Of((uint)p.Id, fresh: true) is { } i && set.Contains(i.exe) && !Procs.Hidden.Contains(i.exe)) pick.Add(p.Id);
        foreach (var a in Apps())
            if (all.TryGetValue(a.pid, out var p) && Started(p) is { } st && st >= since && Closable(p)) pick.Add(a.pid);
        // Their children, grandchildren and so on, when the child started after its parent (not a reused id).
        var parents = Native.Parents();
        var queue = new Queue<int>(pick);
        while (queue.Count > 0)
        {
            var parent = queue.Dequeue();
            var pst = all.TryGetValue(parent, out var pp) ? Started(pp) : null;
            foreach (var (child, par) in parents)
                if (par == parent && !pick.Contains(child) && all.TryGetValue(child, out var c) && Closable(c)
                    && pst is { } ps && Started(c) is { } cs && cs >= ps)
                { pick.Add(child); queue.Enqueue(child); }
        }
        Close(pick.Select(id => all[id]).ToList());
        Native.LockWorkStation();
        Sound(false);
    }

    // The grace ------------------------------------------------------------------------------------------------------
    void Second()
    {
        var s = S;
        if (s?.state != "grace") { HideGrace(); return; }
        var left = GraceLeft;
        if (left <= 0)
        {
            if (endedFor != s.id) { endedFor = s.id; EndSession(s.apps); }
            return;
        }
        Sound(true);                                       // again every second: the volume keys can't undo it
        bars ??= new List<GraceBar> { new GraceBar() };
        foreach (var b in bars) if (!b.Visible) b.Show();
        foreach (var b in bars) { b.SetLeft(left); b.TopMost = true; }
        if (panel.Visible) panel.Refill();
        if (left <= 60 && covers == null)
        {
            covers = Screen.AllScreens.Select(sc => new Cover(sc, () => _ = Done(), () => _ = Ask("more"))).ToList();
            foreach (var c in covers) c.Show();
        }
        if (covers != null)
        {
            foreach (var c in covers) { c.SetLeft(left, last?.request?.kind == "more"); c.TopMost = true; }
            if (Form.ActiveForm is not Cover) covers.FirstOrDefault(c => Screen.FromControl(c).Primary)?.Activate();
        }
        if (left > 60) UpdateTray();
    }

    void HideGrace()
    {
        if (bars != null) { foreach (var b in bars) { b.Tag = true; b.Close(); } bars = null; }
        if (covers != null) { foreach (var c in covers) { c.Tag = true; c.Close(); } covers = null; }
        Sound(false);
    }

    /// Mutes the speakers for the grace; puts back what was there before.
    void Sound(bool mute)
    {
        if (mute && !muted) { wasMuted = Audio.Muted(); muted = true; }
        if (mute) Audio.Mute(true);
        else if (muted) { Audio.Mute(wasMuted); muted = false; }
    }

    void Warn(string text)
    {
        Note.Show(text, 20, warn: true);
    }

    // A parent's look at the screen ---------------------------------------------------------------------------------
    /// One picture of the screen the window in front is on, scaled to at most 1600 pixels wide, sent as a JPEG. It
    /// copies what Windows has already drawn (one BitBlt, off the UI thread, at low priority) and touches no window,
    /// so the game keeps focus and keeps running. A game in exclusive fullscreen, or video with copy protection, can
    /// come out black.
    async Task Screenshot()
    {
        try
        {
            var jpeg = await Task.Run(() =>
            {
                var th = Thread.CurrentThread;
                var was = th.Priority;
                th.Priority = ThreadPriority.BelowNormal;
                try
                {
                    var w = Native.GetForegroundWindow();
                    var b = (w != IntPtr.Zero ? Screen.FromHandle(w) : Screen.PrimaryScreen!).Bounds;
                    using var full = new Bitmap(b.Width, b.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                    using (var g = Graphics.FromImage(full)) g.CopyFromScreen(b.Left, b.Top, 0, 0, b.Size, CopyPixelOperation.SourceCopy);
                    var scale = Math.Min(1.0, 1600.0 / b.Width);
                    using var small = new Bitmap(Math.Max(1, (int)(b.Width * scale)), Math.Max(1, (int)(b.Height * scale)), System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                    using (var g = Graphics.FromImage(small))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawImage(full, 0, 0, small.Width, small.Height);
                    }
                    var codec = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
                    using var ps = new System.Drawing.Imaging.EncoderParameters(1);
                    ps.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 72L);
                    using var ms = new MemoryStream();
                    small.Save(ms, codec, ps);
                    return ms.ToArray();
                }
                finally { th.Priority = was; }
            });
            using var content = new ByteArrayContent(jpeg);
            content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            using var r = await wait.PutAsync(Url("/pc/screenshot"), content);
        }
        catch { /* the page shows no picture; the parent can try again */ }
    }

    // Updating itself ------------------------------------------------------------------------------------------------
    /// Fetches the newest app from the server, checks it against the SHA-256 the server sent, swaps it in (Windows lets
    /// a running exe be renamed, not overwritten) and starts it; the new copy waits for this one to exit.
    async Task Update(string version, string sha256)
    {
        try
        {
            var bytes = await wait.GetByteArrayAsync(Url("/pc/agent"));
            if (!Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).Equals(sha256, StringComparison.OrdinalIgnoreCase))
            {
                Note.Show("The update didn't download cleanly. Try again from the page.", 10);
                return;
            }
            var exe = Environment.ProcessPath!;
            var dir = Path.GetDirectoryName(exe)!;
            string fresh = Path.Combine(dir, "PcAgent.new.exe"), old = Path.Combine(dir, "PcAgent.old.exe");
            await File.WriteAllBytesAsync(fresh, bytes);
            if (File.Exists(old)) File.Delete(old);
            File.Move(exe, old);
            File.Move(fresh, exe);
            Process.Start(new ProcessStartInfo(exe, $"--after {Environment.ProcessId}") { UseShellExecute = false });
            tray.Visible = false;
            Application.Exit();
        }
        catch
        {
            Note.Show($"Couldn't update to {version}. The app keeps running as {Version}.", 10);
        }
    }
}

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        // Started by its own update: wait for the old copy to exit, then tidy it away.
        var updated = args.Length == 2 && args[0] == "--after" && int.TryParse(args[1], out _);
        if (updated)
        {
            try { Process.GetProcessById(int.Parse(args[1])).WaitForExit(15000); } catch { }
            try { File.Delete(Path.Combine(Path.GetDirectoryName(Environment.ProcessPath!)!, "PcAgent.old.exe")); } catch { }
        }
        var show = args.Contains("--show");
        using var one = new Mutex(true, @"Local\PcCompanionAgent", out var first);
        if (!first)
        {
            // Already running in this session (the desktop shortcut, a second double-click): ask it to show its window.
            try
            {
                using var signal = EventWaitHandle.OpenExisting(@"Local\PcCompanionShow");
                foreach (var p in Process.GetProcessesByName("PcAgent")) if (p.Id != Environment.ProcessId) Native.AllowSetForegroundWindow(p.Id);
                signal.Set();
            }
            catch { }
            return;
        }
        ApplicationConfiguration.Initialize();
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PcCompanion", "config.json");
        Config? cfg = null;
        try { cfg = JsonSerializer.Deserialize<Config>(File.ReadAllText(path)); } catch { }
        if (cfg is null || string.IsNullOrEmpty(cfg.url) || string.IsNullOrEmpty(cfg.token))
        {
            MessageBox.Show($"PC time isn't set up for this Windows account: {path} is missing or unreadable.\n\n"
                + "Run install.ps1 from the parent page, signed in as this account.", "PC time", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\PcCompanionShow");
        var agent = new Agent(cfg, updated);
        new Thread(() =>
        {
            while (showSignal.WaitOne())
                agent.ShowPanel();
        }) { IsBackground = true }.Start();
        if (show) agent.ShowPanel();
        Application.Run(agent);
    }
}
