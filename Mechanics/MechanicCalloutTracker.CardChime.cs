using System;

namespace Stellar.RaidManager;

// The chime of the shared mechanic card slots (Midnight.cs PublishMsCards): this side reports what the slots hold after every
// live poll — once the whole poll is done, because MidnightRows clears the slots that PolarRows fills a moment later — and the
// alert HUD (Plugin.MechanicAlerts.Midnight.cs) takes the chime when it draws a card. Rules: CardChime.cs.
internal sealed partial class MechanicCalloutTracker
{
    private readonly CardChime _cardChime = new();

    private void ObserveCardChime()
    {
        if (ReplayOwnsOutput) return;                         // the replay is silent
        _cardChime.Observe(Environment.TickCount64, _ms.Active || _pn.Active || _bc.Active || _cz.Active, ChimeKey(0), ChimeKey(1));
    }

    private string? ChimeKey(int k) => _msCards[k] is { Quiet: false } c ? c.Key : null;

    /// <summary>The card to chime for now, or null (nothing new, too soon after the last chime, or a replay).</summary>
    internal string? TakeCardChime() => ReplayOwnsOutput ? null : _cardChime.Take(Environment.TickCount64);
}
