using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

// 1 LOCKDOWN (cast 3395111). Each warn 339515101 = one circle around its host dummy: at warn + 6.0 s everything in the room
// is hit EXCEPT inside r 6 of it. The circles overlap in time (2.3 s apart), so the next ones are known early.
//   ORDER   = the order the warns arrive in, never fixed places (seen once: right, left, top).
//   "n/3"   = the total comes from one run: a 4th circle makes it "n/4". Joined in the middle: no numbers at all, because we
//             cannot know how many were already gone.
//   CARD    only while outside the current circle in its last 3 s; one key per circle = one chime per circle.
internal sealed partial class CavernZero
{
    private struct Circle6 { public long Start, Host; public float X, Z; public bool HasPos; }
    private readonly List<Circle6> _ld = new(8);
    private bool _ldKnown;                                  // we saw this Lockdown from its first circle
    private int  _ldNow = -1;                               // index of the circle that hits next

    private void ResetLockdown() { _ld.Clear(); _ldKnown = false; _ldNow = -1; }

    private void AddCircle(in MsWarn w)
    {
        if (_ld.Count > 0 && w.Tick - _ld[^1].Start >= LdSetMs) _ld.Clear();
        if (_ld.Count == 0) _ldKnown = _f.Replay || w.Tick - _bossSince >= LdSeenMs;   // a replay frame holds the last 15 s
        _ld.Add(new Circle6 { Start = w.Tick, Host = w.Host, X = w.X, Z = w.Z, HasPos = w.HasPos });
        Log?.Invoke($"lockdown circle {_ld.Count}{(_ldKnown ? "" : " (joined late)")}{(w.HasPos ? $" at ({w.X:0.0},{w.Z:0.0})" : "")}");
    }

    private void LockdownRules()
    {
        _ldNow = -1;
        for (int i = 0; i < _ld.Count; i++)
        {
            var c = _ld[i];
            // The host dummy spawns with its warn, so the warn itself often has no place yet.
            if (!c.HasPos && TryEnt(c.Host, out var h) && h.HasPos) { c.X = h.X; c.Z = h.Z; c.HasPos = true; _ld[i] = c; }
            if (_ldNow < 0 && _now < c.Start + LdMs) _ldNow = i;
        }
        if (_ldNow < 0) { _ld.Clear(); return; }

        var cur = _ld[_ldNow];
        Row("cz:lockdown", _ldKnown ? F2("rm.mech.cz.lockdown.n", _ldNow + 1, Math.Max(LdTotal, _ld.Count)) : L("rm.mech.cz.n.lockdown"),
            CRed, 401, cur.Start, cur.Start + LdMs, "");
        if (!cur.HasPos) return;                            // no place yet: a red room without its safe spot would mislead
        Circle(0f, 0f, ViewR, CRed, 0.20f, -1f);
        for (int i = _ld.Count - 1; i > _ldNow; i--)
            if (_ld[i].HasPos) Circle(_ld[i].X, _ld[i].Z, LdR, CGreen, 0.10f, 2f, dashed: true);
        Circle(cur.X, cur.Z, LdR, CGreen, 0.30f, 3f);
    }

    // Over the other marks: numbers with their seconds, the way in, the card.
    private void LockdownMarks()
    {
        if (_ldNow < 0 || !_ld[_ldNow].HasPos) return;
        for (int i = _ldNow; i < _ld.Count; i++)
            if (_ld[i].HasPos) Text(_ld[i].X, _ld[i].Z + LdR / 2f, LdLabel(_ldKnown ? i + 1 : 0, _ld[i].Start + LdMs), CWhite);

        var cur = _ld[_ldNow];
        long hit = cur.Start + LdMs;
        if (!_me || hit - _now > LdCardMs) return;
        float d = Dist(_sx, _sz, cur.X, cur.Z);
        if (d <= LdR) return;
        float k = (LdR - LdInM) / d;
        Line(_sx, _sz, cur.X + (_sx - cur.X) * k, cur.Z + (_sz - cur.Z) * k, CGreen, dashed: true);
        Offer(LdKeys[Math.Min(_ldNow, LdKeys.Length - 1)], cur.Start,
              _ldKnown && _ldNow > 0 ? F1("rm.mech.cz.lockdown.go", _ldNow + 1) : L("rm.mech.cz.lockdown.in"),
              L("rm.mech.cz.lockdown.line"), hit - LdCardMs, hit);
    }

    private static readonly string[] LdKeys = { "cz:lockdown1", "cz:lockdown2", "cz:lockdown3", "cz:lockdown4", "cz:lockdown5", "cz:lockdown6" };

    // "2 · 4.7" (n 0 = just the seconds), each text built once. Rounded up to the tenth, like the row's countdown.
    private static readonly string?[] LdLabels = new string?[9 * 61];
    private string LdLabel(int n, long hit)
    {
        if (n > 8) n = 0;
        int d = (int)Math.Clamp((hit - _now + 99) / 100, 0, 60);
        ref string? s = ref LdLabels[n * 61 + d];
        return s ??= (n > 0 ? n + " · " : "") + d / 10 + "." + d % 10;
    }
}
