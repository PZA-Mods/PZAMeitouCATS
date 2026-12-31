// PZA's CATS for Meitou. Author: PZA. Licence: GPLv3 or later.
// The part override for called shots.
// Meitou picks the part a landed hit strikes in MedicalState.ChoosePart, a weighted roll that ignores aim. It already has a world-wide
// debug override (BodyOptions.ForcedHitPart, the F10 "force hits"): a forced part that the blow can still reach is taken, anything else
// falls back to the roll, and the part's hit-focus multiplier is updated either way. For a called hit this patch sets that override for
// the one call (prefix) and puts the old value back right after (postfix, and a finalizer if the game throws). So every rule after the
// pick (the focus multiplier, armour roll, damage, KO, severing, death) stays the game's own.
// Step 2, our own contact only: a prefix on CombatSystem.Apply(World, in Effect), the serial step that resolves each melee blow, marks
// "this blow is CATS's" (attacker, victim, the swing's call) in a thread-static slot; its finalizer puts the previous mark back, so a
// nested call is safe. The ChoosePart patch acts only inside such a mark and only for that victim's body. Bolts and executions resolve
// elsewhere and are never called (yet).
// Threading: Apply and ChoosePart run only in serial steps, never in a parallel phase, so the brief swap is seen by nobody else.
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Gameplay.Combat;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;

namespace PZA.Cats.Meitou;

public static class CalledShots
{
    /// <summary>The test rule (null = off: the patches change nothing).</summary>
    public static CatsCore.Proof? Proof;

    /// <summary>One queue per attacker (its Rng key), made at its first blow while a proof is set. Capped.</summary>
    static readonly Dictionary<ulong, (CharacterId Id, CatsCore.SwingQueue Queue)> Queues = [];
    const int QueueCap = 256;

    public sealed class Contact
    {
        public ulong Attacker, Victim;
        public int Seq;
        public string? Call;
        public CatsCore.SwingQueue Queue = null!;
        /// <summary>The open swing's odds and precision roll (step 3); null = no odds (offline tests): the call always takes.</summary>
        public SwingOdds? Odds;
        /// <summary>The victim's fighter (its armour for the lucky strike), the world's seed, and a blow counter for the luck rolls.</summary>
        public Fighter? VictimFighter;
        public ulong Seed;
        public int LuckRolls;
    }

    /// <summary>One called swing's odds, worked out when it opens (step 3, Odds.cs): what the window will show, logged beside the outcome.</summary>
    public sealed class SwingOdds
    {
        public int Seq;
        public string Part = "";
        public string Defence = "";   // "block" or "dodge"
        public float DefendPercent, Floor, Q, Share, PartChance;
        public bool Takes;
        /// <summary>The budget (Budget.cs): the attacker's pool stat s, Focus before the call, the call's cost, what was missing, the
        /// Guard stacks on that part, and the lucky-strike chance before armour (armour is read on the struck part when a blow lands).</summary>
        public float S, FocusBefore, Cost, Short, Stacks, LuckBase;
        /// <summary>Counted by the hit observer: the swing landed at least once; its landed blows; those on the called part.</summary>
        public bool Landed;
        public int Blows, OnPart;
    }

    /// <summary>The odds of each attacker's open called swing, and every called swing's odds by (attacker, swing) for the hit observer. Capped.</summary>
    static readonly Dictionary<ulong, SwingOdds> OpenOdds = [];
    static readonly Dictionary<(ulong, int), SwingOdds> OddsBySwing = [];
    const int OddsCap = 4096;

    /// <summary>The mod's own random purpose (ModContext.RngPurpose): the precision roll draws from its own stream.</summary>
    public static RngPurpose Purpose;

    /// <summary>Mercy (the proof file's "mercy": true): no follow-up on a downed target (heads by choice off).</summary>
    public static bool Mercy;

    /// <summary>TEST ONLY (the proof file's "luck"): multiplies the lucky-strike chance; 1 in play.</summary>
    public static float LuckScale = 1;

    /// <summary>The budget: one Focus pool per attacker (its id for the refill), and the Guard stacks per (target, part). Capped.</summary>
    static readonly Dictionary<ulong, (CharacterId Id, Budget.Pool Pool, float S)> Pools = [];
    static readonly Budget.GuardBook Guard = new();
    const int PoolCap = 256;

    public static IEnumerable<(CharacterId Id, Budget.Pool Pool, float S)> AllPools => Pools.Values;

