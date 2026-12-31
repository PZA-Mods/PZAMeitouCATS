// PZA's CATS for Meitou. Author: PZA. Licence: GPLv3 or later.
// Time while the player picks targets and parts (the user, 2026-11-20: "optional ... 0.10x or 0.15x, or pauses by default"). Setting
// "Time while picking" (Settings > Mods): Pause (default), 0.10x or 0.15x. Same rules as PZA's WASD & Controller Support's dial time and
// PZA's SlowMo: a game already paused stays paused; if the player changes the speed while picking, theirs stands when picking ends.
// Slow: through PZA's SlowMo's hold door when it is loaded (SlowMoApi v1, found by type name, holder "pza.cats.pick"), so SlowMo's own
// window and speed buttons stay in step; without it CATS slows Meitou's clock itself (SimulationClock.SetSpeed takes any speed >= 0).
// Pause: Meitou's own SaveSpeeds / SetSpeed(0) / RestoreSpeeds. Host thread only (WorldSession.Tick postfix).
using System.Reflection;
using Meitou.Modding;
using Meitou.Simulation.Session;

namespace PZA.Cats.Meitou;

public sealed class CatsSettings
{
    /// <summary>Time while picking (PickTime.Options).</summary>
    [Setting("Time while picking", Hint = "While you pick targets and body parts: Pause (default), or slow motion at 0.10x or 0.15x.",
        Options = ["Pause", "0.10x", "0.15x"])]
    public string PickTime { get; set; } = "Pause";

    /// <summary>How far away (metres) a melee or unarmed fighter may pick a target with Shift+N (OverlayCore.InReach). The target the fighter
    /// is already fighting may always be picked.</summary>
    [Setting("Melee pick range (m)", Hint = "How far away your fighter may pick a target for called strikes. The enemy they are already fighting can always be picked.",
        Min = OverlayCore.MinPickRange, Max = OverlayCore.MaxPickRange, Step = 1)]
    public float MeleePickRange { get; set; } = OverlayCore.DefaultPickRange;

    /// <summary>CATS's lucky strike on called heads and limbs (the user, 2026-11-21: "I don't like how CATS lucky strike overrides"). It only adds:
    /// it brings the called part to the edge before the blow, and Meitou's own Dismemberment / Decapitation rules decide; Off leaves every cut to
    /// the game and other mods.</summary>
    [Setting("Lucky strike", Hint = "On: a called head, arm or leg hit has a small extra chance (skill, weapon, armour) to come off, by the game's own Dismemberment and Decapitation rules. Off: only the game and your other mods decide.",
        Options = ["On", "Off"])]
    public string LuckyStrike { get; set; } = "On";

    /// <summary>The game's own interface clicks while picking (UiClick; the user, 2026-11-29).</summary>
    [Setting("Click sounds", Hint = "The game's own interface sounds while you pick: a click when you select a part, a tab when you queue it, a confirm on Play, an undo on Undo.",
        Options = ["On", "Off"])]
    public string ClickSounds { get; set; } = "On";

    /// <summary>Swing on command (CalledSwings): a plan's swings at its target are not lost to the initiative dice or the attack slots.</summary>
    [Setting("Swing on command", Hint = "On: while a plan has calls left, your fighter swings at the called enemy when in reach instead of waiting its turn (never into a blow already coming at it). Off: the game's own turn-taking.",
        Options = ["On", "Off"])]
    public string SwingOnCommand { get; set; } = "On";

    /// <summary>0.9.0 aim to call: the time while the aim button is held (the user, 2026-12-15: hold, 0.15x).</summary>
    [Setting("Time while aiming", Hint = "While you hold aim (PZA's WASD & Controller Support: right mouse or LT): slow motion at 0.15x (default) or 0.30x, Pause, or Off (time runs). In a joined multiplayer game time always runs.",
        Options = ["0.15x", "0.30x", "Pause", "Off"])]
    public string AimTime { get; set; } = "0.15x";

