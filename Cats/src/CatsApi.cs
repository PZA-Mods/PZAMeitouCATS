// PZA's CATS for Meitou. Author: PZA. Licence: GPLv3 or later.
// The door for other mods (first caller: PZA's WASD & Controller Support, 2026-11-20: "ok but what about with WASD Controller?"). Found by
// type name "PZA.Cats.Meitou.CatsApi" through reflection, so neither mod needs the other. Contract version 1:
//   Version         1
//   Available       the overlay is installed on this Meitou (false: nothing below does anything)
//   Picking         the overlay is open now (the caller frees its cursor: the plaques are clicked with the pointer)
//   Toggle(caller)  as Shift+N: opens picking on the character nearest the pointer, or plays the plan / closes when open
//   Close(caller)   closes picking without playing (the pad's B)
// Version 2 (2026-11-21, the user: "need joypad to be able to select the body parts too"):
//   Pad(caller, input)  while picking: "up" / "down" / "left" / "right" move the selection to the nearest plaque that way on screen, "a"
//                       queues the selected part (nothing selected: selects the plaque nearest the crosshair), "x" undoes, "y" next target
//   Focused             the plaque the pad is on ("Head", "Chest"... or "" when none): the selected plaque, drawn amber
//   Nav(caller, dx, dy) the focus one plaque that way on screen (dx / dy -1, 0, +1); nothing focused: the plaque nearest the crosshair
//   Press(caller)       queues the focused plaque (nothing focused: focuses the one nearest the crosshair)
//   Undo(caller), NextTarget(caller)   the panel's Undo / Next buttons
//   (the named methods are WASD's proposal, 2026-11-21; Pad(caller, input) does the same with words). True when picking is open.
// Version 3 (0.9.0, aim to call; docs/redesign-aim-to-call-2026-12-15.md; the user, 2026-12-15: "Yes, build it"):
//   Aim(caller, on)          the aim held (true) or let go (false: a queued melee plan plays, the world's aim clears); hold, not toggle
//   AimPoint(caller, x, y)   the crosshair in screen pixels while aiming (none: the pointer)
//   StepPart(caller, dir)    the lit part one step (-1 towards the head, +1 towards the feet), without moving the aim
//   NextTarget(caller)       while aiming: the next target in range (as before: the click overlay's Next)
//   Commit(caller)           while aiming: a swing queued at the lit part (melee; rounds need nothing: the world sees them)
//   SetSticky(caller, part)  every attack and round of the selected fighter called on that part while Focus lasts ("" clears); the Attacks page
//   Aiming, LitPart, Sticky  read-only state for the caller's prompts
//   Close(caller)            also lets go of the aim without playing (the pad's B)
// Any thread: Toggle and Close are queued and run on the host thread at the next frame. Each logs the caller once per call.
namespace PZA.Cats.Meitou;

public static class CatsApi
{
    public const int Version = 3;

    public static bool Available => Overlay.Available;

    public static bool Picking => Overlay.Available && Overlay.IsOpen;

    public static bool Toggle(string caller)
    {
        if (!Overlay.Available) return false;
        Counters.Add("api.toggle");
        Log.Line($"api: toggle from {Clean(caller)}");
        Overlay.RequestHotKey();
        return true;
    }

    public static bool Close(string caller)
    {
        if (!Overlay.Available) return false;
        Counters.Add("api.close");
        Log.Line($"api: close from {Clean(caller)}");
        Overlay.RequestClose();
        return true;
    }

    static string Clean(string? s) => string.IsNullOrWhiteSpace(s) ? "?" : s.Length > 40 ? s[..40] : s;

    public static bool Pad(string caller, string input)
    {
        if (!Overlay.Available || input is null) return false;
        bool took = Overlay.PadInput(input);
        if (took) Counters.Add("api.pad." + input);
        return took;
    }

    public static string Focused => Overlay.Available ? Overlay.Focused : "";

    public static bool Nav(string caller, int dx, int dy) => Overlay.Available && Overlay.Nav(dx, dy) && Count("api.nav");

    public static bool Press(string caller) => Overlay.Available && Overlay.Press() && Count("api.press");

    public static bool Undo(string caller) => Overlay.Available && Overlay.PadUndo() && Count("api.undo");

    public static bool NextTarget(string caller) => Overlay.Available && (Overlay.Aiming ? Overlay.RequestAimNext() : Overlay.PadNext()) && Count("api.next_target");

    // ---- version 3: aim to call

    public static bool Aim(string caller, bool on)
    {
        if (!Overlay.Available) return false;
        Counters.Add(on ? "api.aim_on" : "api.aim_off");
        return Overlay.RequestAim(on);
    }

    public static bool AimPoint(string caller, float x, float y)
    {
        if (!Overlay.Available) return false;
        Overlay.RequestAimPoint(x, y);
        return true;
    }

    public static bool StepPart(string caller, int dir) => Overlay.Available && Overlay.RequestStep(dir) && Count("api.step_part");

    public static bool Commit(string caller) => Overlay.Available && Overlay.RequestCommit() && Count("api.commit");

    public static bool SetSticky(string caller, string part)
    {
        if (!Overlay.Available) return false;
        Log.Line($"api: sticky call {(string.IsNullOrEmpty(part) ? "cleared" : part)} from {Clean(caller)}");
        return Overlay.RequestSticky(part ?? "") && Count("api.sticky");
    }

    public static bool Aiming => Overlay.Available && Overlay.Aiming;

    public static string LitPart => Overlay.Available ? Overlay.LitPart : "";

    public static string Sticky => Overlay.Available ? Overlay.StickyPart : "";

    static bool Count(string rule) { Counters.Add(rule); return true; }
}
