// PZA's CATS for Meitou. Author: PZA. Licence: GPLv3 or later.
// "Called Strike" in the game's right-click context menu (and pad hold-RT menu).
// On Meitou builds with ContextMenu.Beside, collapses the attack verbs (Attack Target, Attack All, Attack Unprovoked) + Called Strike
// under a single "< Attack" row; hovering "< Attack" opens a native Kenshi side-panel (Beside) with all attack options, while releasing
// directly on "< Attack" executes the primary attack. Falls back to inserting "Called Strike" directly on older Meitou builds.
using System.Numerics;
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
    public const string AttackAll = "Attack All";
    public const string GroupCaption = "< Attack";
    public const string FlyoutTitle = "Attack";

    static PropertyInfo? s_id;
    static FieldInfo? s_openMenu;
    static Type? s_menuType;
    static ConstructorInfo? s_menuCtor;
    static PropertyInfo? s_menuAt, s_menuVerbs, s_menuBeside;
    static bool s_flyoutReady;

    // Pending flyout verbs from the latest Verbs() call (host thread only).
    static List<(string Caption, Action Give)>? s_flyoutVerbs;
    static object? s_ourBeside;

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

        // Optional flyout submenu via ContextMenuWindow.AddContextMenu + ContextMenu.Beside.
        s_flyoutReady = false;
        if (t is not null)
        {
            var addCtx = AccessTools.Method(t, "AddContextMenu");
            s_openMenu = AccessTools.Field(t, "OpenMenu");
            s_menuType = t.GetNestedType("ContextMenu", BindingFlags.NonPublic | BindingFlags.Public);
            s_menuCtor = s_menuType?.GetConstructor([typeof(string), typeof(Vector2), typeof(IReadOnlyList<(string, Action)>)]);
            s_menuAt = s_menuType?.GetProperty("At");
            s_menuVerbs = s_menuType?.GetProperty("Verbs");
            s_menuBeside = s_menuType?.GetProperty("Beside");
            if (addCtx is not null && s_openMenu is not null && s_menuCtor is not null
                && s_menuAt is not null && s_menuVerbs is not null && s_menuBeside is not null)
            {
                harmony.Patch(addCtx, prefix: new HarmonyMethod(typeof(MenuVerb), nameof(AddContextMenuPrefix)));
                s_flyoutReady = true;
            }
        }

        Log.Line(s_flyoutReady
            ? "menu: '< Attack' flyout submenu (Attack Target / All / Unprovoked + Called Strike)"
            : "menu: Called Strike after Attack Target / Attack Unprovoked on a character in reach");
        return true;
    }

    /// <summary>Where the line goes in flat fallback mode: right after <see cref="After"/> or <see cref="AfterUnprovoked"/>; -1 when neither is present or the list already has ours (pure).</summary>
    public static int InsertAt(IReadOnlyList<string> captions)
    {
        int at = -1;
        for (int i = 0; i < captions.Count; i++)
        {
            if (captions[i] == Caption || captions[i] == GroupCaption) return -1;
            if ((captions[i] == After || captions[i] == AfterUnprovoked) && at < 0) at = i + 1;
        }
        return at;
    }

    static bool IsAttackVerb(string caption) =>
        caption == After || caption == AttackAll || caption == AfterUnprovoked;

