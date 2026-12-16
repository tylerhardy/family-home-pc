using System.Security.Cryptography;
using System.Text;

namespace PcAgent;

/// The parent PIN checked on the PC against the hash the server sent, for when the server can't be reached.
/// Five wrong in a row lock it for ten minutes, as on the server.
sealed class PinGuard
{
    readonly Func<DateTime> now;
    int fails;
    DateTime lockedUntil;

    public PinGuard(Func<DateTime>? now = null) => this.now = now ?? (() => DateTime.UtcNow);

    public static bool Matches(PinRec rec, string pin)
    {
        try
        {
            var h = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pin), Convert.FromHexString(rec.salt), rec.iter, HashAlgorithmName.SHA256, 32);
            return CryptographicOperations.FixedTimeEquals(h, Convert.FromHexString(rec.hash));
        }
        catch (FormatException) { return false; }            // a damaged record
        catch (ArgumentException) { return false; }          // an iteration count of 0 or less
    }

    public bool Check(PinRec? rec, string pin, out string why)
    {
        why = "";
        if (now() < lockedUntil) { why = "Too many wrong PINs. Try again in a few minutes."; return false; }
        if (rec == null) { why = "Can't reach the server, and no parent PIN is known on this PC yet."; return false; }
        if (Matches(rec, pin)) { fails = 0; return true; }
        if (++fails >= 5) { fails = 0; lockedUntil = now().AddMinutes(10); }
        why = "Wrong PIN.";
        return false;
    }
}
