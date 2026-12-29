// PZA's CATS for Meitou. Author: PZA. Licence: GPLv3 or later.
// The tick system (anchor End). As Meitou's public hit observer it logs every landed hit with the part it struck and whether it was a called
// hit. Each tick it logs every queued swing that closed (its call, landed or not) and, per attacker, the swings the game counts against the
// swings CATS closed, so a log can prove the queue follows the game's own swings. Read only.
using Meitou.Simulation;
using Meitou.Simulation.Combat;

namespace PZA.Cats.Meitou;

public sealed class CatsSystem : ICombatHitObserver
{
    World? _world;
    CombatSystem? _combat;
    int _lines;
    const int LineCap = 600;
    long _lastReport;
    const int ReportTicks = 300;
    /// <summary>Per attacker: swings closed already logged, and the game's Thrown / Landed / Parried / Evaded when its queue locked.</summary>
    readonly Dictionary<ulong, (int Logged, int Thrown, int Landed, int Parried, int Evaded)> _seen = [];

    readonly Dictionary<ulong, (CatsCore.SwingQueue Q, long At, int Count)> _nudges = [];

    /// <summary>Nudges at most once a game second, at most this many times per plan, then the game's own choice stands.</summary>
    public const int NudgeTicks = 30, NudgeCap = 40;

    /// <summary>Keeps a fighter with calls left on the called target (the user, 2026-11-21: "the character switched targets in the fight... it
    /// didn't stay focused"; the log: 2 called swings out of 32 thrown, the rest at others). While the plan has calls left and both stand,
    /// a fighter whose combat target is someone else gets Meitou's own AttackOrder on the called target again. A downed target is the
    /// follow-ups' (Finisher). Logged once per plan; capped.</summary>
    void StayOnTarget(World world, CharacterId id, ulong key, CatsCore.SwingQueue q)
    {
        if (q.Finished || _combat is null) return;
        var target = new CharacterId((int)(q.Target & 0xffffffff), (int)(q.Target >> 32));
        if (Down(world, q.Target) || Down(world, key)) return;
        if (!world.Characters.TryResolveNext(target, out int ts) || _combat.StateOf(id).TargetSlot == ts) return;
        if (world.Characters.TryResolveNext(id, out int self) && ManualCombatLink.HandFought(world, self)) { Counters.Add("stay.manual"); return; }
        var (at, count) = _nudges.TryGetValue(key, out var n) && ReferenceEquals(n.Q, q) ? (n.At, n.Count) : (long.MinValue, 0);   // a new plan starts afresh
        if (count >= NudgeCap || world.Tick - at < NudgeTicks) return;
        world.Defer(new AttackOrder([id], target) { Tick = world.Tick + 1, Picked = true, Unprovoked = CatsNet.IsUnprovoked(world, id, target) });
        _nudges[key] = (q, world.Tick, count + 1);
        Counters.Add("stay.nudge");
        if (count == 0) Log.Line($"stay on target: {Name(world, id)} turned to someone else with {q.Left + (q.Open is null ? 0 : 1)} call(s) left: back on the called target");
        if (count + 1 == NudgeCap) Log.Line($"stay on target: {Name(world, id)} nudged {NudgeCap} times; the game's own choice stands for this plan");
    }

    /// <summary>The character with Rng key <paramref name="key"/> (slot | generation << 32) is knocked out or dead, or gone.</summary>
    static bool Down(World world, ulong key)
    {
        var id = new CharacterId((int)(key & 0xffffffff), (int)(key >> 32));
        var table = world.Characters;
        return !table.TryResolveNext(id, out int i) || !table.Previous[i].Alive || table.Cold(i)?.Medical is { } m && (m.Dead || m.Incapacitated);
    }

