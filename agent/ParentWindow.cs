namespace PcAgent;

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
            (s.state == "paused" ? "paused" : s.state == "grace" ? "time's up" : $"{Format.Mins(s.left_s)} left");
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
        body.Controls.Add(Lbl($"{Format.Mins(s.allowed_s)} session, {Format.Mins(s.counted_s)} played."));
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
            body.Controls.Add(Lbl($"{(kid == "" ? "No name" : kid)}: today {Format.Mins(i.today.GetValueOrDefault(kid))} · 7 days {Format.Mins(i.week.GetValueOrDefault(kid))}"));
        body.Controls.Add(Lbl("Recent sessions", true));
        if (i.sessions.Count == 0) body.Controls.Add(Lbl("None yet."));
        var why = new Dictionary<string, string> { ["time"] = "time ran out", ["parent"] = "ended by a parent", ["kid"] = "stopped on their own",
            ["away"] = "left locked or asleep", ["logoff"] = "signed out", ["shutdown"] = "shut down", ["replaced"] = "a new one started" };
        foreach (var x in i.sessions)
        {
            var at = DateTimeOffset.FromUnixTimeSeconds((long)x.start).LocalDateTime;
            var l = Lbl($"{at:ddd h:mm tt} · {x.kid ?? "no name"} · {Format.Mins(x.counted_s)} · {why.GetValueOrDefault(x.why, x.why)}");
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