    /// <summary>Game time passed (each tick, CatsSystem): pools refill while their attacker fights, Guard fades.</summary>
    public static void PassTime(float seconds, Func<CharacterId, bool> fighting)
    {
        float mult = Budget.RefillMultiplier(PickTime.Settings.FocusRefill);
        foreach (var (id, pool, s) in Pools.Values) pool.Pass(seconds, fighting(id), Budget.Refill(s) * mult);
        Guard.Pass(seconds);
    }

    static Budget.Weapon WeaponClass(StatsEnumerated skill) => skill switch
    {
        StatsEnumerated.Hackers or StatsEnumerated.Blunt => Budget.Weapon.Medium,
        StatsEnumerated.HeavyWeapons or StatsEnumerated.Polearms => Budget.Weapon.Heavy,
        _ => Budget.Weapon.Light,
    };

    [ThreadStatic] static Contact? s_contact;
    /// <summary>Our ChoosePart prefix ran for the call now ending (another mod's prefix can skip ours, design note 8).</summary>
    [ThreadStatic] static bool s_prefixRan;
    static bool s_skippedLogged;

    /// <summary>The last call this patch forced: the victim key and the part index the game picked (for the hit observer's line).</summary>
    public static (ulong Key, int Part, bool Served) Last = (0, -1, false);

    const int LineCap = 400;
    static int s_lines;

    public sealed class Swap
    {
        public BodyOptions Options = null!;
        public (string Id, string Name)? Old;
        public string Wanted = "";
        public ulong Key;
    }

    /// <summary>A new world (load, new game): forget the queues.</summary>
    public static void NewWorld()
    {
        Queues.Clear();
        AimCalls.Clear();
        Pools.Clear();
        Guard.Pass(1e6f);
        OpenOdds.Clear();
        OddsBySwing.Clear();
        s_contact = null;
        Last = (0, -1, false);
        s_lines = 0;
    }

    public static IEnumerable<(CharacterId Id, CatsCore.SwingQueue Queue)> AllQueues => Queues.Values;

    // ---- 0.9.0 aim to call (docs/redesign-aim-to-call-2026-12-15.md): the part the player aims at, per attacker, from the CatsAim command.
    //      While one is set, a round the attacker fires (Meitou's CombatSystem.BoltHit) and a swing it makes without a plan land on that part,
    //      paid in Focus with the same odds and precision roll as a planned swing. An aim lasts AimTicks unless sent again; a sticky one (WASD's
    //      Attacks page) until cleared. Target 0 = whoever is struck.

    public readonly record struct AimCall(CharacterId Attacker, ulong Target, string Part, bool Sticky, long Until);
    static readonly Dictionary<ulong, AimCall> AimCalls = [];
    const int AimCap = 64;
    /// <summary>How long an aim lasts without being sent again (ticks, 30 a second); the host sends it again every second while aiming.</summary>
    public const int AimTicks = 90;

    public static IEnumerable<AimCall> AllAims => AimCalls.Values;

    /// <summary>Sets or clears (part "") the attacker's aim (world thread, CatsNet.Take). A sticky aim stays until cleared; a plain one is dropped
    /// when cleared but a sticky one under it is kept.</summary>
    public static void SetAim(long tick, CharacterId attacker, CharacterId target, string part, bool sticky)
    {
        ulong key = Rng.Key(attacker);
        string? name = part.Length == 0 ? null : CatsCore.PartName(part);
        if (name is null)
        {
            if (AimCalls.TryGetValue(key, out var old) && (sticky || !old.Sticky)) { AimCalls.Remove(key); Counters.Add(sticky ? "aim.sticky_cleared" : "aim.cleared"); }
            return;
        }
        if (!AimCalls.ContainsKey(key) && AimCalls.Count >= AimCap) { Counters.Add("aim.cap"); return; }
        if (!AimCalls.ContainsKey(key)) Counters.Add(sticky ? "aim.sticky_set" : "aim.set");
        AimCalls[key] = new AimCall(attacker, target.IsNone ? 0 : Rng.Key(target), name, sticky, sticky ? long.MaxValue : tick + AimTicks);
    }

    /// <summary>Drops aims that ran out (CatsNet.Take, each tick).</summary>
    public static void ExpireAims(long tick)
    {
        if (AimCalls.Count == 0) return;
        foreach (var k in AimCalls.Where(kv => kv.Value.Until < tick).Select(kv => kv.Key).ToList()) AimCalls.Remove(k);
    }

