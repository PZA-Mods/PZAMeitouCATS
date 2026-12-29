// PZA's CATS for Meitou. Author: PZA. Licence: GPLv3 or later.
// The picking state: open while the player picks a target and body parts (the in-world overlay, Shift+N; the F10 menu's
// "PZA's CATS: picking on / off" toggles it). Each control tick (WorldSession.Tick postfix, host thread) hands it to PickTime.
using HarmonyLib;
using Meitou.Game.Host;

namespace PZA.Cats.Meitou;

public static class Picking
{
    static volatile bool s_open;

    public static bool Open => s_open;
    static WorldSession? s_session;

    public static void Set(bool open)
    {
        if (s_open == open) return;
        s_open = open;
        Counters.Add(open ? "picking.open" : "picking.close");
        Log.Line(open ? $"picking opened (time: {PickTime.Settings.PickTime})" : "picking closed");
    }

    /// <summary>The F10 row: toggles picking; returns what the menu shows.</summary>
    public static string Toggle()
    {
        Set(!s_open);
        return s_open ? $"picking on (time: {PickTime.Settings.PickTime})" : "picking off";
    }

    /// <summary>Patches WorldSession.Tick() (a postfix, host thread, also while paused); false (with a line) when it is missing.</summary>
    public static bool Patch(Harmony harmony)
    {
        var tick = AccessTools.Method(typeof(WorldSession), "Tick", Type.EmptyTypes);
        // Meitou 0.27.1-nightly.20261212.2 moved Tick() to ClientSession (WorldSession's new base): Harmony patches only the method as its
        // declaring type reflects it ("Patch the declared method ClientSession::Tick", the ArgumentException of 2026-12-12)
        if (tick?.DeclaringType is { } declaring && declaring != typeof(WorldSession))
            tick = AccessTools.DeclaredMethod(declaring, "Tick", Type.EmptyTypes) ?? tick;
        if (tick is null) { Log.Line("picking time unavailable: the game lacks WorldSession.Tick()"); return false; }
        try
        {
            harmony.Patch(tick, postfix: new HarmonyMethod(typeof(Picking), nameof(TickPostfix)));
            return true;
        }
        catch (Exception e)
        {
            Log.Line("picking time unavailable: patching WorldSession.Tick failed (" + e.GetType().Name + ")");
            return false;
        }
    }

#pragma warning disable IDE1006
    // object: on Meitou 0.27.1 nightlies Tick() is ClientSession's, WorldSession's new base, and Harmony refuses a WorldSession-typed
    // __instance there (the ArgumentException of 2026-12-12); a joined server's replica is no WorldSession: no picking time there
    static void TickPostfix(object __instance)
    {
        try
        {
            if (__instance is not WorldSession session) return;
            // a load or a new game while picking is open (the old session's clock and holds must not carry over; 2026-11-22 review)
            if (!ReferenceEquals(session, s_session))
            {
                if (s_session is not null && (s_open || PickTime.Current != PickTime.Mode.None))
                {
                    PickTime.Forget();
                    s_open = false;
                    Counters.Add("picking.session_changed");
                    Log.Line("picking: a new game session while picking was open: closed, time holds released");
                }
                s_session = session;
            }
            PickTime.Tick(session.Simulation, s_open);
        }
        catch (Exception e) { Log.Line("picking tick error: " + e.GetType().Name); }
    }
#pragma warning restore IDE1006
}
