// PZA's CATS for Meitou. Author: PZA. Licence: GPLv3 or later.
// How a fighter with a CATS plan swings (the user approved, 2026-11-29: "Yes, build 1-4"). Two rules, both only for a fighter whose plan still has
// calls left and only at the called target; the ideas come from Manual Combat by Leviathanu (github.com/leviathanu158/ManualCombat, GPLv3), our
// own code:
//   High swings   Meitou's only direction rule for the struck part is the low strike: a technique with "low strike" can never hit the head or an
//                 arm (MedicalState.ChoosePart). So when the next call is the head or an arm, the game picks among the fighter's other swings
//                 (TechniqueChooser.ChooseAttack asked again with the low strikes left out; when none fits, the game's own pick stands). A call
//                 lost to a low strike was "call.skipped_low_strike".
//   Swing on command  (setting "Swing on command", On): the plan is the player's order, so its swings are not lost to the dice or the attack
//                 slots: CombatSystem.HasInitiative and HasSlot say yes for it, unless the target's own blow is already on its way at the
//                 fighter (then it defends as before). Without this the fighter waited its turn and often swung at others (the user's play,
//                 2026-11-21: 2 called swings of 32).
// Manual Combat's hand-fought fighter is left to Manual Combat (its swings are the player's, its own rules). All found by name; a missing method
// turns that rule off with one log line. Runs in the combat's parallel Act phase: reads the queues only (they change in serial phases), keeps
// its per-swing note [ThreadStatic], writes only the asking fighter's own slot (as the game's methods do). Deterministic: no clock, no random.
using System.Reflection;
using HarmonyLib;
using Meitou.Data.Gameplay.Combat;
using Meitou.Simulation;
using Meitou.Simulation.Combat;

namespace PZA.Cats.Meitou;

/// <summary>The rules without the game (the offline check and the fuzz harness drive them).</summary>
public static class SwingRules
{
    /// <summary>The next call needs a swing that is not a low strike (the head and the arms).</summary>
    public static bool WantsHigh(string? next) => next is not null && !CatsCore.Reachable(next, lowStrike: true) && CatsCore.Reachable(next, false);

    /// <summary>The indices of <paramref name="lowStrike"/>'s high swings, or null when the filter changes nothing (all high, or none high).</summary>
    public static int[]? HighOnly(IReadOnlyList<bool> lowStrike)
    {
        var keep = new List<int>();
        for (int i = 0; i < lowStrike.Count; i++) if (!lowStrike[i]) keep.Add(i);
        return keep.Count == 0 || keep.Count == lowStrike.Count ? null : [.. keep];
    }

    /// <summary>Swing on command: a fighter with calls left at this very target may swing now, unless the target's blow is on its way at it, Manual
    /// Combat fights it by hand, or the setting is off.</summary>
    public static bool MaySwingNow(bool settingOn, bool callsLeft, bool atCalledTarget, bool targetBlowComing, bool handFought) =>
        settingOn && callsLeft && atCalledTarget && !targetBlowComing && !handFought;
}

public static class CalledSwings
{
    [ThreadStatic] static bool s_wantHigh, s_filtering;

    static MethodInfo? s_startAttack, s_chooseAttack, s_hasInitiative, s_hasSlot, s_mayJoin, s_hasBodyRoom;
    static string? s_harmonyId;