    /// <summary>The attacker's aimed part at <paramref name="victim"/> now, or null (public for the offline check).</summary>
    public static string? AimAt(ulong attacker, ulong victim) =>
        AimCalls.TryGetValue(attacker, out var a) && (a.Target == 0 || a.Target == victim) ? a.Part : null;

    /// <summary>The admin's `cats clear`: every queued plan goes (Focus, Guard and the logs stay); the count cleared.</summary>
    public static int ClearQueues()
    {
        int n = Queues.Count + AimCalls.Count;
        Queues.Clear();
        AimCalls.Clear();
        OpenOdds.Clear();
        return n;
    }

    /// <summary>A plan from the overlay (world thread, CatsSystem): <paramref name="attacker"/>'s next swings at <paramref name="target"/> are
    /// these calls, in order; it replaces any queue the attacker had. False when nothing names a known part.</summary>
    public static bool Plan(CharacterId attacker, CharacterId target, IReadOnlyList<string> calls)
    {
        var known = calls.Select(CatsCore.PartName).OfType<string>().Take(CatsCore.MaxCalls).ToList();
        if (known.Count == 0) return false;
        if (Queues.Count >= QueueCap) { Queues.Clear(); Counters.Add("queue.cap"); }
        var q = new CatsCore.SwingQueue(known);
        q.LockOn(Rng.Key(target));
        ulong key = Rng.Key(attacker);
        Queues[key] = (attacker, q);
        OpenOdds.Remove(key);
        Counters.Add("queue.plan");
        return true;
    }

    /// <summary>The overlay's odds for a call before it is swung (host thread, read only): no Focus spent, no Guard added, no roll. The attack
    /// rating is Meitou's own when a swing is under way, else the trained melee attack with the weapon's and gear's bonus (indoors ignored).</summary>
    public static SwingOdds? Preview(World world, int a, int d, string part, bool downed = false)
    {
        try { return Work(world, a, d, Rng.Key(world.Characters.IdOf(a)), 0, part, downed, preview: true); }
        catch (Exception) { return null; }
    }

    public static CatsCore.SwingQueue? QueueOf(ulong attacker) => Queues.TryGetValue(attacker, out var q) ? q.Queue : null;

    /// <summary>The odds of a called swing (attacker key, attack sequence), or null.</summary>
    public static SwingOdds? OddsOf(ulong attacker, int seq) => OddsBySwing.TryGetValue((attacker, seq), out var o) ? o : null;

    /// <summary>Every called swing that has closed (not an attacker's open one), for the log's verdict.</summary>
    public static IEnumerable<SwingOdds> ClosedOdds()
    {
        foreach (var ((attacker, _), o) in OddsBySwing)
            if (!OpenOdds.TryGetValue(attacker, out var open) || !ReferenceEquals(open, o)) yield return o;
    }

    /// <summary>For the offline check: marks the next ChoosePart calls as a blow from <paramref name="attacker"/> at <paramref name="victim"/>
    /// in swing <paramref name="seq"/>, as the Apply prefix does; null ends the mark.</summary>
    public static void TestContact(ulong attacker, CharacterId attackerId, ulong victim, int seq, bool? takes = null, float luck = 0)
    {
        s_contact = Mark(attacker, attackerId, victim, seq);
        if ((takes is not null || luck > 0) && s_contact is { Call: { } call } c)
        {
            bool t = takes ?? true;
            c.Odds = new SwingOdds { Seq = seq, Part = call, Q = t ? 1 : 0, Takes = t, LuckBase = luck };
            c.Seed = 1;
        }
    }

    public static void TestEndContact() => s_contact = null;

    static Contact? Mark(ulong attacker, CharacterId attackerId, ulong victim, int seq)
    {
        if (!Queues.TryGetValue(attacker, out var entry))
        {
            if (AimAt(attacker, victim) is { } aimed)
            {   // 0.9.0: no plan, but the player aims at a part: this swing (each of its blows) is called on it
                var one = new CatsCore.SwingQueue([aimed]);
                string? c1 = one.Blow(victim, seq);
                Counters.Add("blow.aimed");
                return new Contact { Attacker = attacker, Victim = victim, Seq = seq, Call = c1, Queue = one };
            }
            if (Proof is null) return null;   // without the proof file only a plan from the overlay (Plan) queues calls
            if (Queues.Count >= QueueCap) { Queues.Clear(); Counters.Add("queue.cap"); }
            entry = (attackerId, new CatsCore.SwingQueue(Proof.Calls));
            Queues[attacker] = entry;
            Counters.Add("queue.new");
        }
        var q = entry.Queue;
        if (q.Finished && q.Locked) return null;
        string? call = q.Blow(victim, seq);
        Counters.Add(call is null ? (q.Locked && q.Target != victim ? "blow.other_target" : "blow.no_call") : "blow.called");
        return new Contact { Attacker = attacker, Victim = victim, Seq = seq, Call = call, Queue = q };
    }

