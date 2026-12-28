using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Stellar.RaidManager;

// The shipped loader keeps rule buffs / casts of the Twilight raid only; the harness adds the Barren Courtyard ids.
internal static partial class MechReplayLoader
{
    internal static void HarnessAddBarren() { MsBuffSet.UnionWith(BarrenCourtyard.BuffIds); MsCastSet.UnionWith(BarrenCourtyard.CastSkills); }
}

// Barren Courtyard inputs from a recording (as MechanicCalloutTracker.Barren.cs fills them live): entities, buffs and casts from
// ReplayData; the Void Mark codes (buff_fx), the near/far chain targets (buff_change "tgt") and a buff's refresh
// (buff_change with a new create time but the same layer, e.g. Devour, which ReplayData drops) from the file itself. NOT in a recording, so left out: the DBM countdowns (the rules fall back to their own timers) and the boss shield (a row's %).
internal sealed class BarrenSource
{
    private readonly ReplayData _d;
    private readonly List<(int T, long U, int[] Fx)> _fx = new();
    private readonly List<(int T, long U, int Bu, long[] Tgt)> _tgt = new();
    private readonly List<(int T, long U, int Bu, long Fire)> _link = new();
    private readonly List<(int T, long U, int Bu)> _unlink = new();
    private readonly Dictionary<(long, int), List<(int T, int Create)>> _again = new();
    private readonly long _self;
    private int _castAt;
    public readonly MsFrame F = new();
    public readonly BcInputs In = new();

    public BarrenSource(ReplayData d, long self)
    {
        _d = d; _self = self;
        using var fs = new FileStream(d.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using Stream s = d.Path.EndsWith(".gz") ? new GZipStream(fs, CompressionMode.Decompress) : fs;
        using var r = new StreamReader(s, Encoding.UTF8);
        while (r.ReadLine() is { } line)
        {
            bool mark = line.Contains("\"ev\":\"buff_fx\"") && line.Contains("\"id\":884659");
            bool chain = line.Contains("\"id\":884608") && !line.Contains("\"ev\":\"buff_raw\"");
            bool change = line.Contains("\"ev\":\"buff_change\"");
            if (!mark && !chain && !change) continue;
            var e = JsonDocument.Parse(line).RootElement;
            int t = e.GetProperty("t").GetInt32(); long u = e.GetProperty("u").GetInt64(); int bu = e.GetProperty("bu").GetInt32();
            if (change && e.TryGetProperty("create", out var cr) && Array.IndexOf(BarrenCourtyard.BuffIds, e.GetProperty("id").GetInt32()) >= 0)
            {
                var k = (u, e.GetProperty("id").GetInt32());
                if (!_again.TryGetValue(k, out var l)) _again[k] = l = new();
                l.Add((t, (int)(t + cr.GetInt64() - e.GetProperty("srv").GetInt64())));
            }
            if (mark) _fx.Add((t, u, JsonSerializer.Deserialize<int[]>(e.GetProperty("fx").GetRawText())!));
            else if (chain && e.TryGetProperty("tgt", out var g)) _tgt.Add((t, u, bu, JsonSerializer.Deserialize<long[]>(g.GetRawText())!));
            else if (chain && line.Contains("\"ev\":\"buff_add\"")) _link.Add((t, u, bu, e.GetProperty("fire").GetInt64()));
            else if (chain && line.Contains("\"ev\":\"buff_remove\"")) _unlink.Add((t, u, bu));
        }
    }

    public void Fill(int t)
    {
        F.Clear(); F.Now = t; F.Self = _self; F.Name = u => _d.Ent(u)?.Name ?? "";
        foreach (var p in _d.Players) Add(p, 0, t);
        foreach (int b in BarrenCourtyard.Bases) foreach (var e in _d.Of(b)) Add(e, b, t);
        In.MarkFx.Clear(); In.Links.Clear();
        foreach (var b in _d.MsBuffs)
        {
            if (b.Start > t) break;
            if (t >= b.End || Array.IndexOf(BarrenCourtyard.BuffIds, b.Id) < 0) continue;
            int start = b.Create != 0 ? b.Create : b.Start;
            if (_again.TryGetValue((b.Target, b.Id), out var again)) foreach (var x in again) if (x.T >= b.Start && x.T <= t) start = x.Create;
            F.Buffs.Add(new MsBuff { Target = b.Target, Fire = b.Fire, Id = b.Id, Layer = b.Layer, Start = start, Dur = b.Dur });
            if (b.Id != BarrenCourtyard.BMark) continue;
            foreach (var x in _fx) if (x.U == b.Target && x.T >= b.Start && x.T <= t && x.Fx.Length >= 4) In.MarkFx[x.U] = x.Fx;
        }
        foreach (var l in _link)
        {
            if (l.T > t || _unlink.Exists(x => x.U == l.U && x.Bu == l.Bu && x.T >= l.T && x.T <= t)) continue;
            var tg = Array.Empty<long>();
            foreach (var x in _tgt) if (x.U == l.U && x.Bu == l.Bu && x.T >= l.T && x.T <= t) tg = x.Tgt;
            In.Links.Add(new BcLink { Host = l.U, Fire = l.Fire, BuffUuid = l.Bu, Targets = tg, Fx = Array.Empty<int>() });
        }
        for (; _castAt < _d.MsCasts.Length && _d.MsCasts[_castAt].T <= t; _castAt++)   // each cast once, as live
        {
            var c = _d.MsCasts[_castAt];
            F.Casts.Add(new MsCast { Seq = _castAt + 1, Caster = c.Caster, Base = c.Base, Skill = c.Skill, Tick = c.T, HasPos = c.HasPos, X = c.X, Z = c.Z, Yaw = c.Yaw });
        }
    }

    private void Add(ReplayEnt e, int baseId, int t)
    {
        if (t < e.SpawnT || t >= e.DespawnT) return;
        var m = new MsEnt { Uuid = e.Uuid, Base = baseId, IsPlayer = e.IsPlayer, Yaw = float.NaN,
                            Dead = e.DeadAt(t, out _) || (e.IsMonster && e.HpAt(t, out long hp, out _, out _) && hp <= 0) };
        if (e.TrySample(t, out float x, out _, out float z, out float yaw)) { m.HasPos = true; m.X = x; m.Z = z; m.Yaw = yaw; }
        F.Ents.Add(m);
    }
}
