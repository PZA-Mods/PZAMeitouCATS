// PZA's CATS for Meitou. Author: PZA. Licence: GPLv3 or later.
// Working beside Manual Combat for Meitou (by Leviathanu, GPLv3; github.com/leviathanu158/ManualCombat). With manual combat on, the fighter the
// player fights by hand swings only when the player presses (its own StartAttack rule), at the enemy the player aims at. The user, 2026-11-29:
// "they'd both be toggleable within WASD's settings ... if Manual is on, yeah, CATS stands down". So, for that one fighter, CATS sends no
// attack order and no stay-on-target nudge (they would fight Manual Combat's own target choice); a plan still applies: each hand-made swing
// at the called target lands on the called part. Read only, by name: ManualCombat.ManualCombatSystem.For(World) and its Controls(World, int).
// Without Manual Combat (or with it off) every answer is "no" and CATS works as before.
// 0.9.1: PZA's Soulsborne Combat (PZA.SoulsCombat.Meitou.SoulsCombatSystem) has the same two members and fights its character by hand in the
// same way. It was not looked for, so both mods sent orders for the same fighter. CATS now stands down for either.
using System.Reflection;
using HarmonyLib;
using Meitou.Simulation;

namespace PZA.Cats.Meitou;

public static class ManualCombatLink
{
    public const string TypeName = "ManualCombat.ManualCombatSystem";
    /// <summary>Every mod that fights a character by hand through For(World) and Controls(World, int).</summary>
    public static readonly string[] TypeNames = [TypeName, "PZA.SoulsCombat.Meitou.SoulsCombatSystem"];

    static readonly object s_bindLock = new();
    static readonly List<(string Name, MethodInfo For, MethodInfo Controls)> s_found = [];
    static readonly HashSet<string> s_done = [];
    static readonly HashSet<MethodInfo> s_patched = [];
    static Harmony? s_harmony;
    static long s_nextLook;
    static bool s_said;

    /// <summary>Stores the mod's Harmony instance so Controls(World, int) can be postfixed for Take over mode.</summary>
    public static void Init(Harmony harmony) => s_harmony = harmony;

    /// <summary>For the offline check: forget what was found.</summary>
    public static void Reset() { lock (s_bindLock) { s_found.Clear(); s_done.Clear(); s_nextLook = 0; s_said = false; } }

    /// <summary>For the offline check: a stand-in type with the same two members.</summary>
    public static Type? Override;

    static bool Bind()
    {
        // The other mod may load after CATS: look again every 10 seconds for the ones not found yet.
        long now = Environment.TickCount64;
        if (s_done.Count < TypeNames.Length && now >= s_nextLook)
        {
            lock (s_bindLock)
            {
                if (s_done.Count < TypeNames.Length && now >= s_nextLook)
                {
                    s_nextLook = now + 10_000;
                    foreach (string name in TypeNames)
                    {
                        if (s_done.Contains(name)) continue;
                        var t = name == TypeName && Override is not null ? Override
                            : AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(name, false)).FirstOrDefault(x => x is not null);
                        if (t is null) continue;
                        s_done.Add(name);
                        var f = t.GetMethod("For", BindingFlags.Public | BindingFlags.Static, [typeof(World)]);
                        var c = t.GetMethod("Controls", BindingFlags.Public | BindingFlags.Instance, [typeof(World), typeof(int)]);
                        if (f is null || c is null)
                        {
                            Log.Line($"{name} found, but without For(World) / Controls(World, int): CATS does not stand down for it");
                            continue;
                        }
                        s_found.Add((name, f, c));
                        bool takeoverPatched = false;
                        if (s_harmony is not null && Override is null && s_patched.Add(c))
                        {
                            try
                            {
                                s_harmony.Patch(c, postfix: new HarmonyMethod(typeof(ManualCombatLink), nameof(ControlsPostfix)));
                                takeoverPatched = true;
                            }
                            catch (Exception ex)
                            {
                                Log.Line($"{name}.Controls takeover patch failed ({ex.GetType().Name}): Assist swings only");
                            }
                        }
                        Log.Line($"{name} found: mode {PickTime.Settings.ManualCombatMode}" +
                                 (takeoverPatched ? " (Take over ready: yields control while a CATS queue runs)" : " (your own swings take the calls)"));
                    }
                }
            }
        }
        return s_found.Count > 0;
    }

    static bool HasActiveQueue(World? world, int slot)
    {
        if (slot < 0 || world?.Characters is not { } table) return false;
        if (slot >= table.Previous.Length) return false;
        var q = CalledShots.QueueOf(Rng.Key(table.IdOf(slot)));
        return q is not null && q.Locked && !q.Finished;
    }

#pragma warning disable IDE1006
    /// <summary>In Take over mode, temporarily yields Manual Combat control while a locked CATS queue is running for this fighter, then hands control back automatically.</summary>
    static void ControlsPostfix(World __0, int __1, ref bool __result)
    {
        if (!__result || PickTime.Settings.ManualCombatMode != "Take over") return;
        try
        {
            if (HasActiveQueue(__0, __1))
            {
                __result = false;
                Counters.Add("manual.takeover");
            }
        }
        catch (Exception) { Counters.Add("error.manualcombat"); }
    }
#pragma warning restore IDE1006

    /// <summary>A manual-combat mod fights <paramref name="slot"/> by hand now (its manual mode on, this is its character). Tick thread.</summary>
    public static bool HandFought(World world, int slot)
    {
        if (!Bind()) return false;
        foreach (var (name, f, c) in s_found)
        {
            try
            {
                var system = f.Invoke(null, [world]);
                bool hand = system is not null && c.Invoke(system, [world, slot]) is true;
                if (!hand) continue;
                if (!s_said) { s_said = true; Log.Line($"{name} has this fighter: CATS stands down its orders (calls still land on your swings)"); }
                return true;
            }
            catch (Exception ex)
            {
                Counters.Add("error.manualcombat");
                if (!s_said) { s_said = true; Log.Line("Manual combat link error (CATS goes on without it): " + ex.GetType().Name); }
            }
        }
        return false;
    }
}
