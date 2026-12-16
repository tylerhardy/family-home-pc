// PC companion, Windows app. Every 15 s it tells the server what is in front, which apps have windows open, how long
// since the keyboard, mouse or a controller was used, and whether the screen is locked. The server answers with the
// time left today, whether the timer is paused, and any commands a parent sent from the page; a long poll
// (GET /pc/wait) brings commands at once between reports.
//
// Nothing is timed or controlled outside a session, which a parent starts from the page. The kids see a round tray
// icon: the minutes left, II paused, ! time's up, a dash with no session. A kid starts their own session from its window
// (today's default length, one button per kid); the menu asks for more time or a pause, resumes, or ends the session. It warns at 5 and 1 minutes left; at time up a grace follows (the sound off, a
// countdown pill that can be dragged but not closed, to the end), and then the apps used in the session close and the PC locks.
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
namespace PcAgent;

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
