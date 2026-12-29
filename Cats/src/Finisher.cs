// PZA's CATS for Meitou. Author: PZA. Licence: GPLv3 or later.
// Heads by choice: the queued calls keep going on a downed target (FinisherCore has the rules and why). Each tick (serial, CatsSystem):
// every CATS attacker whose locked target is down gets a follow-up; each blow is Meitou's own execution blow (CalledShots.FinisherStrike).
// The swing on screen: on Meitou 0.21+ the attacker plays its own last attack through ModContext.AddCombatMove (animation only, it lands
// nothing), found by reflection because this DLL is built against 0.20.1, which lacks it; on 0.20.1 the blows land without the swing.
using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using Meitou.Data.Gameplay.Combat;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Combat;

namespace PZA.Cats.Meitou;

public static class Finisher
{
    sealed class Job
    {
        public readonly FinisherCore Core = new();
        public CombatTechnique? Technique;
        public int SwingTicks;
        public int Seq = -1000;
        public long LastWalk = long.MinValue;
    }

    static readonly Dictionary<ulong, Job> Jobs = [];
    static World? s_world;
    const int Cap = 256;
    /// <summary>The moves on screen, published each tick for the animation step (read in parallel: replaced, never changed).</summary>
    static volatile Dictionary<long, (CombatTechnique Technique, long Start, int Ticks)> s_moves = [];

    static CharacterId IdOfKey(ulong key) => new((int)(key & 0xFFFFFFFF), (int)(key >> 32));

    /// <summary>The attacker has a follow-up under way (its Focus keeps refilling: it is fighting).</summary>
    public static bool IsActive(CharacterId id) => Jobs.TryGetValue(Rng.Key(id), out var j) && j.Core.Active;

    const int WalkBackTicks = 30;
    const float StandOff = 12f;

    public static void Step(World world, CombatSystem combat)
    {
        if (!ReferenceEquals(world, s_world)) { s_world = world; Jobs.Clear(); s_moves = []; }
        var table = world.Characters;
        var moves = new Dictionary<long, (CombatTechnique, long, int)>();
        foreach (var (aid, q) in CalledShots.AllQueues)
        {
            if (!q.Locked) continue;
            ulong ak = Rng.Key(aid);
            if (!table.TryResolveNext(aid, out int a) || table.Cold(a) is not { } ac) continue;
            if (!Jobs.TryGetValue(ak, out var job))
            {
                if (Jobs.Count >= Cap) { Jobs.Clear(); Counters.Add("finish.cap"); }
                job = new Job();
                Jobs[ak] = job;
            }
            // remember the attacker's own attack (its clip and length) for the follow-up's swing
            if (combat.Playing(aid, world.Tick) is { IsAttack: true } playing)
            {
                job.Technique = playing.Technique;
                job.SwingTicks = combat.StateOf(aid).AttackTicks;
            }
            var tid = IdOfKey(q.Target);
            bool targetKnown = table.TryResolveNext(tid, out int d) && table.Cold(d) is { Medical: not null };
            var dc = targetKnown ? table.Cold(d) : null;
            bool down = dc?.Medical is { Incapacitated: true, Dead: false };
            bool dead = dc?.Medical is null || dc.Medical.Dead;
            bool able = ac is { Fighter: not null, Medical.Incapacitated: false };
            bool inReach = false;
            if (targetKnown)
            {
                var prev = table.Previous;
                float reach = Math.Max(25f, combat.StateOf(aid).Reach * 1.5f);
                inReach = Vector3.Distance(prev[a].Position, prev[d].Position) <= reach;
            }
            // the game's AI walks a fighter off a downed body: while a follow-up is on, walk it back next to the body (Meitou's own MoveOrder)
            if (job.Core.Active && targetKnown && !inReach && world.Tick - job.LastWalk >= WalkBackTicks)
            {
                var prev = table.Previous;
                var from = prev[a].Position;
                var to = prev[d].Position;
                var dir = from - to;
                dir.Y = 0;
                var spot = dir.LengthSquared() > 1e-4f ? to + Vector3.Normalize(dir) * StandOff : to + new Vector3(StandOff, 0, 0);
                world.Defer(new MoveOrder([aid], spot) { Tick = world.Tick + 1 });
                job.LastWalk = world.Tick;
                Counters.Add("finish.walk_back");
            }
            bool wasActive = job.Core.Active;
            var act = job.Core.Step(world.Tick, world.TickSeconds, down, dead, q.Left > 0, able, inReach, CalledShots.Mercy, job.SwingTicks);
            if (!wasActive && job.Core.Active)
            {
                Counters.Add("finish.start");
                Log.Line($"heads by choice: {ac.Name}'s target is down with {q.Left} call(s) left: follow-up blows begin");
            }
            if (act == FinisherCore.Act.Strike && targetKnown)
            {
                var r = CalledShots.FinisherStrike(world, combat, a, d, job.Seq--, job.Core.Blows);
                Counters.Add(r is null ? "finish.no_call" : r.Value.Died ? "finish.kill" : "finish.blow");
            }
            else if (act == FinisherCore.Act.End)
            {
                Counters.Add("finish.end");
                Log.Line($"heads by choice: {ac.Name}'s follow-up ends ({(dead ? "the target is dead" : q.Left == 0 ? "no calls left" : CalledShots.Mercy ? "Mercy" : !able ? "the attacker is down" : !inReach ? "out of reach" : "the target is up")}; {job.Core.Blows} blow(s))");
            }
            if (job.Core.Active && job.Core.MoveStart >= 0 && job.Technique is { } tech)
                moves[(long)ak] = (tech, job.Core.MoveStart, job.Core.MoveTicks);
        }
        s_moves = moves;
    }

