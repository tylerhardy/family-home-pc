namespace PcAgent;

/// Watches up to four XInput controllers (Xbox, and most others through Steam Input) once a second. A stick resting
/// off-centre or drifting would change the packet number forever, so only a button, a trigger pulled past a small
/// step, or a stick moved past the deadzone counts as use.
sealed class Pads
{
    const int Dead = 7849, TriggerStep = 30, StickStep = 3000;
    readonly Native.XINPUT_GAMEPAD?[] last = new Native.XINPUT_GAMEPAD?[4];
    DateTime lastUse = DateTime.MinValue;
    public bool Any { get; private set; }

    public void Poll()
    {
        bool any = false;
        for (int i = 0; i < 4; i++)
        {
            int r;
            Native.XINPUT_STATE s;
            try { r = Native.XInputGetState(i, out s); } catch (DllNotFoundException) { return; }
            if (r != 0) { last[i] = null; continue; }
            any = true;
            var g = s.Gamepad;
            if (last[i] is { } p && Used(p, g)) lastUse = DateTime.UtcNow;
            last[i] = g;
        }
        Any = any;
    }

    static bool Used(Native.XINPUT_GAMEPAD p, Native.XINPUT_GAMEPAD g) =>
        p.wButtons != g.wButtons
        || Math.Abs(p.bLeftTrigger - g.bLeftTrigger) > TriggerStep || Math.Abs(p.bRightTrigger - g.bRightTrigger) > TriggerStep
        || Moved(p.sThumbLX, p.sThumbLY, g.sThumbLX, g.sThumbLY) || Moved(p.sThumbRX, p.sThumbRY, g.sThumbRX, g.sThumbRY);

    static bool Moved(short px, short py, short gx, short gy)
    {
        bool outside = Math.Abs((int)gx) > Dead || Math.Abs((int)gy) > Dead;
        return outside && (Math.Abs(px - gx) > StickStep || Math.Abs(py - gy) > StickStep);
    }

    /// Seconds since a controller was last used, or null with none connected.
    public double? Idle => !Any ? null : lastUse == DateTime.MinValue ? 86400 : (DateTime.UtcNow - lastUse).TotalSeconds;
}
