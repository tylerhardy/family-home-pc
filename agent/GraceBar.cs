namespace PcAgent;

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

    /// Back on top without taking focus. Form.TopMost would call SetWindowPos without SWP_NOACTIVATE, which took the
    /// focus every second and closed the tray menu and the status window as soon as they opened (0.8.5 and earlier).
    public void KeepOnTop() =>
        Native.SetWindowPos(Handle, (IntPtr)(-1) /* HWND_TOPMOST */, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 /* NOSIZE, NOMOVE, NOACTIVATE */);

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
