using PcAgent;
using Xunit;

namespace PcAgent.Tests;

public class SessionEndTests
{
    static readonly DateTime T0 = new(2026, 12, 16, 15, 0, 0);
    static readonly HashSet<string> Never = new(StringComparer.OrdinalIgnoreCase) { "explorer.exe", "PcAgent.exe", "ShellHost.exe" };
    static readonly Dictionary<int, int> NoParents = new();

    static HashSet<int> Pick(Dictionary<int, ProcInfo> all, string[] apps, int[]? windowed = null, Dictionary<int, int>? parents = null) =>
        SessionEnd.Pick(all, apps, windowed ?? Array.Empty<int>(), parents ?? NoParents, T0, Never);

    [Fact]
    public void Closes_the_programs_used_in_the_session_by_name_whatever_the_case()
    {
        var all = new Dictionary<int, ProcInfo> { [1] = new("Game.EXE", T0.AddHours(-3)), [2] = new("notepad.exe", T0.AddHours(-3)) };
        Assert.Equal(new[] { 1 }, Pick(all, new[] { "game.exe" }));
    }

    [Fact]
    public void Closes_a_windowed_program_started_during_the_session_but_not_one_started_before()
    {
        var all = new Dictionary<int, ProcInfo> { [1] = new("new.exe", T0.AddMinutes(5)), [2] = new("old.exe", T0.AddMinutes(-1)) };
        Assert.Equal(new[] { 1 }, Pick(all, Array.Empty<string>(), windowed: new[] { 1, 2 }));
    }

    [Fact]
    public void Minecraft_under_CurseForge_closes_with_it()
    {
        // CurseForge was in front, then started javaw.exe (Minecraft), which Windows reported as ShellHost.exe in front.
        var all = new Dictionary<int, ProcInfo>
        {
            [10] = new("CurseForge.exe", T0.AddMinutes(1)),
            [11] = new("javaw.exe", T0.AddMinutes(3)),
            [12] = new("conhost.exe", T0.AddMinutes(3)),
        };
        var parents = new Dictionary<int, int> { [11] = 10, [12] = 11 };
        Assert.Equal(new[] { 10, 11, 12 }, Pick(all, new[] { "CurseForge.exe", "ShellHost.exe" }, parents: parents).Order());
    }

    [Fact]
    public void A_reused_parent_id_is_not_a_parent()
    {
        // Process 20 started after 21, so 21's recorded parent id belonged to something else that ended.
        var all = new Dictionary<int, ProcInfo> { [20] = new("game.exe", T0.AddMinutes(10)), [21] = new("other.exe", T0.AddMinutes(-30)) };
        Assert.Equal(new[] { 20 }, Pick(all, new[] { "game.exe" }, parents: new() { [21] = 20 }));
    }

    [Fact]
    public void Never_closes_Windows_parts_or_itself_even_when_used_or_a_child()
    {
        var all = new Dictionary<int, ProcInfo>
        {
            [1] = new("explorer.exe", T0.AddMinutes(1)), [2] = new("game.exe", T0.AddMinutes(1)), [3] = new("PcAgent.exe", T0.AddMinutes(2)),
        };
        Assert.Equal(new[] { 2 }, Pick(all, new[] { "explorer.exe", "game.exe" }, windowed: new[] { 1, 3 }, parents: new() { [3] = 2 }));
    }

    [Fact]
    public void A_process_Windows_wont_describe_is_left_alone()
    {
        var all = new Dictionary<int, ProcInfo> { [1] = new(null, T0.AddMinutes(1)), [2] = new("game.exe", null) };
        Assert.Empty(Pick(all, Array.Empty<string>(), windowed: new[] { 1, 2 }));
    }
}
