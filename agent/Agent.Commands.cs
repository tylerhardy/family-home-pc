namespace PcAgent;

sealed partial class Agent
{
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
}