    /// <summary>Patches what this Meitou has; each rule stands alone. Returns the lines for the log.</summary>
    public static List<string> Install(Harmony harmony)
    {
        var lines = new List<string>();
        var cs = typeof(CombatSystem);
        s_startAttack = AccessTools.Method(cs, "StartAttack");
        s_chooseAttack = AccessTools.Method(typeof(TechniqueChooser), "ChooseAttack");
        s_hasInitiative = AccessTools.Method(cs, "HasInitiative");
        s_hasSlot = AccessTools.Method(cs, "HasSlot");
        s_mayJoin = AccessTools.Method(cs, "MayJoin");
        s_hasBodyRoom = AccessTools.Method(cs, "HasBodyRoom");

        if (s_startAttack is not null && s_chooseAttack is not null && Has(s_startAttack, "i", "s") && Has(s_chooseAttack, "all", "q", "roll", "maxReach"))
        {
            s_harmonyId = harmony.Id;
            harmony.Patch(s_startAttack, prefix: new HarmonyMethod(typeof(CalledSwings), nameof(StartAttackPrefix)),
                postfix: new HarmonyMethod(typeof(CalledSwings), nameof(StartAttackPostfix)));
            var post = new HarmonyMethod(typeof(CalledSwings), nameof(ChooseAttackPostfix)) { priority = Priority.Last };
            harmony.Patch(s_chooseAttack, postfix: post);
            lines.Add("high swings for called heads and arms (StartAttack + TechniqueChooser.ChooseAttack)");
        }
        else lines.Add("high swings unavailable: this Meitou lacks StartAttack(i, s) / ChooseAttack(all, q, roll, maxReach)");

        if (s_hasInitiative is not null && s_hasSlot is not null && Has(s_hasInitiative, "i", "s", "t") && Has(s_hasSlot, "i", "t"))
        {
            harmony.Patch(s_hasInitiative, postfix: new HarmonyMethod(typeof(CalledSwings), nameof(HasInitiativePostfix)));
            harmony.Patch(s_hasSlot, postfix: new HarmonyMethod(typeof(CalledSwings), nameof(HasSlotPostfix)));
            var extras = new List<string> { "HasInitiative", "HasSlot" };
            if (s_mayJoin is not null && Has(s_mayJoin, "i", "t"))
            {
                harmony.Patch(s_mayJoin, postfix: new HarmonyMethod(typeof(CalledSwings), nameof(MayJoinPostfix)));
                extras.Add("MayJoin");
            }
            if (s_hasBodyRoom is not null && Has(s_hasBodyRoom, "i", "s"))
            {
                harmony.Patch(s_hasBodyRoom, postfix: new HarmonyMethod(typeof(CalledSwings), nameof(HasBodyRoomPostfix)));
                extras.Add("HasBodyRoom");
            }
            lines.Add($"swing on command ({string.Join(" + ", extras)})");
        }
        else lines.Add("swing on command unavailable: this Meitou lacks HasInitiative(i, s, t) / HasSlot(i, t)");
        return lines;
    }

    /// <summary>The members the rules need, for the offline check (empty = all there).</summary>
    public static List<string> Missing()
    {
        var cs = typeof(CombatSystem);
        var miss = new List<string>();
        if (AccessTools.Method(cs, "StartAttack") is not { } sa || !Has(sa, "i", "s")) miss.Add("CombatSystem.StartAttack(i, s)");
        if (AccessTools.Method(typeof(TechniqueChooser), "ChooseAttack") is not { } ca || !Has(ca, "all", "q", "roll", "maxReach")) miss.Add("TechniqueChooser.ChooseAttack");
        if (AccessTools.Method(cs, "HasInitiative") is not { } hi || !Has(hi, "i", "s", "t")) miss.Add("CombatSystem.HasInitiative(i, s, t)");
        if (AccessTools.Method(cs, "HasSlot") is not { } hs || !Has(hs, "i", "t")) miss.Add("CombatSystem.HasSlot(i, t)");
        return miss;
    }

    static bool Has(MethodInfo m, params string[] names) => names.All(n => m.GetParameters().Any(p => p.Name == n));

    /// <summary>The plan of the fighter in slot <paramref name="i"/> with calls left at the character in slot <paramref name="t"/>, or null.</summary>
    static CatsCore.SwingQueue? PlanAt(World world, int i, int t, int tGeneration)
    {
        var table = world.Characters;
        if (i < 0 || t < 0) return null;
        var q = CalledShots.QueueOf(Rng.Key(table.IdOf(i)));
        if (q is null || !q.Locked || q.Finished) return null;
        return q.Target == Rng.Key(new CharacterId(t, tGeneration)) ? q : null;
    }

#pragma warning disable IDE1006
    static void StartAttackPrefix(World world, int i, ref CombatSlot s)
    {
        s_wantHigh = false;
        try
        {
            if (s.TargetSlot < 0 || PlanAt(world, i, s.TargetSlot, s.TargetGeneration) is not { } q) return;
            if (!SwingRules.WantsHigh(q.Next) || ManualCombatLink.HandFought(world, i)) return;   // a new swing takes the next call
            s_wantHigh = true;
        }
        catch (Exception) { s_wantHigh = false; }
    }

