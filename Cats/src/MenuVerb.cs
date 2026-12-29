// PZA's CATS for Meitou. Author: PZA. Licence: GPLv3 or later.
// "Called Strike" in the game's own right-click menu (the pad's hold-RT menu is the same menu), the user, 2026-11-21: "if you're targeting
// someone that can be attacked, that CATS is an option". A postfix on Meitou's ContextMenuWindow.Verbs(CharacterSnapshot) adds the line right
// after "Attack Target" (a hostile character only: CATS sends Meitou's own AttackOrder, never an unprovoked assault) when one of the player's
// fighters is selected and the target is within the melee pick range (or already being fought): the same rule as Shift+N. Choosing it opens
// picking on that character. Found by name; a game without the method gets no line (one log line), everything else works.
using System.Reflection;
using HarmonyLib;
using Meitou.Game.Host;
using Meitou.Simulation;

namespace PZA.Cats.Meitou;

public static class MenuVerb
{
    public const string Caption = "Called Strike";
    public const string After = "Attack Target";
    public const string AfterUnprovoked = "Attack Unprovoked";

    static PropertyInfo? s_id;

    public static bool Install(Harmony harmony)
    {
        var t = typeof(WorldSession).Assembly.GetType("Meitou.Game.Ui.ContextMenuWindow");
        var snap = typeof(World).Assembly.GetType("Meitou.Simulation.CharacterSnapshot");
        var m = t is null || snap is null ? null : AccessTools.Method(t, "Verbs", [snap]);
        s_id = snap?.GetProperty("Id");
        if (m is null || s_id is null || m.ReturnType != typeof(List<(string, Action)>))
        {
            Log.Line("menu: the game's ContextMenuWindow.Verbs(CharacterSnapshot) not found: no Called Strike line (Shift+N works)");
            return false;
        }
        harmony.Patch(m, postfix: new HarmonyMethod(typeof(MenuVerb), nameof(VerbsPostfix)));
        Log.Line("menu: Called Strike after Attack Target / Attack Unprovoked on a character in reach");
        return true;
    }

    /// <summary>Where the line goes: right after <see cref="After"/> or <see cref="AfterUnprovoked"/>; -1 when neither is present or the list already has ours (pure).</summary>
    public static int InsertAt(IReadOnlyList<string> captions)
    {
        int at = -1;
        for (int i = 0; i < captions.Count; i++)
        {
            if (captions[i] == Caption) return -1;
            if ((captions[i] == After || captions[i] == AfterUnprovoked) && at < 0) at = i + 1;
        }
        return at;
    }

#pragma warning disable IDE1006
    static void VerbsPostfix(object target, List<(string, Action)> __result)
    {
        try
        {
            if (__result is null || s_id?.GetValue(target) is not CharacterId id) return;
            int at = InsertAt(__result.Select(v => v.Item1).ToList());
            if (at < 0 || !Overlay.CanPick(id)) return;
            __result.Insert(at, (Caption, () => Overlay.RequestOpenOn(id)));
            Counters.Add("menu.shown");
        }
        catch (Exception e) { Counters.Add("error.menu"); Log.Line("menu error: " + e.GetType().Name); }
    }
#pragma warning restore IDE1006
}