    /// <summary>How far away (metres) the aim may pick a target (a carbine or crossbow reaches far; a melee plan walks there).</summary>
    [Setting("Aim range (m)", Hint = "How far away a target under your crosshair can be picked while aiming.", Min = 10, Max = 150, Step = 5)]
    public float AimRange { get; set; } = 60;

    /// <summary>The mouse wheel steps the lit body part while aiming.</summary>
    [Setting("Wheel picks parts while aiming", Hint = "On: while you hold aim, the mouse wheel steps the lit body part (head, chest, stomach, arms, legs) without moving your aim.",
        Options = ["On", "Off"])]
    public string WheelPicks { get; set; } = "On";

    /// <summary>Overlay visual theme: NarkOS Blue (default, old-world blue console), NarkOS Amber, NarkOS Green, or classic Kenshi.</summary>
    [Setting("Overlay theme", Hint = "Visual style of the CATS targeting plaques and card: NarkOS Blue (default, old-world blue console), NarkOS Amber, NarkOS Green, or classic Kenshi.",
        Options = ["NarkOS Blue", "NarkOS Amber", "NarkOS Green", "Kenshi"])]
    public string Theme { get; set; } = "NarkOS Blue";

    /// <summary>In-combat Focus refill speed: Slow (0.35x), Standard (0.60x, default), or Fast (1.00x).</summary>
    [Setting("Focus refill", Hint = "How fast Focus refills while fighting: Slow (0.35x), Standard (0.60x, default), or Fast (1.00x).",
        Options = ["Slow", "Standard", "Fast"])]
    public string FocusRefill { get; set; } = "Standard";

    /// <summary>How CATS interacts with Manual Combat: Take over (default: CATS executes queued strikes then hands control back) or Assist swings (you swing manually and CATS applies your called body parts).</summary>
    [Setting("Manual Combat", Hint = "When Manual Combat is active: Take over (default) lets CATS temporarily take control to execute your queued strikes and then hands control right back; Assist swings keeps manual control and applies your called body parts to your own swings.",
        Options = ["Take over", "Assist swings"])]
    public string ManualCombatMode { get; set; } = "Take over";
}

public static class PickTimeCore
{
    public static readonly string[] Options = ["Pause", "0.10x", "0.15x"];

    /// <summary>The speed a setting asks for: 0 = pause (also for anything unknown: the default), 0.10 or 0.15.</summary>
    public static double SpeedOf(string? setting) => setting?.Trim() switch
    {
        "0.10x" => 0.10,
        "0.15x" => 0.15,
        "0.30x" => 0.30,
        _ => 0,
    };

    /// <summary>At the end of picking: put back the saved speeds only when the clock still runs at what picking set (a pause stays ours
    /// only while the clock is still paused); a speed the player chose meanwhile stands.</summary>
    public static bool Restore(double setSpeed, double clockSpeed, bool clockPaused) =>
        setSpeed <= 0 ? clockSpeed <= 0 || clockPaused : !clockPaused && Math.Abs(clockSpeed - setSpeed) < 1e-6;
}

public static class PickTime
{
    public const string Holder = "pza.cats.pick";
    public static readonly CatsSettings Settings = new();

    public enum Mode { None, SlowMo, Slowed, Paused, AlreadyPaused }

    static Mode s_mode;
    static double s_set;
    static bool s_saved;
    static SimulationClock.SpeedState s_state = default!;
    static SimulationClock? s_clock;

    public static Mode Current => s_mode;

    /// <summary>0.9.0: picking is the aim mode (Time while aiming), not the click overlay (Time while picking).</summary>
    public static volatile bool Aiming;

    /// <summary>Each control tick (host thread): picking open or not.</summary>
    public static void Tick(SimulationClock clock, bool picking)
    {
        try
        {
            string setting = Aiming ? Settings.AimTime : Settings.PickTime;
            if (picking && s_mode == Mode.None && setting != "Off") Begin(clock, setting);
            else if (!picking && s_mode != Mode.None) End();
        }
        catch (Exception e)
        {
            Log.Line("picking time error (time left alone): " + e.GetType().Name + ": " + e.Message);
            s_mode = Mode.None;
            s_saved = false;
        }
    }

