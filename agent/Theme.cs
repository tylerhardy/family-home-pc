namespace PcAgent;

/// The app's look: the page's dark colours, Windows 11 rounded corners, sizes scaled for the screen's DPI.
static class Theme
{
    /// The tray icon's colours (darker than the window's, to read at 16 pixels).
    public static Color Of(Tone t) => t switch
    {
        Tone.Green => Color.FromArgb(31, 138, 76), Tone.Orange => Color.FromArgb(200, 110, 0), Tone.Red => Color.FromArgb(190, 40, 40),
        Tone.Yellow => Yellow, _ => Color.FromArgb(95, 103, 117),
    };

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
        try { int v = 2; _ = Native.DwmSetWindowAttribute(f.Handle, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref v, 4); } catch { }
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
