namespace Stellar.RaidManager;

/// <summary>
/// WHEN the two mechanic card slots chime (Midnight Sun, Barren Courtyard, Polar Night — MechanicCalloutTracker.CardChime.cs).
/// A card is its Key, never its slot: the slots are sorted by priority, so a card moves between them whenever a more
/// important one comes or goes. Two steps, because the two sides run at different times:
/// <para><b>Observe</b> — the tracker, once per poll with BOTH slots: a key that was in neither slot during the last
/// <see cref="NewAfterMs"/> is new and waits for its chime. Runs whether or not the HUD is drawn, so a card that is up behind
/// a menu or below other cards does not turn "new" when the HUD looks at it again.</para>
/// <para><b>Take</b> — the HUD, when it draws a card: one chime for every new card that is up, or none within
/// <see cref="GapMs"/> of the last one. Either way they are done — a chime is never played late. The answer does not depend on
/// which slot asked first.</para>
/// No Unity / game types (tests/MidnightHarness drives it). No allocation; at most <see cref="Slots"/> keys are remembered.
/// </summary>
internal sealed class CardChime
{
    // Manual values (never self-adjusting).
    internal const long NewAfterMs  = 4000;   // out of both slots this long → the next appearance is a new card
    internal const long GapMs       = 1500;   // one chime per this long; a request inside it is dropped
    internal const long FightGoneMs = 1500;   // no boss for this long = fight over → forget everything (one missed scan is not)
    internal const int  Slots       = 16;     // remembered keys; ~3 cards change within 4 s, the longest unseen one gives way

    private struct Entry { public string? Key; public long Seen; public bool Waiting; }

    private readonly Entry[] _known = new Entry[Slots];
    private long _at, _idleSince, _lastChime;
    private bool _waiting, _idle, _chimed;

    /// <summary>Scene change, fight over, replay taking or giving back the cards: the next card is new and may chime at once.</summary>
    public void Reset()
    {
        for (int i = 0; i < Slots; i++) _known[i] = default;
        _waiting = _idle = _chimed = false;
    }

    /// <summary>What both slots show now (null = empty). fight = a boss of these mechanics is here.</summary>
    public void Observe(long now, bool fight, string? key0, string? key1)
    {
        _at = now;
        if (fight) _idle = false;
        else if (!_idle) { _idle = true; _idleSince = now; }
        else if (now - _idleSince >= FightGoneMs) { Reset(); _idle = true; _idleSince = now; }
        if (key0 != null) See(key0, now);
        if (key1 != null) See(key1, now);
    }

    private void See(string key, long now)
    {
        int at = -1, oldest = 0;
        for (int i = 0; i < Slots; i++)
        {
            if (_known[i].Key == key) { at = i; break; }
            if (_known[i].Key == null) { if (_known[oldest].Key != null) oldest = i; }
            else if (_known[oldest].Key != null && _known[i].Seen < _known[oldest].Seen) oldest = i;
        }
        if (at < 0 || now - _known[at].Seen >= NewAfterMs)
        {
            if (at < 0) at = oldest;
            _known[at].Key = key; _known[at].Waiting = true;
            _waiting = true;
        }
        _known[at].Seen = now;
    }

    /// <summary>The HUD draws the cards: the key of the card to chime for, or null. Cheap when nothing is new.</summary>
    public string? Take(long now)
    {
        if (!_waiting) return null;
        _waiting = false;
        string? key = null;
        for (int i = 0; i < Slots; i++)
        {
            if (!_known[i].Waiting) continue;
            if (_known[i].Seen != _at) { _waiting = true; continue; }   // gone again before it was ever drawn: still owed if it returns
            _known[i].Waiting = false;
            key ??= _known[i].Key;
        }
        if (key == null || (_chimed && now - _lastChime < GapMs)) return null;
        _chimed = true; _lastChime = now;
        return key;
    }
}