    /// <summary>The follow-up's swing for <paramref name="id"/> at <paramref name="tick"/> (parallel-safe: reads the published moves), or null.</summary>
    public static (CombatTechnique Technique, float Progress)? MoveFor(CharacterId id, long tick)
    {
        var moves = s_moves;
        if (!moves.TryGetValue((long)Rng.Key(id), out var m) || m.Ticks <= 0) return null;
        float p = (tick - m.Start) / (float)m.Ticks;
        return p < 0 || p > 1 ? null : (m.Technique, p);
    }

    /// <summary>Registers the swing's animation through ModContext.AddCombatMove when the game has it (Meitou 0.21+): a CombatMoveSource
    /// delegate is built at run time (an expression tree), since this DLL cannot name CombatMove / CombatMoveSource (0.20.1 lacks them).</summary>
    public static void HookAnimation(ModContext context)
    {
        try
        {
            var add = context.GetType().GetMethod("AddCombatMove");
            var srcType = add?.GetParameters() is [{ ParameterType: var pt }] ? pt : null;
            var moveType = srcType?.GetMethod("Invoke")?.ReturnType is { } rt ? Nullable.GetUnderlyingType(rt) ?? rt : null;
            var ctor = moveType?.GetConstructor([typeof(CombatTechnique), typeof(float)]);
            if (add is null || srcType is null || moveType is null || ctor is null)
            {
                Log.Line("heads by choice: the game has no AddCombatMove (Meitou 0.20.x): follow-up blows land without their swing on screen");
                return;
            }
            var world = Expression.Parameter(typeof(World), "world");
            var id = Expression.Parameter(typeof(CharacterId), "id");
            var tick = Expression.Parameter(typeof(long), "tick");
            var r = Expression.Variable(typeof((CombatTechnique Technique, float Progress)?), "r");
            var nullableMove = typeof(Nullable<>).MakeGenericType(moveType);
            var call = Expression.Call(typeof(Finisher).GetMethod(nameof(MoveFor))!, id, tick);
            var value = Expression.Property(r, "Value");
            var body = Expression.Block([r],
                Expression.Assign(r, call),
                Expression.Condition(Expression.Property(r, "HasValue"),
                    Expression.Convert(Expression.New(ctor, Expression.Field(value, "Item1"), Expression.Field(value, "Item2")), nullableMove),
                    Expression.Constant(null, nullableMove)));
            var source = Expression.Lambda(srcType, body, world, id, tick).Compile();
            add.Invoke(context, [source]);
            Log.Line("heads by choice: follow-up swings play the attacker's own attack (AddCombatMove)");
        }
        catch (Exception e)
        {
            Log.Line("heads by choice: AddCombatMove could not be used (" + e.GetType().Name + "): follow-up blows land without their swing on screen");
        }
    }
}
