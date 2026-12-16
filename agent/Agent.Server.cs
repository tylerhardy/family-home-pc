namespace PcAgent;

sealed partial class Agent
{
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
}
