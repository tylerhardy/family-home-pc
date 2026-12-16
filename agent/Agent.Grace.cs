namespace PcAgent;

sealed partial class Agent
{
    // The grace ------------------------------------------------------------------------------------------------------
    void Second()
    {
        var s = S;
        if (s?.state != "grace") { HideGrace(); return; }
        var left = GraceLeft;
        if (left <= 0)
        {
            if (endedFor != s.id) { endedFor = s.id; EndSession(s.apps); }
            return;
        }
        Sound(true);                                       // again every second: the volume keys can't undo it
        bars ??= new List<GraceBar> { new GraceBar() };
        foreach (var b in bars) if (!b.Visible) b.Show();
        foreach (var b in bars) { b.SetLeft(left); b.KeepOnTop(); }
        if (panel.Visible) panel.Refill();
        UpdateTray();
    }

    void HideGrace()
    {
        if (bars != null) { foreach (var b in bars) { b.Tag = true; b.Close(); } bars = null; }
        Sound(false);
    }

    /// Mutes the speakers for the grace; puts back what was there before.
    void Sound(bool mute)
    {
        if (mute && !muted) { wasMuted = Audio.Muted(); muted = true; }
        if (mute) Audio.Mute(true);
        else if (muted) { Audio.Mute(wasMuted); muted = false; }
    }

    static void Warn(string text)
    {
        Note.Show(text, 20, warn: true);
    }
}
