namespace PcAgent;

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
        sub.Text = !online ? "Can't reach the server" : s == null ? "No session" : s.state == "paused" ? "Paused" : $"{Format.Mins(s.allowed_s)} session";
        var list = new List<(string text, bool primary, Action act)>();
        if (s == null)
        {
            ring = ("–", "no session", 0, Theme.Grey);
            var len = Format.Mins((r?.default_minutes ?? 30) * 60);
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
