// PZA's CATS for Meitou. Author: PZA. Licence: GPLv3 or later.
// Heads (and limbs) by choice after a knockout: the follow-up's timing (pure, no game types).
// Meitou, like the original game, never lets a melee blow hit an unconscious body (the attack zone skips it; docs/game/combat.md "Attack
// zone"). The one exception is the captives' execution blow (CombatSystem.Execute: the weapon's packet with no reach, block or dodge test,
// through armour and toughness, every effect after it). CATS uses that for the calls the player queued, when the target went down before the
// queue ran out:
//   Start   the attacker's locked target is down (knocked out, not dead), calls are left, the attacker can fight, it is within reach, and
//           Mercy is off
//   Swing   one follow-up blow per swing length (at least 1.2 game s): the move starts, and the blow lands at 55% of it
//   Stop    the target died, the calls ran out, the attacker went down, Mercy, or out of reach for 10 game s (the attacker walked off)
namespace PZA.Cats.Meitou;

public sealed class FinisherCore
{
    public enum Act { None, Strike, End }

    public const float MinSwingSeconds = 1.2f, ImpactAt = 0.55f, GiveUpSeconds = 10f;

    public bool Active { get; private set; }
    /// <summary>The move under way: its start and length in ticks (the animation reads them); -1 = none.</summary>
    public long MoveStart { get; private set; } = -1;
    public int MoveTicks { get; private set; }
    public int Blows { get; private set; }
    bool _struck;
    long _outOfReachSince = -1;

    /// <summary>One tick (serial). <paramref name="swingTicks"/> = the attacker's own last attack length (0 when unknown).</summary>
    public Act Step(long tick, float tickSeconds, bool targetDown, bool targetDead, bool callsLeft, bool attackerAble, bool inReach, bool mercy,
        int swingTicks)
    {
        float ts = float.IsFinite(tickSeconds) && tickSeconds > 0 ? tickSeconds : 1f / 30;
        bool may = targetDown && !targetDead && callsLeft && attackerAble && !mercy;
        if (!Active)
        {
            if (!may || !inReach) return Act.None;
            Active = true;
            Blows = 0;
            _outOfReachSince = -1;
            StartMove(tick, ts, swingTicks);
        }
        if (!may) return Stop();
        if (!inReach)
        {
            if (_outOfReachSince < 0) _outOfReachSince = tick;
            if ((tick - _outOfReachSince) * ts >= GiveUpSeconds) return Stop();
            return Act.None;
        }
        _outOfReachSince = -1;
        if (MoveStart < 0) StartMove(tick, ts, swingTicks);
        long elapsed = tick - MoveStart;
        if (!_struck && elapsed >= (long)MathF.Ceiling(MoveTicks * ImpactAt))
        {
            _struck = true;
            Blows++;
            return Act.Strike;
        }
        if (elapsed >= MoveTicks) StartMove(tick, ts, swingTicks);
        return Act.None;
    }

    void StartMove(long tick, float ts, int swingTicks)
    {
        int min = (int)MathF.Ceiling(MinSwingSeconds / ts);
        MoveTicks = Math.Max(min, Math.Clamp(swingTicks, 0, 100000));
        MoveStart = tick;
        _struck = false;
    }

    Act Stop()
    {
        Active = false;
        MoveStart = -1;
        MoveTicks = 0;
        _struck = false;
        _outOfReachSince = -1;
        return Act.End;
    }

    /// <summary>The move's progress at <paramref name="tick"/> (0..1), or -1 when no move is under way.</summary>
    public float Progress(long tick) => !Active || MoveStart < 0 || MoveTicks <= 0 ? -1 : Math.Clamp((tick - MoveStart) / (float)MoveTicks, 0, 1);
}
