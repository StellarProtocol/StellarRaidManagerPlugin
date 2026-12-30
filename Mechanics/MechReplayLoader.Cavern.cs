using System;
using System.Collections.Generic;

namespace Stellar.RaidManager;

internal sealed partial class ReplayData
{
    public bool IsCavern => Scene is CavernZero.Scene or CavernZero.SceneB;
    public ReplayEnt[] Embers = Array.Empty<ReplayEnt>();          // Cavern Zero ember objects (type 3, never move): where they stand
}

// Mechanic Replay loader — the ember objects of Cavern Zero. Scene objects (type 3) are not kept otherwise. An ember is "up" while its
// own buff 829406 is (MsBuffs), exactly as live.
internal static partial class MechReplayLoader
{
    private sealed partial class State { public readonly List<ReplayEnt> Embers = new(); }

    private static void EmberSpawn(State st, ReadOnlySpan<byte> s, long u, int t)
    {
        if (!TryLong(s, "\"base\":"u8, out long bs) || bs != CavernZero.Ember) return;
        int i = s.IndexOf("\"p\":["u8);
        if (i < 0) return;
        i += 5;
        if (!Num(s, ref i, out double x) || !Num(s, ref i, out _) || !Num(s, ref i, out double z) || double.IsNaN(x) || double.IsNaN(z)) return;
        st.Embers.Add(new ReplayEnt { Uuid = u, Base = (int)bs, Static = true, SpawnT = t, DespawnT = int.MaxValue,
                                      T = new[] { t }, X = new[] { (float)x }, Y = new[] { 0f }, Z = new[] { (float)z }, Yaw = new[] { 0f } });
    }
}
