using PcAgent;
using Xunit;

namespace PcAgent.Tests;

public class TrayLookTests
{
    static Reply Running(double leftS, bool counting = true, string state = "running") =>
        new() { session = new Sess { state = state, left_s = leftS }, counting = counting };

    [Theory]
    [InlineData(25 * 60, "25", Tone.Green)]
    [InlineData(10 * 60, "10", Tone.Orange)]
    [InlineData(5 * 60, "5", Tone.Red)]
    [InlineData(4 * 60 + 1, "5", Tone.Red)]                 // rounds up: 4:01 left shows 5
    [InlineData(120 * 60, "2h", Tone.Green)]
    public void Running_shows_the_minutes_left_coloured_by_time(double left, string text, Tone tone) =>
        Assert.Equal((text, tone), TrayLook.For(Running(left), online: true));

    [Fact]
    public void Not_counting_is_yellow_whatever_is_left() =>
        Assert.Equal(("3", Tone.Yellow), TrayLook.For(Running(3 * 60, counting: false), online: true));

    [Fact]
    public void Paused_grace_none_and_offline()
    {
        Assert.Equal(("II", Tone.Yellow), TrayLook.For(Running(600, state: "paused"), true));
        Assert.Equal(("!", Tone.Red), TrayLook.For(Running(0, state: "grace"), true));
        Assert.Equal(("", Tone.Grey), TrayLook.For(new Reply(), true));
        Assert.Equal(("?", Tone.Grey), TrayLook.For(Running(600), online: false));
        Assert.Equal(("?", Tone.Grey), TrayLook.For(null, true));
    }

    [Fact]
    public void Menu_line()
    {
        Assert.Equal("Open PC time · no session", TrayLook.MenuLine(null));
        Assert.Equal("Open PC time · 1 h 5 min left", TrayLook.MenuLine(new Sess { left_s = 65 * 60 }));
        Assert.Equal("Open PC time · time's up", TrayLook.MenuLine(new Sess { state = "grace" }));
    }

    [Theory]
    [InlineData(0, "0 min")]
    [InlineData(-30, "0 min")]
    [InlineData(29 * 60 + 40, "30 min")]
    [InlineData(60 * 60, "1 h")]
    [InlineData(95 * 60, "1 h 35 min")]
    public void Mins(double s, string want) => Assert.Equal(want, Format.Mins(s));
}
