namespace PcAgent;

static class Format
{
    /// "25 min", "1 h", "1 h 5 min"; rounded to the minute, never negative.
    public static string Mins(double s)
    {
        var m = (int)Math.Round(Math.Max(0, s) / 60);
        return m < 60 ? $"{m} min" : $"{m / 60} h" + (m % 60 > 0 ? $" {m % 60} min" : "");
    }
}
