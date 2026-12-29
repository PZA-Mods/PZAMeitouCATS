// PZA's CATS for Meitou. Author: PZA. Licence: GPLv3 or later.
// Step 6, the cinematic shots: when to ask PZA's Director's Kit for a shot and when to hand the camera back (pure, no game types).
// The camera follows one CATS attacker at a time (the Kit's CameraApi takes one caller): the first attacker that opens a called swing
// takes it; each new called swing of that attacker asks for one Shot; the camera is released when that attacker's queue is done, or a
// short delay after its target went down (so the Kit's own kill / knockout close-up can play), or when no called swing came for a while.
// Swings by other attackers never move the camera while one holds it.
namespace PZA.Cats.Meitou;

public sealed class CameraLinkCore
{
    public enum Act { None, Shot, Release }

    /// <summary>The attacker that holds the camera (its Rng key; valid only while <see cref="Held"/>). Key 0 is a real character (slot 0,
    /// generation 0: often the player's first character), so "nobody" is its own flag (the bug the headless recording found, 2026-11-20).</summary>
    public ulong Holder { get; private set; }
    public bool Held { get; private set; }
    int _lastSeq = int.MinValue;
    long _releaseAt = long.MaxValue;
    long _lastShotAt;

    /// <summary>Real-time ms after the holder's target went down before the camera is released.</summary>
    public const long DownDelayMs = 1500;
    /// <summary>Real-time ms with no new called swing by the holder before the camera is released.</summary>
    public const long IdleMs = 12000;

    /// <summary>A called swing opened (its odds were worked out).</summary>
    public Act SwingOpened(ulong attacker, int seq, long nowMs)
    {
        if (!Held)
        {
            Held = true;
            Holder = attacker;
            _lastSeq = int.MinValue;
            _releaseAt = long.MaxValue;
        }
        if (attacker != Holder || seq == _lastSeq) return Act.None;
        _lastSeq = seq;
        _lastShotAt = nowMs;
        return Act.Shot;
    }

    /// <summary>The holder's target went down (knocked out, dead): release after the delay (a later call keeps the earlier time).</summary>
    public void TargetDown(ulong attacker, long nowMs)
    {
        if (Held && attacker == Holder) _releaseAt = Math.Min(_releaseAt, nowMs + DownDelayMs);
    }

    /// <summary>Each tick: release when the holder's queue is done, the delay after a down target ran out, or the holder went idle.</summary>
    public Act Tick(bool holderQueueDone, long nowMs)
    {
        if (!Held) return Act.None;
        if (holderQueueDone || nowMs >= _releaseAt || nowMs - _lastShotAt >= IdleMs)
        {
            Held = false;
            Holder = 0;
            _lastSeq = int.MinValue;
            _releaseAt = long.MaxValue;
            return Act.Release;
        }
        return Act.None;
    }

    /// <summary>A new world: drop the holder without a call (the Kit stops its own run on a new world).</summary>
    public void Reset()
    {
        Held = false;
        Holder = 0;
        _lastSeq = int.MinValue;
        _releaseAt = long.MaxValue;
    }
}
