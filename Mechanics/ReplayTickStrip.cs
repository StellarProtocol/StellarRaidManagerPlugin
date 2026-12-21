using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace Stellar.RaidManager;

/// <summary>
/// Mechanic Replay timeline event ticks (approved prototype: 3 × 8 px marks under the slider, Rune Wheel yellow, Phantom
/// Ring purple, Pacman coral). The toolkit's SliderElement has no tick hook, so the ticks are a tiny plugin-owned RGBA32
/// texture shown by a GameTextureElement right under the slider — painted ONCE per loaded recording (Paint), never per
/// frame. Same upload technique as MinimapRaster (pinned buffer → LoadRawTextureData). Main thread only.
/// </summary>
internal sealed class ReplayTickStrip : IDisposable
{
    public readonly int Width, Height;
    private readonly byte[] _px;
    private GCHandle _pin;
    private Texture2D? _tex;

    // Semantic event colours (fixed, not theme): #ffcc73 / #b385ff / #ff9580, indexed by ReplayEvent.Kind; then Midnight
    // Sun (3..8, the mechanics' callout colours): Vortex orange #F97316, Judgment yellow #FACC15, Phantoms purple #B385FF,
    // Tank buster red #EF4444, Strips magenta #D946EF, Sky phase green #22C55E.
    public static readonly Stellar.Abstractions.Domain.ColorRgba[] Colors =
    {
        new(1f, 0.8f, 0.451f), new(0.702f, 0.522f, 1f), new(1f, 0.584f, 0.502f),
        new(0.976f, 0.451f, 0.086f), new(0.980f, 0.800f, 0.082f), new(0.702f, 0.522f, 1f),
        new(0.937f, 0.267f, 0.267f), new(0.851f, 0.275f, 0.937f), new(0.133f, 0.773f, 0.369f),
    };

    public ReplayTickStrip(int width, int height)
    {
        Width = width; Height = height;
        _px = new byte[width * height * 4];
        _pin = GCHandle.Alloc(_px, GCHandleType.Pinned);
    }

    public object? Texture => _tex;

    /// <summary>Clears, draws one 3 px tick per event at T / duration across [inset, Width − inset], uploads.</summary>
    public void Paint(ReplayEvent[] events, int durationMs, float inset)
    {
        Array.Clear(_px, 0, _px.Length);
        if (durationMs > 0)
        {
            float span = Width - 2f * inset;
            foreach (var e in events)
            {
                if (e.Kind >= Colors.Length) continue;
                int cx = (int)MathF.Round(inset + span * Math.Clamp(e.T / (float)durationMs, 0f, 1f));
                var c = Colors[e.Kind];
                for (int x = cx - 1; x <= cx + 1; x++)
                    for (int y = 0; y < Height; y++) Set(x, y, c);
            }
        }
        Upload();
    }

    private void Set(int x, int y, Stellar.Abstractions.Domain.ColorRgba c)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height) return;
        int i = ((Height - 1 - y) * Width + x) * 4;   // Texture2D row 0 = bottom
        _px[i] = (byte)(c.R * 255f); _px[i + 1] = (byte)(c.G * 255f); _px[i + 2] = (byte)(c.B * 255f); _px[i + 3] = 255;
    }

    private void Upload()
    {
        _tex ??= new Texture2D(Width, Height, TextureFormat.RGBA32, false)
            { hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Point };
        _tex.LoadRawTextureData(_pin.AddrOfPinnedObject(), _px.Length);
        _tex.Apply(false);
    }

    public void Dispose()
    {
        if (_tex != null) { UnityEngine.Object.Destroy(_tex); _tex = null; }
        if (_pin.IsAllocated) _pin.Free();
    }
}