#pragma warning disable IDE1006
    static void VerbsPostfix(object target, List<(string, Action)> __result)
    {
        try
        {
            s_flyoutVerbs = null;
            if (__result is null || s_id?.GetValue(target) is not CharacterId id) return;
            int at = InsertAt(__result.Select(v => v.Item1).ToList());
            if (at < 0 || !Overlay.CanPick(id)) return;

            if (!s_flyoutReady)
            {
                __result.Insert(at, (Caption, () => Overlay.RequestOpenOn(id)));
                Counters.Add("menu.shown");
                return;
            }

            // Collect attack verbs in order and replace them with a single "< Attack" flyout trigger.
            var sub = new List<(string Caption, Action Give)>();
            Action? primary = null;
            int firstAt = -1;
            for (int i = 0; i < __result.Count; i++)
            {
                if (!IsAttackVerb(__result[i].Item1)) continue;
                if (firstAt < 0) firstAt = i;
                sub.Add(__result[i]);
                if (primary is null && (__result[i].Item1 == After || __result[i].Item1 == AfterUnprovoked))
                    primary = __result[i].Item2;
            }
            if (firstAt < 0 || sub.Count == 0) return;
            primary ??= sub[0].Give;
            sub.Add((Caption, () => Overlay.RequestOpenOn(id)));

            // Remove original attack rows and insert "< Attack" at the first attack slot.
            for (int i = __result.Count - 1; i >= 0; i--)
                if (IsAttackVerb(__result[i].Item1)) __result.RemoveAt(i);
            __result.Insert(firstAt, (GroupCaption, primary));

            s_flyoutVerbs = sub;
            Counters.Add("menu.flyout");
        }
        catch (Exception e) { Counters.Add("error.menu"); Log.Line("menu error: " + e.GetType().Name); }
    }

    static void AddContextMenuPrefix(object __instance)
    {
        try
        {
            if (s_flyoutVerbs is not { Count: > 0 } sub || s_openMenu is null || s_menuAt is null || s_menuVerbs is null || s_menuBeside is null) return;
            var menu = s_openMenu.GetValue(__instance);
            if (menu is null) { s_ourBeside = null; return; }
            if (s_menuVerbs.GetValue(menu) is not IReadOnlyList<(string Caption, Action Give)> verbs) return;

            int groupIdx = -1;
            for (int i = 0; i < verbs.Count; i++)
                if (verbs[i].Caption == GroupCaption) { groupIdx = i; break; }
            if (groupIdx < 0) return;

            // Never clobber a native Beside menu (e.g. a caged prisoner's menu).
            var existingBeside = s_menuBeside.GetValue(menu);
            if (existingBeside is not null && !ReferenceEquals(existingBeside, s_ourBeside)) return;

            var at = (Vector2)s_menuAt.GetValue(menu)!;
            int sw = Overlay.ScreenWidth, sh = Overlay.ScreenHeight;
            float w = MathF.Max(200, sw * 0.125f);
            float x = Math.Clamp(at.X + 12, 0, Math.Max(0, sw - w));
            float full = MathF.Max(64, sh * 0.0685185f);
            float titleH = full * 0.472973f, optionH = full - titleH;
            float mainH = titleH + optionH * verbs.Count + 6;
            float mainY = Math.Clamp(at.Y, 0, Math.Max(0, sh - mainH));
            float rowY = mainY + titleH + groupIdx * optionH;

            var mouse = Overlay.MousePosition;
            bool overTrigger = mouse.X >= x && mouse.X <= x + w && mouse.Y >= rowY && mouse.Y <= rowY + optionH;
            bool overOtherRow = mouse.X >= x && mouse.X <= x + w && mouse.Y >= mainY && mouse.Y <= mainY + mainH && !overTrigger;

            float subH = titleH + optionH * sub.Count + 6;
            float subAtY = Math.Clamp(rowY - titleH, 0, Math.Max(0, sh - subH));
            bool overFlyout = existingBeside is not null && mouse.X >= x - w - 4 && mouse.X <= x + 4 && mouse.Y >= subAtY && mouse.Y <= subAtY + subH;

            bool wantOpen = overTrigger || (existingBeside is not null && (overFlyout || !overOtherRow));
            if (wantOpen && existingBeside is null)
            {
                var beside = s_menuCtor!.Invoke([FlyoutTitle, new Vector2(at.X, subAtY), (IReadOnlyList<(string, Action)>)sub]);
                s_ourBeside = beside;
                s_menuBeside.SetValue(menu, beside);
            }
            else if (!wantOpen && existingBeside is not null)
            {
                s_ourBeside = null;
                s_menuBeside.SetValue(menu, null);
            }
        }
        catch (Exception e) { Counters.Add("error.menu_flyout"); Log.Line("menu flyout error: " + e.GetType().Name); }
    }
#pragma warning restore IDE1006
}
