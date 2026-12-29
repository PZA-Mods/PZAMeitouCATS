// PZA's CATS for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.8.0, multiplayer. Called shots go to the world
// as commands, never through a static queue, so the same path serves single player, a host and a joined player:
//   CatsPlan   the overlay's Play: (attacker, target, calls). The world thread turns it into CATS's queue and Meitou's own AttackOrder.
//   CatsPick   picking opened, moved on or closed: (attacker, target; None = stop). A server publishes the odds of every pair being picked
//              (CatsView), because a joined player's snapshot has no stats, fighter or body to work them out from.
//   CatsView   the snapshot extra: per picked pair the target's state, the attacker's Focus and each part's chance and cost.
// Single player and the host's own world enqueue on World.Commands as the game's interface did up to 0.27.0. A joined player sends through
// its ClientSession, which only the net shim (PZACats.Meitou.Net.dll, built against Meitou's API 9: RegisterCommand / RegisterSnapshotExtra,
// 0.27.1 nightlies) can name: this DLL is built against Meitou 0.20.1 and never names those types, so it still loads on 0.20.1-0.27.0.
// Every check a server needs is made here too, for every command, whoever sent it: the attacker is a living player fighter, the target a
// character, the calls known parts (at most CatsCore.MaxCalls). The shim's allow adds the seat rule (the attacker is of the sender's faction).
using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Combat;

namespace PZA.Cats.Meitou;

/// <summary>The overlay's Play as a command: <see cref="Attacker"/>'s next swings at <see cref="Target"/> land on <see cref="Calls"/>.</summary>
public sealed record CatsPlan(CharacterId Attacker, CharacterId Target, string[] Calls) : SimCommand;

/// <summary>0.9.0 aim to call: <see cref="Attacker"/> aims at <see cref="Part"/> of <see cref="Target"/> (None: whoever is struck); "" clears.
/// <see cref="Sticky"/>: WASD's Attacks page, kept until cleared; otherwise it lasts CalledShots.AimTicks unless sent again.</summary>
public sealed record CatsAim(CharacterId Attacker, CharacterId Target, string Part, bool Sticky) : SimCommand;

/// <summary>Picking on <see cref="Target"/> with <see cref="Attacker"/> (None: picking closed): a server publishes the pair's odds.</summary>
public sealed record CatsPick(CharacterId Attacker, CharacterId Target) : SimCommand;

/// <summary>One part's numbers for the overlay: its chance on a landed blow, its Focus cost, the precision and the lucky-strike chance.</summary>
public readonly record struct CatsViewPart(byte Part, float Chance, float Cost, float Q, float Luck);

/// <summary>One picked pair as a server sees it.</summary>
public sealed record CatsViewEntry(CharacterId Attacker, CharacterId Target, bool Down, float Health, float Focus, float FocusMax, float Floor,
    CatsViewPart[] Parts);

/// <summary>The snapshot extra (immutable: arrays, replaced whole at each publish).</summary>
public sealed record CatsView(CatsViewEntry[] Entries)
{
    public const byte Version = 1;
}

/// <summary>A character as a joined player's snapshot shows it.</summary>
public readonly record struct RemoteChar(CharacterId Id, Vector3 Position, float Yaw, string Name, int Faction, bool Dead, bool Down);

/// <summary>What a joined player sees this frame: the snapshot's tick and characters, and CATS's extra (null until the server sends one).</summary>
public sealed record RemoteFrame(long Tick, IReadOnlyList<RemoteChar> Characters, CatsView? View);

/// <summary>The net shim's side (set by PZACats.Meitou.Net when Meitou has API 9): reads a joined player's session and sends to its server.</summary>
public interface ICatsRemote
{
    /// <summary>The session's current snapshot as CATS needs it, or null (not a session the shim knows).</summary>
    RemoteFrame? Read(object session);

    /// <summary>Sends <paramref name="command"/> through the session (stamped with its command tick); false when it could not.</summary>
    bool Send(object session, SimCommand command);
}

public static class CatsNet
{
    /// <summary>The shim, when it registered (Meitou API 9); null: a joined game cannot reach the server, called shots stay off there.</summary>
    public static volatile ICatsRemote? Remote;

