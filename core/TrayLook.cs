namespace PcAgent;

public enum Tone { Grey, Green, Orange, Red, Yellow }

/// What the tray icon shows: a short text (empty means the app's own icon) on a colour.
static class TrayLook
{
    public static (string text, Tone tone) For(Reply? last, bool online)
    {
        var s = last?.session;
        if (last == null || !online) return ("?", Tone.Grey);
        if (s == null) return ("", Tone.Grey);
        if (s.state == "grace") return ("!", Tone.Red);
        if (s.state == "paused") return ("II", Tone.Yellow);
        var m = (int)Math.Ceiling(Math.Max(0, s.left_s) / 60);
        var text = m >= 100 ? $"{m / 60}h" : m.ToString();
        // Yellow while the time isn't counting (idle, locked, a free app); otherwise by the time left.
        var tone = !last.counting ? Tone.Yellow : m <= 5 ? Tone.Red : m <= 10 ? Tone.Orange : Tone.Green;
        return (text, tone);
    }

    /// The menu's first line.
    public static string MenuLine(Sess? s) =>
        "Open PC time · " + (s == null ? "no session" : s.state == "grace" ? "time's up" : s.state == "paused" ? "paused" : Format.Mins(s.left_s) + " left");
}