    /// <summary>A called swing's odds from the world (step 3): Meitou's own block / dodge chance with the base-game constants, CATS's
    /// precision rule, the part's share of the game's roll on the victim's body now, and the swing's precision roll (the mod's own stream).</summary>
    static SwingOdds Work(World world, int a, int d, ulong attackerKey, int seq, string part, bool downed = false, bool preview = false)
    {
        var table = world.Characters;
        var ac = table.Cold(a);
        var dc = table.Cold(d);
        var o = new SwingOdds { Seq = seq, Part = part };
        float atk = Combat(world)?.StateOf(table.IdOf(a)).AttackSkill ?? 0;
        if (preview && atk <= 0 && ac is { Stats: { } pst, Fighter: { } pf, Medical: { } pm })
            atk = (pf.Unarmed ? pst[StatsEnumerated.MartialArts] : pst[StatsEnumerated.MeleeAttack]) * pst.Scale
                + pf.AttackBonus + (pf.Unarmed ? 0 : pf.Weapon?.Stats.AttackMod ?? 0) - pm.DustAttackPenalty;
        float defence = 0;
        if (dc is { Fighter: { } f, Stats: { } st, Medical: { } med })
        {
            var c = CombatConstants.BaseGame;
            if (downed)
            {   // a follow-up on a downed target: no block, no dodge, no defence
                o.Defence = "down";
            }
            else if (f.CanBlock)
            {
                defence = DefenceFormulas.Defence(st[StatsEnumerated.MeleeDefence] * st.Scale, f.Weapon!.Stats.DefenceMod, true, f.DefenceBonus, f.Guarding);
                o.DefendPercent = DefenceFormulas.BlockChance(defence, atk, c);
                if (ac?.Fighter is { Unarmed: true, IsAnimal: false }) o.DefendPercent *= DefenceFormulas.FistBlockFactor(st[StatsEnumerated.MartialArts]);
                o.Defence = "block";
            }
            else
            {
                defence = DefenceFormulas.EffectiveDefence(st[StatsEnumerated.MartialArts] * st.Scale, f.EncumbranceFactor, Speed.LegFactor(med), f.DefenceBonus, f.Guarding);
                o.DefendPercent = DefenceFormulas.BlockChance(defence, atk, c, 0, 95);
                o.Defence = "dodge";
            }
            Span<float> w = stackalloc float[Math.Min(med.Parts.Count, 16)];
            int idx = -1;
            for (int i = 0; i < w.Length; i++)
            {
                var p = med.Parts[i];
                bool gone = p.Flesh <= -p.MaxHp || (p.Limb == LimbState.Stump && p.Template.Type is BodyPartType.Arm or BodyPartType.Leg);
                w[i] = gone ? 0 : p.HitWeight * p.HitMult;
                if (string.Equals(p.Template.Name, part, StringComparison.OrdinalIgnoreCase)) idx = i;
            }
            o.Share = Odds.Share(w, idx);
        }
        o.Floor = Odds.LandFloor(o.DefendPercent);
        // the budget (Budget.cs): pool stat s, Focus spent (overdraw allowed), Guard on this target's part, the precision from the gap
        float weaponSkill = 0, s = 0, strength = 0, cutFactor = Budget.CutFactor(null);
        var wclass = Budget.Weapon.Light;
        if (ac is { Stats: { } ast, Fighter: { } af })
        {
            bool ranged = af.Crossbow is not null;
            var wskill = ranged ? StatsEnumerated.Crossbows : af.WeaponSkill;
            var askill = ranged ? StatsEnumerated.Crossbows : StatsEnumerated.MeleeAttack;
            weaponSkill = ast[wskill] * ast.Scale;
            s = (ast[StatsEnumerated.Perception] + ast[StatsEnumerated.Dexterity] + ast[askill] + ast[wskill]) * ast.Scale / 4;
            strength = ast[StatsEnumerated.Strength] * ast.Scale;
            wclass = ranged ? Budget.Weapon.Light : WeaponClass(af.WeaponSkill);
            cutFactor = ranged || af.Unarmed ? Budget.CutFactor(null) : Budget.CutFactor(af.Weapon!.Stats.CutMultiplier);
        }
        ulong victimKey = Rng.Key(table.IdOf(d));
        o.S = s;
        o.Stacks = Guard.Stacks(victimKey, part);
        o.Cost = Budget.Cost(wclass, strength, part, weaponSkill, o.Stacks);
        if (preview)
        {   // the overlay: what the call would cost now, nothing spent
            o.FocusBefore = Pools.TryGetValue(attackerKey, out var seen) ? seen.Pool.Focus : Budget.FocusMax(s);
            o.Short = Math.Max(0, o.Cost - o.FocusBefore);
        }
        else
        {
            if (!Pools.TryGetValue(attackerKey, out var entry))
            {
                if (Pools.Count >= PoolCap) { Pools.Clear(); Counters.Add("pool.cap"); }
                entry = (table.IdOf(a), new Budget.Pool(Budget.FocusMax(s)), s);
            }
            entry.Pool.SetMax(Budget.FocusMax(s));
            Pools[attackerKey] = (entry.Id, entry.Pool, s);
            o.FocusBefore = entry.Pool.Focus;
            o.Short = entry.Pool.Spend(o.Cost);
            Guard.Add(victimKey, part);
            if (o.Short > 0) Counters.Add("budget.overdraw");
        }
        o.LuckBase = Math.Clamp(Budget.Luck(s, cutFactor, 0, part) * LuckScale, 0, 1);
        float q = Budget.Precision(atk, defence, part, weaponSkill, o.Short);
        if (ac?.Fighter?.Crossbow is { } cb && cb.Stats.Range > 0)
        {
            float dist = System.Numerics.Vector3.Distance(table.Previous[a].Position, table.Previous[d].Position);
            q = Math.Max(Budget.PrecisionFloor, q * Budget.RangeFactor(dist, cb.Stats.Range));
        }
        o.Q = q;
        o.PartChance = Odds.PartChance(o.Q, o.Share);
        if (!preview) o.Takes = Odds.Takes(Rng.Float(Rng.Hash(world.Seed, attackerKey, Purpose, (ulong)(uint)seq)), o.Q);
        return o;
    }