    /// <summary>The command and extra names (known as pza.cats:&lt;name&gt; on every machine).</summary>
    public const string PlanName = "plan", PickName = "pick", ViewName = "view", AimName = "aim";

    /// <summary>Pairs a server publishes at once, and how long a pick lasts without being sent again (game ticks, 30 a second).</summary>
    public const int MaxPicks = 16, PickTicks = 300;

    // ---- the world thread (CatsSystem.Inputs / Publish); a server's or the single player's world

    static readonly Dictionary<ulong, (CharacterId Attacker, CharacterId Target, long Until)> Picks = [];
    static World? s_world;

    /// <summary>A new world forgets the picks (CatsSystem.Ensure).</summary>
    public static void NewWorld(World world) { s_world = world; Picks.Clear(); }

    /// <summary>The seat rule for a command another machine sent (the shim's allow): the world's own seat (0) may send any; a player's seat only
    /// for a character of its own faction (a second player's characters need not carry IsPlayer, so the faction decides). Pure: reads the world.</summary>
    public static bool Allows(World world, int seatFaction, bool host, CharacterId attacker)
    {
        if (!world.Characters.TryResolveNext(attacker, out int a) || world.Characters.Cold(a) is not { } c) return false;
        return host || c.Faction == seatFaction;
    }

    /// <summary>The checks every plan passes on the world thread, whoever sent it (also single player): a living, standing fighter (whose it is,
    /// the seat rule decides), a target in the world, at most <see cref="CatsCore.MaxCalls"/> known parts. Null = taken, else why not.</summary>
    public static string? Refusal(World world, CharacterId attacker, CharacterId target, IReadOnlyList<string>? calls)
    {
        var t = world.Characters;
        if (!t.TryResolveNext(attacker, out int a) || t.Cold(a) is not { Fighter: not null, Medical: { Dead: false, Incapacitated: false } })
            return "the attacker is not a standing fighter";
        if (!t.TryResolveNext(target, out int d) || d == a || t.Cold(d) is not { Medical: { Dead: false } }) return "the target is gone";
        if (calls is null) return null;
        if (calls.Count == 0 || calls.Count > CatsCore.MaxCalls) return "no calls, or too many";
        foreach (var c in calls) if (CatsCore.PartName(c) is null) return "an unknown part";
        return null;
    }

    /// <summary>The plans and picks of one tick (CatsSystem.Inputs, serial). Plans become queues and attack orders, picks the published pairs.</summary>
    public static void Take(World world, IReadOnlyList<SimCommand> commands)
    {
        if (!Admin.PendingReplies.IsEmpty) Admin.Drain(world);
        foreach (var command in commands)
        {
            switch (command)
            {
                case PzaAdminCommand { Key: Admin.Key } a: Admin.Run(world, a); break;
                case CatsPlan p when !Admin.On: Counters.Add("net.plan_off"); Log.Line("plan refused: called shots are off for this world (cats on)"); break;
                case CatsPick when !Admin.On: break;
                case CatsAim when !Admin.On: break;
                case CatsAim m: TakeAim(world, m); break;
                case CatsPlan p: TakePlan(world, p); break;
                case CatsPick k: TakePick(world, k); break;
            }
        }
        CalledShots.ExpireAims(world.Tick);
        if (Picks.Count > 0)
            foreach (var key in Picks.Where(kv => kv.Value.Until < world.Tick).Select(kv => kv.Key).ToList()) Picks.Remove(key);
    }

    static void TakePlan(World world, CatsPlan o)
    {
        if (Refusal(world, o.Attacker, o.Target, o.Calls) is { } why) { Counters.Add("net.plan_refused"); Log.Line("plan refused: " + why); return; }
        Picks.Remove(Rng.Key(o.Attacker));
        if (!CalledShots.Plan(o.Attacker, o.Target, o.Calls)) return;
        world.Characters.TryResolveNext(o.Attacker, out int aSlot);
        if (ManualCombatLink.HandFought(world, aSlot))
        {   // Manual Combat has this fighter: no order (it would fight Manual Combat's own target); the player's swings take the calls
            Counters.Add("overlay.order_manual");
            Log.Line($"plan: {o.Calls.Length} call(s) queued for your own swings (Manual Combat has this fighter: no attack order)");
            return;
        }
        // Picked: the player chose this target, so the fighter keeps it rather than turning on someone else (Meitou's own Attack Target does
        // the same; the user's play 2026-11-21 lost 30 of 32 swings to other enemies). Unprovoked when the target is neutral or allied.
        bool unprovoked = IsUnprovoked(world, o.Attacker, o.Target);
        world.Defer(new AttackOrder([o.Attacker], o.Target) { Tick = world.Tick + 1, Picked = true, Unprovoked = unprovoked });
        Counters.Add("overlay.order");
        Log.Line($"plan: {o.Calls.Length} call(s) queued, attack order sent (target kept: picked{(unprovoked ? ", unprovoked" : "")})");
    }