    static void StartAttackPostfix() => s_wantHigh = false;

    static void ChooseAttackPostfix(IReadOnlyList<CombatTechnique> all, ref AttackQuery q, float roll, ref float maxReach, ref int __result)
    {
        if (!s_wantHigh || s_filtering || all is null || __result < 0 || __result >= all.Count || !all[__result].LowStrike) return;
        // If another combat mod postfixes ChooseAttack, never re-enter ChooseAttack with a shortened list (other mods index into the full table).
        if (s_chooseAttack is not null && Harmony.GetPatchInfo(s_chooseAttack)?.Postfixes.Any(p => p.owner != s_harmonyId) == true) return;
        try
        {
            s_filtering = true;
            var low = new bool[all.Count];
            for (int k = 0; k < all.Count; k++) low[k] = all[k].LowStrike;
            if (SwingRules.HighOnly(low) is not { } keep) return;
            var high = keep.Select(k => all[k]).ToList();
            int pick = TechniqueChooser.ChooseAttack(high, in q, roll, out float reach);
            if (pick < 0 || pick >= keep.Length) { Counters.Add("swing.high_none_fits"); return; }
            __result = keep[pick];
            maxReach = reach;
            Counters.Add("swing.high");
        }
        catch (Exception) { Counters.Add("error.swing_high"); }
        finally { s_filtering = false; }
    }

    static void HasInitiativePostfix(CombatSystem __instance, World world, int i, ref CombatSlot s, int t, int now, ref bool __result)
    {
        if (__result) return;
        try
        {
            if (Allowed(__instance, world, i, t) is not true) return;
            __result = true;
            if (s.YieldTo == t) s.YieldUntil = now;   // the lost roll's wait is undone
            Counters.Add("swing.on_command");
        }
        catch (Exception) { Counters.Add("error.swing_command"); }
    }

    static void HasSlotPostfix(CombatSystem __instance, World world, int i, int t, ref bool __result)
    {
        if (__result) return;
        try
        {
            if (Allowed(__instance, world, i, t) is true) { __result = true; Counters.Add("swing.slot"); }
        }
        catch (Exception) { Counters.Add("error.swing_command"); }
    }

    static void MayJoinPostfix(CombatSystem __instance, World world, int i, int t, ref bool __result)
    {
        if (__result) return;
        try
        {
            if (Allowed(__instance, world, i, t) is true) { __result = true; Counters.Add("swing.engage"); }
        }
        catch (Exception) { Counters.Add("error.swing_command"); }
    }

    static void HasBodyRoomPostfix(CombatSystem __instance, World world, int i, ref CombatSlot s, ref bool __result)
    {
        if (__result) return;
        try
        {
            if (Allowed(__instance, world, i, s.TargetSlot) is true) { __result = true; Counters.Add("swing.room"); }
        }
        catch (Exception) { Counters.Add("error.swing_command"); }
    }
#pragma warning restore IDE1006

    static bool? Allowed(CombatSystem combat, World world, int i, int t)
    {
        var table = world.Characters;
        if (t < 0 || t >= table.Previous.Length) return null;
        var tid = table.IdOf(t);
        if (PlanAt(world, i, t, tid.Generation) is null) return null;
        var target = combat.StateOf(tid);
        int myGen = table.Previous[i].Generation;
        bool blowComing = target.TargetSlot == i && target.TargetGeneration == myGen && target.AttackTech >= 0 && target.NextBlow > 0;
        return SwingRules.MaySwingNow(PickTime.Settings.SwingOnCommand == "On", true, true, blowComing, ManualCombatLink.HandFought(world, i));
    }
}
