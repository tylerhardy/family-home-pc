namespace PcAgent;

sealed partial class Agent
{
    // Tray -----------------------------------------------------------------------------------------------------------
    void UpdateTray()
    {
        var s = S;
        var (text, tone) = TrayLook.For(last, Online);
        var bg = Theme.Of(tone);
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
        if (tray.ContextMenuStrip?.Visible == true) return;   // reshaping an open menu can close it; it catches up when shut
        itLeft.Text = TrayLook.MenuLine(s);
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
}