    /// <summary>True when <paramref name="target"/> is not hostile to <paramref name="attacker"/>, so AttackOrder needs Unprovoked = true.</summary>
    public static bool IsUnprovoked(World world, CharacterId attacker, CharacterId target)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(attacker, out int a) || !table.TryResolveNext(target, out int d)) return false;
        if (table.Cold(a) is not { } ac || table.Cold(d) is not { } dc) return false;
        var combat = world.Systems.OfType<CombatSystem>().FirstOrDefault();
        return combat?.Relations is { } rel && !rel.IsHostile(ac.Faction, dc.Faction);
    }

    static void TakeAim(World world, CatsAim m)
    {
        if (m.Part.Length > 0 && Refusal(world, m.Attacker, m.Target.IsNone ? m.Attacker : m.Target, [m.Part]) is { } why && !(m.Target.IsNone && why == "the target is gone"))
        { Counters.Add("net.aim_refused"); return; }
        CalledShots.SetAim(world.Tick, m.Attacker, m.Target, m.Part, m.Sticky);
    }

    static void TakePick(World world, CatsPick k)
    {
        ulong key = Rng.Key(k.Attacker);
        if (k.Target.IsNone) { Picks.Remove(key); return; }
        if (Refusal(world, k.Attacker, k.Target, null) is not null) { Picks.Remove(key); Counters.Add("net.pick_refused"); return; }
        if (!Picks.ContainsKey(key) && Picks.Count >= MaxPicks) { Counters.Add("net.pick_cap"); return; }
        if (!Picks.ContainsKey(key)) Counters.Add("net.pick");
        Picks[key] = (k.Attacker, k.Target, world.Tick + PickTicks);
    }

    /// <summary>The extra (ISnapshotSource.Publish through the shim): null while nobody picks, so single player and an idle server publish
    /// nothing. Reads the world only.</summary>
    public static CatsView? Publish(World world)
    {
        if (Picks.Count == 0 || !ReferenceEquals(world, s_world)) return null;
        var t = world.Characters;
        var entries = new List<CatsViewEntry>(Picks.Count);
        foreach (var (attacker, target, _) in Picks.Values)
        {
            if (!t.TryResolveNext(attacker, out int a) || !t.TryResolveNext(target, out int d) || t.Cold(d) is not { Medical: { } med }) continue;
            bool down = med.Incapacitated || med.Dead;
            var parts = new List<CatsViewPart>(CatsCore.Parts.Length);
            CalledShots.SwingOdds? any = null;
            for (int i = 0; i < CatsCore.Parts.Length; i++)
            {
                if (CalledShots.Preview(world, a, d, CatsCore.Parts[i].Name, down) is not { } o) continue;
                any ??= o;
                parts.Add(new CatsViewPart((byte)i, o.PartChance, o.Cost, o.Q, o.LuckBase));
            }
            float hp = 0; int n = 0;
            foreach (var p in med.Parts) { if (p.MaxHp > 0) { hp += Math.Clamp(p.Flesh / p.MaxHp, 0, 1); n++; } }
            entries.Add(new CatsViewEntry(attacker, target, down, n > 0 ? hp / n : 0, any?.FocusBefore ?? 0, any is null ? 0 : Budget.FocusMax(any.S),
                any?.Floor ?? 0, [.. parts]));
        }
        return entries.Count == 0 ? null : new CatsView([.. entries]);
    }

    /// <summary>The picks a world publishes now (the admin status, the offline check).</summary>
    public static int PickCount => Picks.Count;

    /// <summary>The admin's off / reset: every pick goes; the count dropped.</summary>
    public static int ClearPicks()
    {
        int n = Picks.Count;
        Picks.Clear();
        return n;
    }
}
