namespace PcAgent;

/// A process's program file name and its own description ("Minecraft Launcher"), cached by process id.
/// QueryFullProcessImageName works on an elevated process too, where Process.MainModule is refused.
static class Procs
{
    static readonly Dictionary<uint, (string exe, string? name)> cache = new();

    /// Windows' own parts and this app: never listed, never closed.
    public static readonly HashSet<string> Hidden = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "PcAgent.exe", "ApplicationFrameHost.exe", "TextInputHost.exe", "ShellExperienceHost.exe",
        "StartMenuExperienceHost.exe", "ShellHost.exe", "SearchHost.exe", "SearchApp.exe", "LockApp.exe", "SystemSettings.exe",
        "dwm.exe", "csrss.exe", "winlogon.exe", "svchost.exe", "sihost.exe", "ctfmon.exe", "RuntimeBroker.exe",
    };

    public static (string exe, string? name)? Of(uint pid, bool fresh = false)
    {
        if (!fresh && cache.TryGetValue(pid, out var c)) return c;
        if (cache.Count > 500) cache.Clear();
        string? path = null;
        var h = Native.OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (h != IntPtr.Zero)
        {
            try { var sb = new StringBuilder(1024); int n = sb.Capacity; if (Native.QueryFullProcessImageName(h, 0, sb, ref n)) path = sb.ToString(); }
            finally { Native.CloseHandle(h); }
        }
        string exe;
        string? name = null;
        if (path != null)
        {
            exe = Path.GetFileName(path);
            try { name = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim(); } catch { }
        }
        else
        {
            try { exe = Process.GetProcessById((int)pid).ProcessName + ".exe"; } catch { return null; }
        }
        var r = (exe, string.IsNullOrEmpty(name) ? null : name);
        cache[pid] = r;
        return r;
    }
}
