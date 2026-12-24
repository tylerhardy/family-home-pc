using System.Diagnostics;
using PcAgent;
using Xunit;

namespace PcAgent.Tests;

public class SessionLockTests
{
    static byte[] Record(int level, int flags)
    {
        var b = new byte[24];
        BitConverter.GetBytes(level).CopyTo(b, 0);
        BitConverter.GetBytes(flags).CopyTo(b, 16);
        return b;
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(-1, null)]              // Windows doesn't know
    public void The_flag_says_locked_or_not(int flags, bool? locked) => Assert.Equal(locked, SessionLock.Parse(Record(1, flags)));

    [Fact]
    public void An_unknown_or_short_record_says_nothing()
    {
        Assert.Null(SessionLock.Parse([]));
        Assert.Null(SessionLock.Parse(Record(2, 0)));
    }

    /// On Windows only (CI and the release build): the record is this session's, so the offsets are right.
    [Fact]
    public void On_windows_the_record_is_this_sessions()
    {
        if (!OperatingSystem.IsWindows()) return;
        var b = SessionLock.Read();
        Assert.True(b.Length >= 20, $"{b.Length} bytes");
        Assert.Equal(1, BitConverter.ToInt32(b, 0));
        Assert.Equal(Process.GetCurrentProcess().SessionId, BitConverter.ToInt32(b, 8));
        Assert.InRange(BitConverter.ToInt32(b, 16), -1, 1);
    }
}