    static World? s_combatWorld;
    static CombatSystem? s_combat;

    static CombatSystem? Combat(World world)
    {
        if (!ReferenceEquals(world, s_combatWorld)) { s_combatWorld = world; s_combat = world.Systems.OfType<CombatSystem>().FirstOrDefault(); }
        return s_combat;
    }

    /// <summary>One follow-up blow on a downed target (Finisher): the next queued call, its odds against a defenceless body, a cinematic shot,
    /// and Meitou's own execution blow (CombatSystem.Execute) inside a CATS mark, so ChoosePart forces the call and the lucky strike rolls.
    /// Serial (CatsSystem.SlowWorld). Returns (the call, the target died) or null when nothing was struck.</summary>
    public static (string Call, bool Died, SwingOdds Odds)? FinisherStrike(World world, CombatSystem combat, int a, int d, int seq, int blow)
    {
        var table = world.Characters;
        var aid = table.IdOf(a);
        ulong ak = Rng.Key(aid), vk = Rng.Key(table.IdOf(d));
        var c = Mark(ak, aid, vk, seq);
        if (c is not { Call: { } call }) return null;
        var o = Work(world, a, d, ak, seq, call, downed: true);
        OpenOdds[ak] = o;
        if (OddsBySwing.Count >= OddsCap) { OddsBySwing.Clear(); Counters.Add("odds.cap"); }
        OddsBySwing[(ak, seq)] = o;
        c.Odds = o;
        c.VictimFighter = table.Cold(d)?.Fighter;
        c.Seed = world.Seed;
        // no camera shot for a follow-up (the user's play 2026-11-21: a downed target drew shot after shot and the camera "locked"); a death
        // still gets PZA's SlowMo's kill shot through the Kit
        Counters.Add("camera.followup_skipped");
        var before = s_contact;
        s_contact = c;
        bool died;
        try { died = combat.Execute(world, a, d, blow); }
        finally { s_contact = before; }
        if (s_lines++ < LineCap)
            Log.Line($"follow-up on a downed target by {table.Cold(a)?.Name}: call {call} (precision {o.Q:P0}, roll {(o.Takes ? "takes" : "misses")}; Focus {o.FocusBefore:0} - {o.Cost:0}){(died ? "; the target died" : "")}");
        return (call, died, o);
    }

#pragma warning disable IDE1006 // Harmony's injected parameter names (__instance, __args, __result, __state, __exception)

    // ---- CombatSystem.Apply: mark our own blows