    /// <summary>0.8.0: the overlay's plans and picks arrive as commands (CatsNet), from this machine or, on a server, a joined player's.</summary>
    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        Ensure(world);
        CatsNet.Take(world, commands);
    }

    public void SlowWorld(World world)
    {
        Ensure(world);
        SlowWorldBody(world);
    }

    /// <summary>A new world (load, new game) forgets the old one's queues, nudges, picks and camera state.</summary>
    void Ensure(World world)
    {
        if (!ReferenceEquals(world, _world))
        {
            _world = world;
            _combat = world.Systems.OfType<CombatSystem>().FirstOrDefault();
            _lines = 0;
            _seen.Clear();
            _nudges.Clear();
            CalledShots.NewWorld();
            CameraLink.NewWorld();
            CatsNet.NewWorld(world);
            Counters.Add("world.new");
        }
    }

    void SlowWorldBody(World world)
    {
        foreach (var (id, q) in CalledShots.AllQueues)
        {
            if (!q.Locked) continue;
            ulong key = Rng.Key(id);
            var st = _combat?.StateOf(id);
            if (!_seen.TryGetValue(key, out var seen))
            {
                seen = (0, st?.Thrown ?? 0, st?.Landed ?? 0, st?.Parried ?? 0, st?.Evaded ?? 0);
                Log.Line($"queue locked: {Name(world, id)} -> target {q.Target:x}; calls left {q.Left + (q.Open is null ? 0 : 1)}");
            }
            for (int i = seen.Logged; i < q.Done.Count; i++)
            {
                var (part, result) = q.Done[i];
                Counters.Add("swing." + (result == CatsCore.SwingResult.Landed ? "landed" : "not_landed"));
                if (result != CatsCore.SwingResult.Landed) Overlay.Report($"called {part}: blocked or dodged");
                Log.Line($"swing {i + 1} by {Name(world, id)}: called {part}, {(result == CatsCore.SwingResult.Landed ? "landed" : "did not land (blocked, dodged or missed)")}" +
                         (st is { } s ? $"; game counts since lock: thrown {s.Thrown - seen.Thrown}, landed {s.Landed - seen.Landed}, blocked {s.Parried - seen.Parried}, dodged {s.Evaded - seen.Evaded}" : ""));
            }
            _seen[key] = (q.Done.Count, seen.Thrown, seen.Landed, seen.Parried, seen.Evaded);
            StayOnTarget(world, id, key, q);
        }
        CameraLink.Tick(k => CalledShots.QueueOf(k) is not { } q || q.Finished, k => Down(world, k));
        // the budget: Focus refills while the attacker fights (it has a target), Guard fades
        var combat = _combat;
        CalledShots.PassTime(world.TickSeconds, id => Finisher.IsActive(id) || (combat is not null && combat.StateOf(id).TargetSlot >= 0));
        if (combat is not null) Finisher.Step(world, combat);
        if (world.Tick - _lastReport >= ReportTicks || world.Tick < _lastReport)
        {
            _lastReport = world.Tick;
            if (Counters.Changes() is { } c) Log.Line("counters: " + c);
            Verdict();
        }
    }

    public void HitResolved(World world, in CombatHit hit)
    {
        var table = world.Characters;
        var victim = Cold(table, hit.Victim);
        var attacker = Cold(table, hit.Attacker);
        string part = victim?.Medical is { } m && hit.Part >= 0 && hit.Part < m.Parts.Count ? m.Parts[hit.Part].Template.Name : "?";
        ulong key = Rng.Key(hit.Victim);
        bool called = CalledShots.Last.Key == key && CalledShots.Last.Part == hit.Part && CalledShots.Last.Served;
        if (CalledShots.OddsOf(Rng.Key(hit.Attacker), hit.Sequence) is { } odds)
        {   // step 3: count the called swing's outcome for the odds verdict
            odds.Landed = true;
            odds.Blows++;
            if (string.Equals(part, odds.Part, StringComparison.OrdinalIgnoreCase)) odds.OnPart++;
        }
        CalledShots.Last = (0, -1, false);
        CameraLink.Hit(Rng.Key(hit.Attacker), key, victim?.Medical is { } vm && (vm.Dead || vm.Unconscious));
        bool onPlayer = victim?.IsPlayer == true, byPlayer = attacker?.IsPlayer == true;
        Counters.Add($"hit.{(byPlayer ? "by_player" : "by_other")}.{part.Replace(' ', '_').ToLowerInvariant()}{(called ? ".called" : "")}");
        if (_lines++ < LineCap)
            Log.Line($"hit t{hit.Tick} {hit.Source} seq {hit.Sequence} blow {hit.Blow}: {attacker?.Name ?? "?"}{(byPlayer ? " (player)" : "")} -> " +
                     $"{victim?.Name ?? "?"}{(onPlayer ? " (player)" : "")} on {part}{(called ? " [called]" : "")}, damage {hit.Damage.Cut + hit.Damage.Blunt + hit.Damage.Pierce:0.#}");
    }

    int _lastVerdictSwings = -1;

    /// <summary>Step 3's falsifier in the log: the counted landing rate must not fall below the shown floor, and the called part's rate on
    /// landed blows must match the shown chance, each beyond its 95% Wilson interval. Counted over closed called swings.</summary>
    void Verdict()
    {
        int swings = 0, landed = 0, takes = 0, blows = 0, onPart = 0;
        double floor = 0, partChance = 0, q = 0;
        foreach (var o in CalledShots.ClosedOdds())
        {
            swings++;
            floor += o.Floor;
            q += o.Q;
            if (o.Takes) takes++;
            if (o.Landed) landed++;
            blows += o.Blows;
            onPart += o.OnPart;
            partChance += o.PartChance * o.Blows;
        }
        if (swings == 0 || swings == _lastVerdictSwings) return;
        _lastVerdictSwings = swings;
        var (lLo, lHi) = Odds.Wilson(landed, swings);
        var (pLo, pHi) = Odds.Wilson(onPart, blows);
        var (tLo, tHi) = Odds.Wilson(takes, swings);
        double meanFloor = floor / swings, meanPart = blows > 0 ? partChance / blows : 0, meanQ = q / swings;
        bool landOk = lHi >= meanFloor, partOk = blows == 0 || (meanPart >= pLo && meanPart <= pHi), takeOk = meanQ >= tLo && meanQ <= tHi;
        Counters.Add(landOk && partOk && takeOk ? "verdict.ok" : "verdict.off");
        Log.Line($"odds verdict over {swings} called swings: landed {landed} ({(double)landed / swings:P0}, 95% {lLo:P0}-{lHi:P0}) vs shown floor {meanFloor:P0} -> {(landOk ? "ok" : "BELOW THE FLOOR")}; " +
                 $"called part on {onPart} of {blows} landed blows ({(blows > 0 ? (double)onPart / blows : 0):P0}, 95% {pLo:P0}-{pHi:P0}) vs shown {meanPart:P0} -> {(partOk ? "ok" : "OFF")}; " +
                 $"precision took {takes} ({(double)takes / swings:P0}, 95% {tLo:P0}-{tHi:P0}) vs mean q {meanQ:P0} -> {(takeOk ? "ok" : "OFF")}");
    }

    static string Name(World world, CharacterId id) => Cold(world.Characters, id)?.Name ?? "?";

    static CharacterCold? Cold(CharacterTable table, CharacterId id) =>
        !id.IsNone && table.TryResolveNext(id, out int slot) ? table.Cold(slot) : null;
}
