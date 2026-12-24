using System.Runtime.InteropServices;

namespace PcAgent;

/// Whether this Windows session is locked, as Windows itself records it. Windows 11 shows its lock screen on the
/// normal desktop until the sign-in prompt comes up, so looking at which desktop has the input misses it.
static class SessionLock
{
    const int CurrentSession = -1, SessionInfoEx = 25;      // WTS_CURRENT_SESSION, WTSSessionInfoEx

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "WTSQuerySessionInformationW")]
    static extern bool WTSQuerySessionInformation(IntPtr server, int session, int infoClass, out IntPtr buffer, out int bytes);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr memory);

    /// True or false when Windows says; null when it doesn't know or the call fails.
    public static bool? Locked() => Parse(Read());

    /// The raw WTSINFOEXW record for this session; empty if the call fails.
    internal static byte[] Read()
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, CurrentSession, SessionInfoEx, out var p, out var n)) return [];
        try { var b = new byte[n]; Marshal.Copy(p, b, 0, n); return b; }
        finally { WTSFreeMemory(p); }
    }

    /// WTSINFOEXW: Level at 0 (always 1), then, aligned to 8, SessionId at 8, SessionState at 12, SessionFlags at 16.
    internal static bool? Parse(byte[] b)
    {
        if (b.Length < 20 || BitConverter.ToInt32(b, 0) != 1) return null;
        return BitConverter.ToInt32(b, 16) switch { 0 => true, 1 => false, _ => null };     // WTS_SESSIONSTATE_LOCK, _UNLOCK
    }
}
