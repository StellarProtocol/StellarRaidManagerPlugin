using System;

namespace Stellar.RaidManager;

/// <summary>
/// Moonveil Valor Cyclone (boss buff 881950, 30.1 s): a heal check that ENDS IN AN EXPLOSION at the boss's spot
/// (skill 3340184, every time; hit at 7.8 m, safe at 8.3 m). This class = the whole decision: which phase, where the circle
/// is, whether a point is inside, where the nearest way out is and when the GET OUT card may chime. The tracker
/// (Rules.Moonveil.Boss.cs) feeds it one Frame per scan and turns the answers into the row / card / map.
/// <para><b>The centre follows the boss up to the blast</b>, it is not frozen when the circle turns red: an Iaido Slash near the
/// end moves the boss up to 33 m, the last jump about 1.2 s before the blast (recordings 12-29).</para>
/// <para><b>Held</b>: with Illusion Clones the boss vanishes ~2 s before its cyclone explodes, so a missing boss / position, or a
/// buff that goes early while clones are up, keeps the last known spot until the blast tick. A dead boss, a wipe, leaving
/// the room, or a living boss that lost the buff without clones ends it at once. Nothing outlives the blast tick.</para>
/// No Unity / game types (tests/MidnightHarness --cyclone-check drives it). No allocation.
/// </summary>
internal sealed class CycloneBlast
{
    // Manual values (never self-adjusting).
    internal const float RadiusM     = 8.5f;     // drawn + tested radius (real blast ≈ 8 m)
    internal const long  DurMs       = 30_100;   // buff duration when the buff does not say (MEASURED); its end = the blast
    internal const long  LeadMs      = 5000;     // the last 5 s: red circle, "explosion" row, GET OUT
    internal const long  GetInLateMs = 8000;     // no GET IN any more: it would call people in just to send them out again
    internal const float ExitM       = 1f;       // the way out ends this far outside the circle

    /// <summary>One scan. Create / End / Dur only with Buff; End = the buff's end on the local clock, 0 = not known yet.</summary>
    internal struct Frame
    {
        public long  Now, Create, End, Dur;
        public bool  Buff;                       // 881950 is on the boss
        public bool  Boss, BossDead, HasPos;     // boss entity here / at 0 HP / position usable
        public float X, Z;
        public bool  Clones;                     // Illusion Clones cast, spawned or locked on somebody
        public bool  Over;                       // wipe, or the local player left the boss room
    }

    private long _now;
    private bool _endFixed, _chimed;

    /// <summary>A cyclone is running (its blast is still ahead).</summary>
    public bool  Live   { get; private set; }
    /// <summary>The centre is known.</summary>
    public bool  HasPos { get; private set; }
    public float X      { get; private set; }
    public float Z      { get; private set; }
    /// <summary>Server create time of the buff = the identity of this cyclone.</summary>
    public long  Create { get; private set; }
    public long  Dur    { get; private set; }
    /// <summary>Blast tick (local clock).</summary>
    public long  End    { get; private set; }

    /// <summary>The last LeadMs before the blast.</summary>
    public bool Hot => Live && End - _now <= LeadMs;
    /// <summary>Whole seconds left, rounded up: 5..1 while Hot, never 0.</summary>
    public int  Secs => (int)Math.Clamp((End - _now + 999) / 1000, 1, 99);

    public void Reset()
    {
        Live = HasPos = _endFixed = _chimed = false;
        Create = Dur = End = _now = 0; X = Z = 0f;
    }

    public void Observe(in Frame f)
    {
        _now = f.Now;
        if (f.Buff)
        {
            if (f.Create != Create || End == 0) { Reset(); _now = f.Now; Create = f.Create; }
            if (f.Dur > 0) Dur = f.Dur; else if (Dur == 0) Dur = DurMs;
            // The end moves a little with the clock correction; from the red phase on it stays put, so the countdown never steps back.
            if (!_endFixed && f.End > 0) End = f.End;
            else if (End == 0) End = f.Now + Dur;
            Live = true;
        }
        if (!Live) return;
        if (f.Now >= End || f.BossDead || (!f.Buff && (f.Over || (f.Boss && !f.Clones)))) { Live = false; return; }
        if (f.HasPos) { X = f.X; Z = f.Z; HasPos = true; }
        if (Hot) _endFixed = true;
    }

    public bool Inside(float x, float z)
    {
        float dx = x - X, dz = z - Z;
        return Live && HasPos && dx * dx + dz * dz <= RadiusM * RadiusM;
    }

    /// <summary>The player at (x, z) should get out now.</summary>
    public bool GetOut(float x, float z) => Hot && Inside(x, z);

    /// <summary>The player at (x, z) stands outside and going in still pays off.</summary>
    public bool GetIn(float x, float z) => Live && HasPos && End - _now > GetInLateMs && !Inside(x, z);

    /// <summary>The GET OUT card came up: true = chime. Once per cyclone, however often the card goes and returns.</summary>
    public bool TakeChime()
    {
        if (!Hot || _chimed) return false;
        _chimed = true;
        return true;
    }

    /// <summary>Nearest point ExitM outside the circle that a player can reach: straight away from the centre, or, when that lies
    /// behind the round room wall (centre rx, rz, radius roomR), the nearer spot where the way around meets the wall.</summary>
    public (float X, float Z) Exit(float x, float z, float rx, float rz, float roomR)
    {
        const float r = RadiusM + ExitM;
        float dx = x - X, dz = z - Z, d = MathF.Sqrt(dx * dx + dz * dz);
        float cx = rx - X, cz = rz - Z, c = MathF.Sqrt(cx * cx + cz * cz);       // centre → room centre
        if (d < 0.01f) { dx = c > 0.01f ? cx : 1f; dz = c > 0.01f ? cz : 0f; d = MathF.Sqrt(dx * dx + dz * dz); }
        float ex = X + dx / d * r, ez = Z + dz / d * r;
        if ((ex - rx) * (ex - rx) + (ez - rz) * (ez - rz) <= roomR * roomR || c < 0.01f) return (ex, ez);
        float a = (r * r - roomR * roomR + c * c) / (2f * c), h2 = r * r - a * a;
        if (h2 <= 0f) return (X + cx / c * r, Z + cz / c * r);                   // no crossing: towards the room centre
        float h = MathF.Sqrt(h2), ux = cx / c, uz = cz / c;
        float ax = X + ux * a - uz * h, az = Z + uz * a + ux * h, bx = X + ux * a + uz * h, bz = Z + uz * a - ux * h;
        return (ax - x) * (ax - x) + (az - z) * (az - z) <= (bx - x) * (bx - x) + (bz - z) * (bz - z) ? (ax, az) : (bx, bz);
    }
}