    public static void ApplyPrefix(World world, in Effect e, ref Contact? __state)
    {
        __state = s_contact;   // the mark to put back (a nested call is safe)
        try
        {
            if (Proof is null && Queues.Count == 0 && AimCalls.Count == 0 || e.Kind != CombatSystem.BlowEffect) return;
            var table = world.Characters;
            if (e.Source < 0 || e.Target < 0 || e.Source >= table.HighWater || e.Target >= table.HighWater) return;
            if (table.Cold(e.Source) is not { } ac || (!(Proof?.AnyAttacker ?? false) && !ac.IsPlayer)) return;
            var aid = table.IdOf(e.Source);
            ulong ak = Rng.Key(aid);
            int seq = (int)e.Amount;
            var c = Mark(ak, aid, Rng.Key(table.IdOf(e.Target)), seq);
            if (c is { Call: { } call })
            {
                if (!OpenOdds.TryGetValue(ak, out var o) || o.Seq != seq)
                {   // a new called swing: its odds and its precision roll, once
                    o = Work(world, e.Source, e.Target, ak, seq, call);
                    OpenOdds[ak] = o;
                    if (OddsBySwing.Count >= OddsCap) { OddsBySwing.Clear(); Counters.Add("odds.cap"); }
                    OddsBySwing[(ak, seq)] = o;
                    Counters.Add(o.Takes ? "swing.call_takes" : "swing.call_misses");
                    CameraLink.SwingOpened(ak, aid, table.IdOf(e.Target), seq);   // step 6: one cinematic shot per called swing
                    if (s_lines++ < LineCap)
                        Log.Line($"odds, swing {seq} by {ac.Name}: call {o.Part}; land >= {o.Floor:P0} ({o.Defence} {o.DefendPercent:0}%); " +
                                 $"called part on a landed blow {o.PartChance:P0} (precision {o.Q:P0}, the game's own share {o.Share:P0}); roll: {(o.Takes ? "takes" : "misses")}; " +
                                 $"Focus {o.FocusBefore:0} - {o.Cost:0} (Guard {o.Stacks:0.0}{(o.Short > 0 ? $", {o.Short:0} short" : "")}); luck {o.LuckBase:P1} before armour");
                }
                c.Odds = o;
            }
            if (c is not null)
            {
                c.VictimFighter = table.Cold(e.Target)?.Fighter;
                c.Seed = world.Seed;
            }
            s_contact = c;
        }
        catch (Exception ex)
        {
            Counters.Add("error.apply_prefix");
            Log.Line("apply prefix error (this blow is left alone): " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    // ---- 0.9.0: CombatSystem.BoltHit(World, in Projectile, int victim, bool intended): a round fired by an attacker that aims at a part

    static System.Reflection.FieldInfo? s_pId, s_pShooter, s_pShooterGen;
    static readonly Dictionary<ulong, long> s_lastRangedShot = [];

    /// <summary>Reads the boxed Projectile's id and shooter (Meitou keeps the struct internal); false when its fields are not there.</summary>
    public static bool ProjectileFields(Type t)
    {
        s_pId = t.GetField("Id");
        s_pShooter = t.GetField("Shooter");
        s_pShooterGen = t.GetField("ShooterGeneration");
        return s_pId?.FieldType == typeof(int) && s_pShooter?.FieldType == typeof(int) && s_pShooterGen?.FieldType == typeof(int);
    }

    public static void BoltPrefix(object[] __args, ref Contact? __state)
    {
        __state = s_contact;
        try
        {
            if ((AimCalls.Count == 0 && Queues.Count == 0) || __args.Length < 3 || __args[0] is not World world || __args[1] is not { } p || __args[2] is not int v) return;
            var table = world.Characters;
            if (v < 0 || v >= table.HighWater) return;
            var aid = new CharacterId((int)s_pShooter!.GetValue(p)!, (int)s_pShooterGen!.GetValue(p)!);
            if (!table.TryResolveNext(aid, out int a)) return;
            ulong ak = Rng.Key(aid), vk = Rng.Key(table.IdOf(v));
            int seq = (int)s_pId!.GetValue(p)!;
            CatsCore.SwingQueue q;
            string? call;
            if (Queues.TryGetValue(ak, out var planned) && planned.Queue.Blow(vk, seq) is { } queuedCall)
            {
                q = planned.Queue;
                call = queuedCall;
            }
            else if (AimAt(ak, vk) is { } aimed)
            {
                q = new CatsCore.SwingQueue([aimed]);
                call = q.Blow(vk, seq);
            }
            else return;
            if (call is null) return;
            var c = new Contact { Attacker = ak, Victim = vk, Seq = seq, Call = call, Queue = q };
            var o = Work(world, a, v, ak, seq, call);
            if (OddsBySwing.Count >= OddsCap) { OddsBySwing.Clear(); Counters.Add("odds.cap"); }
            OddsBySwing[(ak, seq)] = o;
            c.Odds = o;
            c.VictimFighter = table.Cold(v)?.Fighter;
            c.Seed = world.Seed;
            Counters.Add(o.Takes ? "shot.call_takes" : "shot.call_misses");
            // one cinematic shot for a burst, not one a round: a called round opens a shot only 1.5 s after this shooter's last one
            if (!s_lastRangedShot.TryGetValue(ak, out long last) || world.Tick - last >= 45)
            {
                s_lastRangedShot[ak] = world.Tick;
                if (s_lastRangedShot.Count > 256) s_lastRangedShot.Clear();
                CameraLink.SwingOpened(ak, aid, table.IdOf(v), seq);
            }
            if (s_lines++ < LineCap)
                Log.Line($"called round {seq} by {table.Cold(a)?.Name}: {call}; part on a hit {o.PartChance:P0} (precision {o.Q:P0}); roll: {(o.Takes ? "takes" : "misses")}; " +
                         $"Focus {o.FocusBefore:0} - {o.Cost:0}{(o.Short > 0 ? $" ({o.Short:0} short)" : "")}");
            s_contact = c;
        }
        catch (Exception ex)
        {
            Counters.Add("error.bolt_prefix");
            Log.Line("bolt prefix error (this round is left alone): " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    public static Exception? BoltFinalizer(Exception? __exception, Contact? __state)
    {
        s_contact = __state;
        return __exception;
    }

    public static Exception? ApplyFinalizer(Exception? __exception, Contact? __state)
    {
        s_contact = __state;
        return __exception;
    }

    // ---- MedicalState.ChoosePart: force the call inside our own mark (the context comes boxed in __args: its Options is the world's own)

    public static void Prefix(MedicalState __instance, object[] __args, bool lowStrike, ref Swap? __state)
    {
        __state = null;
        s_prefixRan = true;
        try
        {
            if (s_contact is not { } c || __args.Length == 0 || __args[0] is not MedicalContext ctx) return;
            Counters.Add("choosepart.asked");
            if (ctx.CharacterKey != c.Victim) { Counters.Add("choosepart.other_body"); return; }
            c.Queue.Landed(c.Victim, c.Seq);
            string? wanted = CatsCore.Called(c.Call, lowStrike);
            if (wanted is null)
            {
                Counters.Add(c.Call is not null ? "call.skipped_low_strike" : "call.none");
                return;
            }
            if (c.Odds is { Takes: false })
            {   // step 3: this swing's precision roll missed: the game rolls the part
                Counters.Add("call.precision_missed");
                Overlay.Report($"called {wanted}: off target (the precision roll missed; the game picked the part)");
                return;
            }
            (string Id, string Name)? part = null;
            foreach (var p in __instance.Parts)
                if (string.Equals(p.Template.Name, wanted, StringComparison.OrdinalIgnoreCase)) { part = (p.Template.StringId, p.Template.Name); break; }
            if (part is null) { Counters.Add("call.no_such_part"); return; }   // another race's body (no part of that name)
            var opts = ctx.Options;
            __state = new Swap { Options = opts, Old = opts.ForcedHitPart, Wanted = wanted, Key = c.Victim };
            opts.ForcedHitPart = part;
            Counters.Add("call.forced");
        }
        catch (Exception e)
        {
            __state = null;
            Counters.Add("error.prefix");
            Log.Line("prefix error (this hit rolls as usual): " + e.GetType().Name + ": " + e.Message);
        }
    }

    public static void Postfix(MedicalState __instance, object[] __args, int __result, Swap? __state)
    {
        bool ran = s_prefixRan;
        s_prefixRan = false;
        if (__state is null)
        {
            // another mod's prefix ran first and skipped ours (and the game's roll): our blow still landed; say so once
            if (!ran && s_contact is { } c && __args.Length > 0 && __args[0] is MedicalContext ctx && ctx.CharacterKey == c.Victim)
            {
                c.Queue.Landed(c.Victim, c.Seq);
                Counters.Add("call.skipped_by_other_mod");
                if (!s_skippedLogged) { s_skippedLogged = true; Log.Line("another mod picked this hit's part before CATS could (its prefix skipped ours): that call is lost; logged once"); }
            }
            return;
        }
        __state.Options.ForcedHitPart = __state.Old;   // first, whatever happens next
        __state.Options = null!;
        try
        {
            string? picked = __result >= 0 && __result < __instance.Parts.Count ? __instance.Parts[__result].Template.Name : null;
            var outcome = CatsCore.Judge(__state.Wanted, picked);
            Last = (__state.Key, __result, outcome == CatsCore.Outcome.Served);
            if (picked is not null && s_contact is { Odds: { } odds } lc && string.Equals(picked, odds.Part, StringComparison.OrdinalIgnoreCase))
                LuckyStrike(__instance, __result, lc, odds);
            Counters.Add(outcome == CatsCore.Outcome.Served ? "call.served" : "call.fell_back");
            Overlay.Report(outcome == CatsCore.Outcome.Served ? $"called {__state.Wanted}: HIT" : $"called {__state.Wanted}: struck {picked ?? "another part"} (that part is gone)");
            if (s_lines++ < LineCap)
                Log.Line($"called hit on {__state.Key:x}: wanted {__state.Wanted}, the game took {picked ?? "?"} " +
                         $"({(outcome == CatsCore.Outcome.Served ? "served" : "fell back: that part is gone or a stump, or another mod picked first")})");
        }
        catch (Exception e)
        {
            Counters.Add("error.postfix");
            Log.Line("postfix error: " + e.GetType().Name + ": " + e.Message);
        }
    }

    /// <summary>The lucky strike (Budget.Luck): a blow of a called swing that landed on the called head / arm / leg takes it off with the
    /// luck chance, less the armour that covers that part (Meitou's own ArmourStack, the coverage read at the median roll). It leaves the
    /// part at the very edge (flesh -MaxHp + 0.01) before the blow's damage is applied, so Meitou's own CheckPart decides what follows:
    /// a destroyed head kills (and is cut off under the Decapitation / Dismemberment settings), a destroyed limb is severed under the
    /// Dismemberment setting. A blow the armour stops completely does nothing more. Deterministic: the mod's own random stream.</summary>
    static void LuckyStrike(MedicalState medical, int index, Contact c, SwingOdds odds)
    {
        if (PickTime.Settings.LuckyStrike == "Off") { Counters.Add("luck.off"); return; }   // the setting: cuts left to the game and other mods
        if (odds.LuckBase <= 0 || Budget.PartLuck(odds.Part) <= 0 || index < 0 || index >= medical.Parts.Count) return;   // the torso is never taken off
        var p = medical.Parts[index];
        if (p.Flesh <= -p.MaxHp) return;
        float armourCut = 0;
        if (c.VictimFighter is { } vf)
        {
            var pieces = vf.Armour;
            if (pieces.Length > 0)
            {
                Span<bool> cover = pieces.Length <= 32 ? stackalloc bool[pieces.Length] : new bool[pieces.Length];
                for (int i = 0; i < pieces.Length; i++) cover[i] = ArmourStack.Covers(pieces[i].Data, p.Template.StringId, 0.5f);
                armourCut = ArmourStack.Stack(pieces, cover, 0).CutReduction;
            }
        }
        float chance = Math.Clamp(odds.LuckBase * (1 - Math.Clamp(armourCut, 0, 1)), 0, 1);
        float roll = Rng.Float(Rng.Hash(c.Seed, c.Victim, Purpose, ((ulong)(uint)c.Seq << 16) | (uint)(c.LuckRolls++ & 0xFFFF) | 0x8000_0000_0000UL));
        Counters.Add("luck.rolled");
        if (roll >= chance) return;
        p.Flesh = -p.MaxHp + 0.01f;
        Counters.Add("luck.strike." + (Budget.IsHead(odds.Part) ? "head" : "limb"));
        Log.Line($"LUCKY STRIKE on {c.Victim:x}: the {odds.Part} is at the edge before this blow lands (chance {chance:P1}: luck {odds.LuckBase:P1}, armour {armourCut:P0}); Meitou's rules decide the rest");
    }

    /// <summary>The game threw inside ChoosePart: put the override back anyway, and let the exception go on.</summary>
    public static Exception? Finalizer(Exception? __exception, Swap? __state)
    {
        if (__state is { Options: not null })
        {
            __state.Options.ForcedHitPart = __state.Old;
            Counters.Add("error.game_threw");
        }
        return __exception;
    }
#pragma warning restore IDE1006
}
