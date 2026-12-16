namespace PcAgent;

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
