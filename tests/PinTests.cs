using System.Security.Cryptography;
using System.Text;
using PcAgent;
using Xunit;

namespace PcAgent.Tests;

public class PinTests
{
    // The server's format: PBKDF2-SHA256, hex salt and hash, 32 bytes.
    static PinRec Rec(string pin, int iter = 1000)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pin), salt, iter, HashAlgorithmName.SHA256, 32);
        return new PinRec { salt = Convert.ToHexString(salt).ToLowerInvariant(), iter = iter, hash = Convert.ToHexString(hash).ToLowerInvariant() };
    }

    [Fact]
    public void Right_and_wrong()
    {
        var r = Rec("246810");
        Assert.True(PinGuard.Matches(r, "246810"));
        Assert.False(PinGuard.Matches(r, "246811"));
    }

    [Fact]
    public void A_damaged_record_never_matches()
    {
        Assert.False(PinGuard.Matches(new PinRec { salt = "zz", iter = 1000, hash = "00" }, "x"));
        Assert.False(PinGuard.Matches(new PinRec { salt = "00", iter = 0, hash = "00" }, "x"));
    }

    [Fact]
    public void Five_wrong_lock_it_for_ten_minutes_even_against_the_right_one()
    {
        var now = new DateTime(2026, 12, 16, 15, 0, 0);
        var g = new PinGuard(() => now);
        var r = Rec("246810");
        for (int i = 0; i < 5; i++) Assert.False(g.Check(r, "000000", out _));
        Assert.False(g.Check(r, "246810", out var why));
        Assert.Contains("Too many", why);
        now = now.AddMinutes(10).AddSeconds(1);
        Assert.True(g.Check(r, "246810", out _));
    }

    [Fact]
    public void A_right_PIN_resets_the_count()
    {
        var g = new PinGuard();
        var r = Rec("246810");
        for (int i = 0; i < 4; i++) g.Check(r, "000000", out _);
        Assert.True(g.Check(r, "246810", out _));
        for (int i = 0; i < 4; i++) Assert.False(g.Check(r, "000000", out var why) && why.Contains("Too many"));
        Assert.True(g.Check(r, "246810", out _));
    }

    [Fact]
    public void No_PIN_known()
    {
        Assert.False(new PinGuard().Check(null, "246810", out var why));
        Assert.Contains("no parent PIN", why);
    }
}
