namespace PcAgent;

/// One process as the closing rules see it: its program file (null if Windows wouldn't say) and when it started.
sealed record ProcInfo(string? exe, DateTime? started);

/// Which processes a session's end closes.
static class SessionEnd
{
    /// The programs used in the session (by file name), every windowed program started since the session began, and
    /// every descendant of those that started after its parent (an id Windows reused for something older isn't a child).
    /// Minecraft is why the last part exists: javaw.exe under CurseForge was left running when only CurseForge closed.
    /// Never anything in <paramref name="never"/> (Windows' own parts and this app).
    public static HashSet<int> Pick(IReadOnlyDictionary<int, ProcInfo> all, IEnumerable<string> sessionApps, IEnumerable<int> windowed,
        IReadOnlyDictionary<int, int> parentOf, DateTime since, ISet<string> never)
    {
        var used = new HashSet<string>(sessionApps, StringComparer.OrdinalIgnoreCase);
        bool Closable(ProcInfo p) => p.exe != null && !never.Contains(p.exe);
        var pick = new HashSet<int>();
        foreach (var (id, p) in all)
            if (Closable(p) && used.Contains(p.exe!)) pick.Add(id);
        foreach (var id in windowed)
            if (all.TryGetValue(id, out var p) && p.started is { } st && st >= since && Closable(p)) pick.Add(id);
        var queue = new Queue<int>(pick);
        while (queue.Count > 0)
        {
            var parent = queue.Dequeue();
            var pst = all.TryGetValue(parent, out var pp) ? pp.started : null;
            foreach (var (child, par) in parentOf)
                if (par == parent && !pick.Contains(child) && all.TryGetValue(child, out var c) && Closable(c)
                    && pst is { } ps && c.started is { } cs && cs >= ps)
                { pick.Add(child); queue.Enqueue(child); }
        }
        return pick;
    }
}