    /// <summary>Picking began (public for the offline check, which drives Meitou's real SimulationClock).</summary>
    public static void Begin(SimulationClock clock, string setting)
    {
        s_clock = clock;
        s_saved = false;
        s_set = PickTimeCore.SpeedOf(setting);
        if (clock.IsPaused || clock.Speed <= 0)
        {
            s_mode = Mode.AlreadyPaused;   // a paused game stays paused
            Counters.Add("pick_time.already_paused");
            return;
        }
        if (s_set > 0 && SlowMo.Hold(Holder, s_set))
        {
            s_mode = Mode.SlowMo;
            Counters.Add("pick_time.slowmo");
            Log.Line($"picking: time {s_set:0.00}x through PZA's SlowMo");
            return;
        }
        s_state = clock.SaveSpeeds();
        s_saved = true;
        clock.SetSpeed(s_set);
        s_mode = s_set > 0 ? Mode.Slowed : Mode.Paused;
        Counters.Add(s_set > 0 ? "pick_time.slowed" : "pick_time.paused");
        Log.Line(s_set > 0 ? $"picking: time {s_set:0.00}x" : "picking: paused");
    }

    /// <summary>The session went away while picking was open: release PZA's SlowMo's hold (it is global), never touch the old session's
    /// clock (a new session has its own), and start clean.</summary>
    public static void Forget()
    {
        if (s_mode == Mode.SlowMo) SlowMo.Release(Holder);
        s_mode = Mode.None;
        s_saved = false;
        s_clock = null;
        Counters.Add("pick_time.forgotten");
    }

    /// <summary>Picking ended.</summary>
    public static void End()
    {
        switch (s_mode)
        {
            case Mode.SlowMo:
                SlowMo.Release(Holder);
                break;
            case Mode.Slowed or Mode.Paused when s_saved && s_clock is { } clock:
                if (PickTimeCore.Restore(s_set, clock.Speed, clock.IsPaused)) { clock.RestoreSpeeds(s_state); Counters.Add("pick_time.restored"); }
                else Counters.Add("pick_time.changed_outside");   // the player set a speed meanwhile: theirs stands
                break;
        }
        Log.Line("picking ended: time back");
        s_mode = Mode.None;
        s_saved = false;
        s_clock = null;
    }

    /// <summary>PZA's SlowMo for Meitou's hold door, by type name (neither mod references the other).</summary>
    public static class SlowMo
    {
        public const string TypeName = "PZA.SlowMotion.Meitou.SlowMoApi";
        static MethodInfo? s_hold, s_release;
        static long s_lookedAt = -1;

        /// <summary>For the offline check: a stand-in door (null: look it up).</summary>
        public static Type? Override;

        static bool Find()
        {
            if (s_hold is not null && s_release is not null) return true;
            long now = Environment.TickCount64;
            if (Override is null && s_lookedAt >= 0 && now - s_lookedAt < 10000) return false;
            s_lookedAt = now;
            var t = Override ?? AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(TypeName, false)).FirstOrDefault(x => x is not null);
            if (t is null) return false;
            if (t.GetField("Version", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) is not int v || v < 1) return false;
            s_hold = t.GetMethod("Hold", BindingFlags.Public | BindingFlags.Static, [typeof(string), typeof(double)]);
            s_release = t.GetMethod("Release", BindingFlags.Public | BindingFlags.Static, [typeof(string)]);
            if (s_hold is null || s_release is null) { s_hold = s_release = null; return false; }
            return true;
        }

        public static void Reset() { s_hold = s_release = null; s_lookedAt = -1; }

        public static bool Hold(string holder, double speed)
        {
            if (!Find()) return false;
            try { return s_hold!.Invoke(null, [holder, speed]) is true; }
            catch (Exception) { return false; }
        }

        public static void Release(string holder)
        {
            if (!Find()) return;
            try { s_release!.Invoke(null, [holder]); }
            catch (Exception) { }
        }
    }
}
