namespace PcAgent;

sealed partial class Agent : Form
{
    public const string Version = "0.8.6";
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
}
