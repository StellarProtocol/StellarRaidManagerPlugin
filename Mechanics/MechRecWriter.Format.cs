using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace Stellar.RaidManager;

// MechRecWriter — formats the queued value records into JSON lines ON THE WRITER THREAD (one reused StringBuilder,
// numbers through TryFormat into a stack buffer: nothing allocates per line once the builder has grown). Key names and
// order are the recorder's existing format (Recorder.Tick.cs header), so mechrec_analyze.py and the replay loader read
// these lines exactly like the old game-thread-built ones. Even writer-thread garbage would matter: a CoreCLR GC
// suspends every managed thread, including the game thread whenever it is inside a hook.
internal sealed partial class MechRecWriter
{
    private readonly StringBuilder _sb = new(256);
    private readonly StringBuilder _pos = new(4096);
    private int _posN;

    private void Write(StreamWriter w, ref RecItem it)
    {
        var sb = _sb;
        switch (it.Kind)
        {
            case RecKind.Line:
                if (it.R1 is string line) { w.Write(line); w.Write('\n'); Interlocked.Add(ref _rawBytes, line.Length + 1); }
                return;
            case RecKind.PosBegin:
                _pos.Clear(); _posN = 0;
                Head(_pos, ref it, "pos"); _pos.Append(",\"e\":[");
                return;
            case RecKind.Pos:
                if (_posN++ > 0) _pos.Append(',');
                _pos.Append('[').Append(it.U).Append(','); Num(_pos, it.X); _pos.Append(','); Num(_pos, it.Y); _pos.Append(',');
                Num(_pos, it.Z); _pos.Append(','); Num(_pos, it.F); _pos.Append(']');
                return;
            case RecKind.PosEnd:
                if (_posN == 0) return;
                _pos.Append("]}");
                Line(w, _pos);
                _posN = 0;
                return;
        }
        sb.Clear();
        switch (it.Kind)
        {
            case RecKind.BuffAdd:
                Head(sb, ref it, "buff_add");
                Kv(sb, "u", it.U); Kv(sb, "bu", it.I1); Kv(sb, "id", it.I2); Kv(sb, "fire", it.U2);
                Kv(sb, "layer", it.I3); Kv(sb, "dur", it.A); Kv(sb, "create", it.B);
                if (it.R1 is int[] { Length: > 0 } fx) Ints(sb, "fx", fx);
                if (it.R2 is long[] { Length: > 0 } tgt) Longs(sb, "tgt", tgt);
                break;
            case RecKind.BuffChange:
                Head(sb, ref it, "buff_change");
                Kv(sb, "u", it.U); Kv(sb, "bu", it.I1); Kv(sb, "id", it.I2); Kv(sb, "layer", it.I3); Kv(sb, "dur", it.A); Kv(sb, "create", it.B);
                if (it.R2 is long[] tg) Longs(sb, "tgt", tg);   // present = the target list changed ([] = cleared)
                break;
            case RecKind.BuffRemove:
                Head(sb, ref it, "buff_remove");
                Kv(sb, "u", it.U); Kv(sb, "bu", it.I1); Kv(sb, "id", it.I2);
                break;
            case RecKind.Hp:
                Head(sb, ref it, "hp");
                Kv(sb, "u", it.U); Kv(sb, "hp", it.A); Kv(sb, "max", it.B); Kv(sb, "sh", it.C);
                break;
            case RecKind.Death:
                Head(sb, ref it, "death");
                Kv(sb, "u", it.U);
                if (it.U2 != 0) { Kv(sb, "src", it.U2); Kv(sb, "skill", it.I1); }
                sb.Append(",\"by\":\"").Append(it.I3 switch { 1 => "hit", 2 => "hp", _ => "state" }).Append('"');
                break;
            case RecKind.Revive:
                Head(sb, ref it, "revive");
                Kv(sb, "u", it.U);
                break;
            case RecKind.Dmg:
                Head(sb, ref it, "dmg");
                Kv(sb, "src", it.U); Kv(sb, "u", it.U2); Kv(sb, "skill", it.I1); Kv(sb, "amt", it.A);
                if (it.B != 0) Kv(sb, "abs", it.B);
                if ((it.Flags & RecFlags.Heal) != 0) Kv(sb, "heal", 1);
                if ((it.Flags & RecFlags.Crit) != 0) Kv(sb, "crit", 1);
                if ((it.Flags & RecFlags.Lucky) != 0) Kv(sb, "lucky", 1);
                if ((it.Flags & RecFlags.Dead) != 0) Kv(sb, "dead", 1);
                if (it.I3 != 0) Kv(sb, "el", it.I3);
                if (it.I4 != 0) Kv(sb, "sk", it.I4);
                Kv(sb, "ts", it.C);
                break;
            case RecKind.PCast:
                Head(sb, ref it, "pcast");
                Kv(sb, "u", it.U); Kv(sb, "skill", it.I1); Kv(sb, "cu", it.I2);
                if (it.U2 != 0) Kv(sb, "tgt", it.U2);
                sb.Append(",\"p\":["); Num(sb, it.X); sb.Append(','); Num(sb, it.Y); sb.Append(','); Num(sb, it.Z);
                sb.Append(','); Num(sb, it.F); sb.Append(']');
                break;
            case RecKind.PSkill:
                Head(sb, ref it, "pskill");
                Kv(sb, "u", it.U); Kv(sb, "skill", it.I1); Kv(sb, "ts", it.A);
                break;
            default:
                return;
        }
        sb.Append('}');
        Line(w, sb);
    }

    private void Line(StreamWriter w, StringBuilder sb)
    {
        w.Write(sb);                                   // chunk-wise, no ToString
        w.Write('\n');
        Interlocked.Add(ref _rawBytes, sb.Length + 1);
    }

    private static void Head(StringBuilder sb, ref RecItem it, string ev)
        => sb.Append("{\"t\":").Append(it.T).Append(",\"srv\":").Append(it.Srv).Append(",\"ev\":\"").Append(ev).Append('"');

    private static void Kv(StringBuilder sb, string k, long v) => sb.Append(",\"").Append(k).Append("\":").Append(v);

    // Same text as the recorder's game-thread Num ("0.##", invariant, NaN/inf → null), without the string.
    private static void Num(StringBuilder sb, float v)
    {
        if (float.IsNaN(v) || float.IsInfinity(v)) { sb.Append("null"); return; }
        Span<char> buf = stackalloc char[32];
        if (v.TryFormat(buf, out int n, "0.##", CultureInfo.InvariantCulture)) sb.Append(buf.Slice(0, n));
        else sb.Append("null");
    }

    private static void Ints(StringBuilder sb, string k, int[] v)
    {
        sb.Append(",\"").Append(k).Append("\":[");
        for (int i = 0; i < v.Length; i++) { if (i > 0) sb.Append(','); sb.Append(v[i]); }
        sb.Append(']');
    }

    private static void Longs(StringBuilder sb, string k, long[] v)
    {
        sb.Append(",\"").Append(k).Append("\":[");
        for (int i = 0; i < v.Length; i++) { if (i > 0) sb.Append(','); sb.Append(v[i]); }
        sb.Append(']');
    }
}
