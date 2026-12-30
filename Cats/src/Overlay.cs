// PZA's CATS for Meitou. Author: PZA. Licence: GPLv3 or later.
// The in-world targeting overlay (the user, 2026-11-20: "build the in-world overlay"). CATS's own look, not another game's.
//   Shift+N      with one of your fighters selected: opens picking on the character nearest the pointer (else the one your fighter is
//                fighting, else the nearest other character close by); time follows "Time while picking" (PickTime). Shift+N again plays the
//                plan (or closes when nothing is picked). Ignored while a text box has the keyboard.
//   Labels       one per body part, pinned beside the part (OverlayCore.Anchor: body proportions, a first proof), each with its chance on
//                a landed blow. Click a part to select it, click it again to queue it.
//   Panel        the target's name and health, "lands at least X%", Focus and what the plan costs, the luck line, the queue; buttons
//                Play, Undo, Next target, Close, and "?" (the help page).
//   Play         hands the plan to the world (CatsSystem, next tick): CalledShots.Plan + Meitou's own AttackOrder; picking closes, time back.
// Host thread only (PlayerInterface.Steer prefix, InputBindings.Resolve postfix, the UI extension's frame). It reads the world, never writes it.
using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection;
using HarmonyLib;
using Meitou.Data.Ui;
using Meitou.Game.Host;
using Meitou.Game.Host.Input;
using Meitou.Game.Ui;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Combat;

namespace PZA.Cats.Meitou;

public static partial class Overlay
{
    public const Key Letter = Key.N;


    /// <summary>One frame's picture of the overlay (built in the Steer prefix, drawn by the UI extension).</summary>
    public sealed class Model
    {
        public string Name = "", Faction = "", Lands = "", Detail = "";
        public bool Down, Short;
        /// <summary>Health 0..1 (the mean of the parts), Focus now, its most, and what the plan costs.</summary>
        public float Health, Focus, FocusMax, Cost;
        public string[] Calls = [];
        public (string Part, string Name, int Percent, OverlayCore.Box Box, Vector2 Anchor, bool Selected, int Queued)[] Labels = [];
        public bool Help;
        /// <summary>0.9.0 aim mode: the lit part, where it is on screen, the ribbon (part, short name, percent, cost), the prompt, the sticky call.</summary>
        public bool Aim;
        public string Lit = "", Prompt = "", Sticky = "";
        public Vector2? LitAt;
        public (string Part, string Name, int Percent, float Cost)[] Ribbon = [];
    }

    public static volatile Model? Shown;
    public static bool Available { get; private set; }

    static object? s_player;
    static World? s_openWorld;
    static object? s_openSession;
    static CharacterId s_attacker = CharacterId.None, s_target = CharacterId.None;
    static readonly OverlayCore.Plan PickPlan = new();
    static Vector2 s_mouse;
    static bool s_help;
    static readonly ConcurrentQueue<Action> Clicks = new();
    // the odds, read again only every few frames (they change slowly while paused)
    static SwingOddsCache s_odds = new();

    sealed class SwingOddsCache
    {
        public long Tick = long.MinValue; public int Frames;
        public CharacterId Attacker, Target;
        public readonly Dictionary<string, CalledShots.SwingOdds> ByPart = [];
    }

    // ---- the game's members (looked up once; a miss = no overlay, one line)
    static Type? s_pi;
    static MethodInfo? s_steer, s_resolve, s_selected, s_notice;
    static FieldInfo? s_vp, s_w, s_h, s_session;
    /// <summary>PlayerInterface.Session as a property (a ClientSession, WorldSession's base) since Meitou 0.27.1-nightly.20261212.2.</summary>
    static PropertyInfo? s_sessionProp;
    static PropertyInfo? s_editing;

    public static bool Install(ModContext context, Harmony harmony)
    {
        var missing = Resolve();
        if (missing.Count > 0) { Log.Line("overlay unavailable: the game lacks " + string.Join(", ", missing)); return false; }
        var done = new List<MethodBase>();
        try { Patch(context, harmony, done); }
        catch (Exception e)
        {
            foreach (var m in done) harmony.Unpatch(m, HarmonyPatchType.All, harmony.Id);
            Log.Line("overlay unavailable: " + e.GetType().Name + ": " + e.Message);
            return false;
        }
        Available = true;
        CatsKeys.Install(context, () => { if (s_player is null || s_editing?.GetValue(s_player) is not true) RequestHotKey(); });
        Log.Line($"overlay: {CatsKeys.KeyLabel()} with one of your fighters selected (labels on the target's parts; press again to play)");
        return true;
    }

    /// <summary>Looks up the game's members; returns what is missing (empty = all there). Public for the offline check.</summary>
    public static List<string> Resolve()
    {
        var missing = new List<string>();
        var game = typeof(WorldSession).Assembly;
        s_pi = game.GetType("Meitou.Game.PlayerInterface");
        if (s_pi is null) missing.Add("type PlayerInterface");
        else
        {
            s_steer = AccessTools.Method(s_pi, "Steer", [typeof(bool)]);
            s_vp = AccessTools.Field(s_pi, "ViewProjection");
            s_w = AccessTools.Field(s_pi, "Width");
            s_h = AccessTools.Field(s_pi, "Height");
            s_session = AccessTools.Field(s_pi, "Session");
            s_sessionProp = s_session is null ? AccessTools.Property(s_pi, "Session") : null;
            s_editing = AccessTools.Property(s_pi, "UiEditing");
            s_selected = AccessTools.Method(s_pi, "SelectedIds", Type.EmptyTypes);
            s_notice = AccessTools.Method(s_pi, "Notice", [typeof(string), typeof(bool), typeof(string)]);
            if (s_steer is null) missing.Add("PlayerInterface.Steer(bool)");
            if (s_vp?.FieldType != typeof(Matrix4x4)) missing.Add("PlayerInterface.ViewProjection");
            if (s_w?.FieldType != typeof(int) || s_h?.FieldType != typeof(int)) missing.Add("PlayerInterface.Width / Height");
            // a WorldSession field to 0.27.1-nightly.20261211.2, a ClientSession property after (read `as WorldSession`: null on a replica)
            var sessionType = s_session?.FieldType ?? (s_sessionProp?.GetMethod is not null ? s_sessionProp.PropertyType : null);
            if (sessionType is null || !sessionType.IsAssignableFrom(typeof(WorldSession))) missing.Add("PlayerInterface.Session");
            if (s_selected is null || !typeof(IReadOnlyList<CharacterId>).IsAssignableFrom(s_selected.ReturnType)) missing.Add("PlayerInterface.SelectedIds()");
        }
        s_resolve = AccessTools.Method(typeof(InputBindings), "Resolve", [typeof(TickInput)]);
        if (s_resolve is null) missing.Add("InputBindings.Resolve(TickInput)");
        return missing;
    }

    static void Patch(ModContext context, Harmony harmony, List<MethodBase> done)
    {
        harmony.Patch(s_steer, prefix: new HarmonyMethod(typeof(Overlay), nameof(SteerPrefix)));
        done.Add(s_steer!);
        harmony.Patch(s_resolve, postfix: new HarmonyMethod(typeof(Overlay), nameof(ResolvePostfix)));
        done.Add(s_resolve!);
        context.AddUi(new OverlayUi());
    }

    /// <summary>A called blow's result on screen (the user, 2026-11-21: "I have no idea if I actually targeted the parts I wanted"): any thread,
    /// shown at the next frame. At most 4 queued at once (a fast chain shows its latest results).</summary>
    public static void Report(string text)
    {
        if (!Available || s_reports >= 4) return;
        Interlocked.Increment(ref s_reports);
        Counters.Add("report.shown");
        Clicks.Enqueue(() => { Interlocked.Decrement(ref s_reports); Notice(text); });
    }

    static int s_reports;

    static void Notice(string text)
    {
        Log.Line("notice: " + text);
        try { if (s_player is not null) s_notice?.Invoke(s_player, ["PZA's CATS: " + text, false, null]); } catch (Exception) { }
    }

#pragma warning disable IDE1006
    static System.Reflection.PropertyInfo? s_wheel;

    static void ResolvePostfix(TickInput input)
    {
        try
        {
            s_mouse = input.MousePosition;
            if (s_player is not null && s_editing?.GetValue(s_player) is true) return;   // typing: our key stands down
            if (!CatsKeys.Registered)
            {
                bool shift = input.IsDown(Key.LeftShift) || input.IsDown(Key.RightShift);
                bool ctrlAlt = input.IsDown(Key.LeftControl) || input.IsDown(Key.RightControl) || input.IsDown(Key.LeftAlt) || input.IsDown(Key.RightAlt);
                if (shift && !ctrlAlt && input.WasPressed(Letter)) Clicks.Enqueue(HotKey);
            }
            if (s_aiming && input.Wheel != 0 && PickTime.Settings.WheelPicks != "Off")
            {   // the wheel steps the lit part; zeroed here so the camera's zoom (ActionState.Wheel reads TickInput.Wheel) never sees the notch
                AimWheel(input.Wheel);
                try { (s_wheel ??= typeof(TickInput).GetProperty("Wheel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))?.SetValue(input, 0f); }
                catch (Exception) { Counters.Add("error.wheel_zero"); }
            }
        }
        catch (Exception e) { Counters.Add("error.overlay_input"); Log.Line("overlay input error: " + e.GetType().Name); }
    }

    static void SteerPrefix(object __instance)
    {
        try
        {
            s_player = __instance;
            CheckJoined();
            // opened in another world (a load or a new game since): its character ids mean nothing here, close quietly
            if ((IsOpen || s_aiming) && (!ReferenceEquals(WorldOf(), s_openWorld) || !ReferenceEquals(RawSession(), s_openSession))) { Counters.Add("overlay.world_changed"); Close(); }
            s_frame = RemoteMode && RawSession() is { } rs ? CatsNet.Remote?.Read(rs) : null;
            while (Clicks.TryDequeue(out var a)) a();
            if (s_aiming) AimFrame();
            else if (RemoteMode && IsOpen) RepeatPick();
            Shown = Build();
        }
        catch (Exception e) { Counters.Add("error.overlay_frame"); Log.Line("overlay frame error (overlay closed): " + e.GetType().Name + ": " + e.Message); Close(); }
    }
#pragma warning restore IDE1006

    // ---- 0.7.7: a joined multiplayer game (the host's too): PlayerInterface.Session is no WorldSession, so there is no world to pick in

    /// <summary>The player's session is a non-WorldSession (a joined game's replica): called shots are off there.</summary>
    internal static bool Joined { get; private set; }

    /// <summary>Once a frame: notes a join (one log line and one message per joined game) and its end. A failure to read = not joined.</summary>
    static void CheckJoined()
    {
        object? raw = RawSession();
        bool joined = raw is not null && raw is not WorldSession;
        if (joined == Joined) return;
        Joined = joined;
        if (!joined) { Counters.Add("mp.left"); return; }
        Counters.Add("mp.joined");
        if (CatsNet.Remote is not null)
        {   // 0.8.0: this Meitou sends mods' commands (API 9): plans go to the server, its odds come back in the snapshot
            Log.Line("multiplayer: called shots go to the server (plans as commands, odds from the server's snapshot); time keeps running while you pick.");
            Notice(MpOnNote);
            return;
        }
        Log.Line("multiplayer: called shots are not available in a joined game on this Meitou (it cannot send a mod's commands before 0.27.1); it stays off until you play single player.");
        Notice(MpNote);
    }

    /// <summary>The player's session, read raw (a field before 0.27.1-nightly.20261212.2, a property after); never throws, null on a failure.</summary>
    static object? RawSession()
    {
        try { return s_player is null ? null : s_session?.GetValue(s_player) ?? s_sessionProp?.GetValue(s_player); }
        catch (Exception) { return null; }
    }

    /// <summary>A joined game on a Meitou whose mods can send commands (the net shim registered): picking runs on the snapshot.</summary>
    internal static bool RemoteMode => Joined && CatsNet.Remote is not null;

    /// <summary>0.8.0: the note when called shots do work in a joined game.</summary>
    public const string MpOnNote = "Multiplayer: called shots go to the server. Time keeps running while you pick.";

    /// <summary>0.7.7: the note on Meitou's message line (a join, then Shift+N or Called Strike while joined).</summary>
    public const string MpNote = "Not available in multiplayer on this Meitou (joined game; needs Meitou 0.27.1 or newer).";

    static World? WorldOf() => s_player is not null && (s_session?.GetValue(s_player) ?? s_sessionProp?.GetValue(s_player)) is WorldSession ws ? ws.World : null;

    internal static bool IsOpen => !s_aiming && Picking.Open && !s_target.IsNone && !s_attacker.IsNone;   // the click overlay (0.9.0: not the aim mode)

    /// <summary>For CatsApi: Shift+N's own action and Close, run on the host thread at the next frame.</summary>
    /// <summary>Console sound audition (`cats sound &lt;name&gt;`).</summary>
    internal static bool RequestPlaySound(string name)
    {
        if (!Available || string.IsNullOrWhiteSpace(name)) return false;
        Clicks.Enqueue(() => UiClick.Sound(s_player, name.Trim(), force: true));
        return true;
    }

    internal static void RequestHotKey() => Clicks.Enqueue(HotKey);
    internal static void RequestClose() => Clicks.Enqueue(() => { if (!IsOpen && !s_aiming) return; UiClick.Sound(s_player, UiClick.Close); Close(); });

    static void HotKey()
    {
        if (s_aiming) { AimNext(); return; }   // 0.9.0: while aiming, Shift+N is the next target
        if (IsOpen) { if (PickPlan.ToPlay().Count > 0) Play(); else Close(); return; }
        Begin();
    }

    // ---- open, play, close (host thread)

    static void Begin()
    {
        if (Joined && !RemoteMode) { Counters.Add("mp.refused"); Notice(MpNote); return; }
        if (RemoteMode) { RemoteBegin(CharacterId.None); return; }
        if (WorldOf() is not { } world) return;
        var attacker = Attacker(world);
        if (attacker.IsNone) { Notice("select one of your fighters first"); return; }
        var cands = Candidates(world, attacker, out float outside);
        if (cands.Count == 0)
        {
            Counters.Add("overlay.too_far");
            Log.Line($"overlay: nobody within {OverlayCore.PickRangeUnits(PickTime.Settings.MeleePickRange) / 10:0} m (nearest {(float.IsFinite(outside) ? $"{outside / 10:0.0} m" : "none")})");
            Notice(float.IsFinite(outside) && outside < 600 ? "too far for a called strike: get closer" : "nobody close enough to pick");
            return;
        }
        int at = OverlayCore.Nearest(s_mouse, cands.Select(c => Project(ChestOf(world, c))).ToList(), 140 * Scale());
        CharacterId target;
        if (at >= 0) target = cands[at];
        else if (Fighting(world, attacker) is { } f && cands.Contains(f)) target = f;
        else target = cands[0];
        Open(world, attacker, target, cands.Count);
    }

    /// <summary>The fighter who strikes: the first selected player fighter not incapacitated (None: none).</summary>
    static CharacterId Attacker(World world)
    {
        var table = world.Characters;
        if (s_selected?.Invoke(s_player, null) is IReadOnlyList<CharacterId> sel)
            foreach (var id in sel)
                if (table.TryResolveNext(id, out int i) && table.Cold(i) is { IsPlayer: true, Fighter: not null, Medical.Incapacitated: false }) return id;
        return CharacterId.None;
    }

    /// <summary>Picking on one chosen character (the right-click / hold-RT menu's "Called Strike"): the same range rule as Shift+N.</summary>
    static void BeginOn(CharacterId target)
    {
        if (Joined && !RemoteMode) { Counters.Add("mp.refused"); Notice(MpNote); return; }
        if (RemoteMode) { RemoteBegin(target); return; }
        if (WorldOf() is not { } world) return;
        var attacker = Attacker(world);
        if (attacker.IsNone) { Notice("select one of your fighters first"); return; }
        var cands = Candidates(world, attacker);
        if (!cands.Contains(target)) { Counters.Add("overlay.menu_too_far"); Notice("too far for a called strike: get closer"); return; }
        Counters.Add("overlay.menu_open");
        Open(world, attacker, target, cands.Count);
    }

    static void Open(World world, CharacterId attacker, CharacterId target, int inReach)
    {
        s_openWorld = world;
        s_openSession = RawSession();
        s_attacker = attacker;
        s_target = target;
        PickPlan.Clear();
        s_odds = new();
        Picking.Set(true);
        Counters.Add("overlay.open");
        Log.Line($"overlay open: {NameOf(world, attacker)} picks on {NameOf(world, target)} ({inReach} in reach of the pick)");
    }

    static void Play()
    {
        var calls = PickPlan.ToPlay().ToArray();
        if (calls.Length == 0 || s_attacker.IsNone || s_target.IsNone) { Close(); return; }
        if (PickPlan.Calls.Count == 0 && PickPlan.Selected is { } one && !Affordable(one)) return;   // one swing at the selected part: Focus too
        if (!Send(new CatsPlan(s_attacker, s_target, calls) { Tick = WorldOf()?.Tick ?? 0 }))
        {
            Counters.Add("overlay.play_unsent");
            Notice("the plan could not be sent");
            return;
        }
        Counters.Add("overlay.play");
        Log.Line($"overlay play: {calls.Length} call(s): {string.Join(", ", calls)}");
        UiClick.Sound(s_player, UiClick.Play);
        Close();
    }

    static void Close()
    {
        if (s_aiming) { AimOff(play: false); return; }   // a closed aim plays nothing (the pad's B, a load)
        if (RemoteMode && !s_attacker.IsNone && !s_target.IsNone) Send(new CatsPick(s_attacker, CharacterId.None) { Tick = 0 });
        s_attacker = s_target = CharacterId.None;
        PickPlan.Clear();
        s_help = false;
        Shown = null;
        Picking.Set(false);
    }

    static void NextTarget()
    {
        if (RemoteMode) { RemoteNext(); return; }
        if (WorldOf() is not { } world || s_attacker.IsNone) return;
        var c = Candidates(world, s_attacker);
        if (c.Count == 0) return;
        int i = c.IndexOf(s_target);
        s_target = c[(i + 1) % c.Count];
        PickPlan.Clear();
        s_odds = new();
        Counters.Add("overlay.next_target");
    }

    /// <summary>The characters one may pick, nearest the attacker first: alive, active, not the player's, not dead, within the melee pick range
    /// (setting "Melee pick range", OverlayCore.InReach), or the one the attacker is already fighting wherever it stands.
    /// <paramref name="nearestOutside"/>: the distance (units) to the nearest pickable body beyond the range, for the "get closer" notice.</summary>
    static List<CharacterId> Candidates(World world, CharacterId attacker) => Candidates(world, attacker, out _);

    static List<CharacterId> Candidates(World world, CharacterId attacker, out float nearestOutside)
    {
        nearestOutside = float.PositiveInfinity;
        var table = world.Characters;
        var list = new List<(CharacterId Id, float D)>();
        if (!table.TryResolveNext(attacker, out int a)) return [];
        var cb = table.Cold(a)?.Fighter?.Crossbow;
        float range = cb is not null
            ? (cb.Stats.Range > 0 ? Math.Max(100f, cb.Stats.Range) : Math.Clamp(PickTime.Settings.AimRange, 10, 150) * 10)
            : OverlayCore.PickRangeUnits(PickTime.Settings.MeleePickRange);
        CharacterId fighting = Fighting(world, attacker) ?? CharacterId.None;
        var prev = table.Previous;
        var from = prev[a].Position;
        for (int i = 0; i < prev.Length; i++)
        {
            if (i == a || !prev[i].Alive || prev[i].Dormant) continue;
            if (table.Cold(i) is not { IsPlayer: false, Medical: { Dead: false } }) continue;
            float d = Vector3.Distance(prev[i].Position, from);
            var id = table.IdOf(i);
            if (OverlayCore.InReach(d, range, !fighting.IsNone && id == fighting)) list.Add((id, d));
            else if (d < nearestOutside) nearestOutside = d;
        }
        return list.OrderBy(x => x.D).Take(24).Select(x => x.Id).ToList();
    }

    static CharacterId? Fighting(World world, CharacterId attacker)
    {
        var combat = world.Systems.OfType<CombatSystem>().FirstOrDefault();
        if (combat is null) return null;
        int slot = combat.StateOf(attacker).TargetSlot;
        return slot >= 0 && slot < world.Characters.HighWater ? world.Characters.IdOf(slot) : null;
    }

    static Vector3 ChestOf(World world, CharacterId id) =>
        world.Characters.TryResolveNext(id, out int i) ? BoneAnchors.PartAt(s_player, id, world.Characters.Previous[i].Position, world.Characters.Previous[i].Yaw, "Chest") : new(float.NaN);

    static string NameOf(World world, CharacterId id) => world.Characters.TryResolveNext(id, out int i) && world.Characters.Cold(i) is { } c ? c.Name : "?";

    internal static Vector2 MousePosition => s_mouse;
    internal static int ScreenWidth => Width();
    internal static int ScreenHeight => Height();

    static float Scale() => Math.Clamp(MathF.Round(Height() / 1080f * 4) / 4, 1, 3);
    static int Width() => s_player is not null && s_w?.GetValue(s_player) is int w && w > 0 ? w : 1920;
    static int Height() => s_player is not null && s_h?.GetValue(s_player) is int h && h > 0 ? h : 1080;

    /// <summary>A pixel for a world point (PlayerInterface.Project's rule: null behind the camera).</summary>
    static Vector2? Project(Vector3 p)
    {
        if (s_player is null || s_vp?.GetValue(s_player) is not Matrix4x4 vp || !float.IsFinite(p.X)) return null;
        var clip = Vector4.Transform(new Vector4(p, 1), vp);
        if (clip.W <= 0.1f) return null;
        return new Vector2((clip.X / clip.W * 0.5f + 0.5f) * Width(), (0.5f - clip.Y / clip.W * 0.5f) * Height());
    }

    // ---- the frame's picture

    static Model? Build()
    {
        if (s_aiming) return AimBuild();
        if (!IsOpen) return null;
        if (RemoteMode) return RemoteBuild();
        if (WorldOf() is not { } world) { Close(); return null; }
        var table = world.Characters;
        if (!table.TryResolveNext(s_target, out int d) || table.Cold(d) is not { Medical: { } med } dc || med.Dead
            || !table.TryResolveNext(s_attacker, out int a) || table.Cold(a) is not { Fighter: not null } ac)
        {
            Notice("the target is gone");
            Close();
            return null;
        }
        bool downed = med.Incapacitated;
        // odds: read again when the tick moved, or every 15 frames
        if (s_odds.Tick != world.Tick || s_odds.Attacker != s_attacker || s_odds.Target != s_target || ++s_odds.Frames >= 15)
        {
            s_odds = new() { Tick = world.Tick, Attacker = s_attacker, Target = s_target };
            foreach (var (part, _) in CatsCore.Parts)
                if (CalledShots.Preview(world, a, d, part, downed) is { } o) s_odds.ByPart[part] = o;
        }
        var hot = table.Previous[d];
        float hp = 0; int n = 0;
        foreach (var p in med.Parts) { if (p.MaxHp > 0) { hp += Math.Clamp(p.Flesh / p.MaxHp, 0, 1); n++; } }
        var any = s_odds.ByPart.Values.FirstOrDefault();
        return Compose(dc.Name, FactionName(world, dc.Faction), downed, n > 0 ? hp / n : 0, hot.Position, hot.Yaw,
            any is null ? 0 : Budget.FocusMax(any.S), waiting: false);
    }

    /// <summary>The frame's picture from the target's place and state and the odds in s_odds (both paths: the world, or a joined game's
    /// snapshot and the server's CatsView).</summary>
    static Model Compose(string name, string faction, bool downed, float health, Vector3 position, float yaw, float focusMax, bool waiting)
    {
        var parts = CatsCore.Parts.Select(p => p.Name).ToArray();
        var anchors = parts.Select(p => Project(BoneAnchors.PartAt(s_player, s_target, position, yaw, p))).ToList();
        float k = Scale();
        var centre = Project(BoneAnchors.PartAt(s_player, s_target, position, yaw, "Chest"));
        // plaques beside the body (mock-up A, the user's pick 2026-11-20), joined to their part by a leader line
        var boxes = OverlayCore.Layout(anchors, centre?.X ?? Width() / 2f, OverlayUi.PlaqueW * k, OverlayUi.PlaqueH * k, OverlayUi.Lead * k, Width(), Height());
        var labels = new List<(string, string, int, OverlayCore.Box, Vector2, bool, int)>();
        for (int i = 0; i < parts.Length; i++)
        {
            if (boxes[i] is not { } b || anchors[i] is not { } at) continue;
            float chance = s_odds.ByPart.TryGetValue(parts[i], out var o) ? o.PartChance : 0;
            int pct = float.IsFinite(chance) ? (int)MathF.Round(Math.Clamp(chance, 0, 1) * 100) : 0;
            int queued = PickPlan.Calls.Count(c => c == parts[i]);
            labels.Add((parts[i], OverlayCore.ShortName(parts[i]), pct, b, at, PickPlan.Selected == parts[i], queued));
        }
        // the card
        var any = s_odds.ByPart.Values.FirstOrDefault();
        var sel = PickPlan.Selected is { } sp && s_odds.ByPart.TryGetValue(sp, out var so) ? so : null;
        float cost = 0;
        foreach (var c in PickPlan.ToPlay()) if (s_odds.ByPart.TryGetValue(c, out var co)) cost += co.Cost;
        float focus = any?.FocusBefore ?? 0;
        return new Model
        {
            Name = name,
            Faction = faction,
            Down = downed,
            Health = health,
            Focus = focus,
            FocusMax = focusMax,
            Cost = cost,
            Short = cost > focus,
            Lands = waiting ? "odds: asking the server" : any is null ? "" : downed ? "down: no block, no dodge" : $"lands at least {any.Floor:P0}",
            Detail = sel is null ? "click a part to select it, again to queue it"
                : $"{OverlayCore.ShortName(sel.Part)}: precision {sel.Q:P0} · lucky strike {sel.LuckBase:P1}",
            Calls = [.. PickPlan.Calls],
            Labels = [.. labels],
            Help = s_help,
        };
    }

    // ---- 0.8.0: a joined game (the host's own game too, on Meitou 0.27.1+): the snapshot and the server's CatsView, plans as commands

    static RemoteFrame? s_frame;
    static long s_pickSentAt = long.MinValue;
    /// <summary>Picks are sent again this often (ms of real time) while picking is open; the server forgets one after CatsNet.PickTicks.</summary>
    const long PickRepeatMs = 2000;

    /// <summary>Sends <paramref name="command"/> to the world: World.Commands in single player (as the game's own interface did up to 0.27.0),
    /// else through the joined session (the net shim). False when neither can take it.</summary>
    /// <summary>For the admin console: the same path as the overlay's (World.Commands here, else the joined session through the shim).</summary>
    internal static bool SendCommand(SimCommand command) => (s_player is not null || CatsNet.Remote is not null) && Send(command);

    /// <summary>For the admin status on a replica: this frame's snapshot as CATS reads it.</summary>
    internal static RemoteFrame? Frame => s_frame;

    static bool Send(SimCommand command)
    {
        try
        {
            if (WorldOf() is { } world) { world.Commands.Enqueue(command); Counters.Add("net.sent_local"); return true; }
            if (CatsNet.Remote is { } r && RawSession() is { } s && r.Send(s, command)) { Counters.Add("net.sent_remote"); return true; }
        }
        catch (Exception e) { Log.Line("send failed: " + e.GetType().Name + ": " + e.Message); }
        Counters.Add("net.unsent");
        return false;
    }

    static RemoteChar? RChar(CharacterId id)
    {
        if (s_frame is not { } f) return null;
        foreach (var c in f.Characters) if (c.Id == id) return c;
        return null;
    }

    /// <summary>The first selected character that stands (a joined game: one selects only one's own; the server checks it fights and is ours).</summary>
    static CharacterId RemoteAttacker()
    {
        if (s_selected?.Invoke(s_player, null) is IReadOnlyList<CharacterId> sel)
            foreach (var id in sel)
                if (RChar(id) is { Dead: false, Down: false }) return id;
        return CharacterId.None;
    }

    /// <summary>Characters in the melee pick range of <paramref name="attacker"/>, nearest first (the snapshot: positions only).</summary>
    static List<CharacterId> RemoteCandidates(CharacterId attacker, out float nearestOutside)
    {
        nearestOutside = float.PositiveInfinity;
        if (s_frame is not { } f || RChar(attacker) is not { } me) return [];
        float range = OverlayCore.PickRangeUnits(PickTime.Settings.MeleePickRange);
        var list = new List<(CharacterId Id, float D)>();
        foreach (var c in f.Characters)
        {
            if (c.Id == attacker || c.Faction == me.Faction || c.Dead) continue;   // not one's own side (a second player's characters are fair game, as for Attack)
            float d = Vector3.Distance(c.Position, me.Position);
            if (OverlayCore.InReach(d, range, false)) list.Add((c.Id, d));
            else if (d < nearestOutside) nearestOutside = d;
        }
        return list.OrderBy(x => x.D).Take(24).Select(x => x.Id).ToList();
    }

    static void RemoteBegin(CharacterId chosen)
    {
        if (s_frame is null) { Notice("waiting for the server's picture"); return; }
        var attacker = RemoteAttacker();
        if (attacker.IsNone) { Notice("select one of your fighters first"); return; }
        var cands = RemoteCandidates(attacker, out float outside);
        if (cands.Count == 0)
        {
            Counters.Add("overlay.too_far");
            Notice(float.IsFinite(outside) && outside < 600 ? "too far for a called strike: get closer" : "nobody close enough to pick");
            return;
        }
        CharacterId target;
        if (!chosen.IsNone)
        {
            if (!cands.Contains(chosen)) { Counters.Add("overlay.menu_too_far"); Notice("too far for a called strike: get closer"); return; }
            target = chosen;
        }
        else
        {
            int at = OverlayCore.Nearest(s_mouse, cands.Select(c => RChar(c) is { } rc ? Project(OverlayCore.Anchor(rc.Position, rc.Yaw, "Chest")) : null).ToList(), 140 * Scale());
            target = at >= 0 ? cands[at] : cands[0];
        }
        s_openWorld = null;
        s_openSession = RawSession();
        s_attacker = attacker;
        s_target = target;
        PickPlan.Clear();
        s_odds = new();
        Picking.Set(true);   // no picking time in a joined game: the server's clock is everyone's
        Counters.Add("overlay.open_remote");
        Log.Line($"overlay open (joined game): {RChar(attacker)?.Name ?? "?"} picks on {RChar(target)?.Name ?? "?"} ({cands.Count} in reach of the pick)");
        s_pickSentAt = long.MinValue;
        RepeatPick();
    }

    static void RemoteNext()
    {
        if (s_attacker.IsNone) return;
        var c = RemoteCandidates(s_attacker, out _);
        if (c.Count == 0) return;
        int i = c.IndexOf(s_target);
        s_target = c[(i + 1) % c.Count];
        PickPlan.Clear();
        s_odds = new();
        Counters.Add("overlay.next_target");
        s_pickSentAt = long.MinValue;
        RepeatPick();
    }

    /// <summary>Tells the server the pair being picked, at the opening and again every <see cref="PickRepeatMs"/>.</summary>
    static void RepeatPick()
    {
        long now = Environment.TickCount64;
        if (s_pickSentAt != long.MinValue && now - s_pickSentAt < PickRepeatMs) return;
        s_pickSentAt = now;
        Send(new CatsPick(s_attacker, s_target) { Tick = 0 });
    }

    static Model? RemoteBuild()
    {
        if (s_frame is not { } f) return null;   // no picture this frame: keep picking open, draw nothing
        if (RChar(s_target) is not { Dead: false } tc || RChar(s_attacker) is not { } ac)
        {
            Notice("the target is gone");
            Close();
            return null;
        }
        float focusMax = 0, health = 0;
        bool down = tc.Down;
        var entry = f.View?.Entries.FirstOrDefault(e => e.Attacker == s_attacker && e.Target == s_target);
        if (entry is not null)
        {
            s_odds = new() { Tick = f.Tick, Attacker = s_attacker, Target = s_target };
            foreach (var p in entry.Parts)
            {
                if (p.Part >= CatsCore.Parts.Length) continue;
                string part = CatsCore.Parts[p.Part].Name;
                s_odds.ByPart[part] = new CalledShots.SwingOdds
                {
                    Part = part, PartChance = p.Chance, Cost = p.Cost, Q = p.Q, LuckBase = p.Luck, FocusBefore = entry.Focus, Floor = entry.Floor,
                };
            }
            focusMax = entry.FocusMax;
            health = entry.Health;
            down |= entry.Down;
        }
        _ = ac;
        return Compose(tc.Name, "", down, health, tc.Position, tc.Yaw, focusMax, waiting: entry is null);
    }

    static MethodInfo? s_factionName;
    static bool s_factionLooked;

    /// <summary>The faction's name (Meitou's EventLog.FactionName, looked up by name: absent on an older Meitou, then empty).</summary>
    static string FactionName(World world, int faction)
    {
        if (!s_factionLooked)
        {
            s_factionLooked = true;
            s_factionName = typeof(World).Assembly.GetType("Meitou.Simulation.EventLog")?.GetMethod("FactionName", BindingFlags.Public | BindingFlags.Static, [typeof(World), typeof(int)]);
        }
        try { return s_factionName?.Invoke(null, [world, faction]) is string s && !s.StartsWith("faction ", StringComparison.Ordinal) ? s : ""; }
        catch (Exception) { return ""; }
    }

    // ---- the UI extension's actions (host thread, from a click)

    /// <summary>The F10 row (tests, and players without a free Shift+N): opens picking as Shift+N does, or plays / closes it when open.</summary>
    public static string DebugOpen()
    {
        Clicks.Enqueue(HotKey);
        return IsOpen ? "playing / closing" : "opening on the target nearest the pointer";
    }

    public static void ClickPart(string part) => Clicks.Enqueue(() =>
    {
        Counters.Add("overlay.click");
        if (PickPlan.Selected == CatsCore.PartName(part) && !Affordable(part)) return;   // a second click would queue it
        bool queued = PickPlan.Click(part);
        UiClick.Sound(s_player, queued ? UiClick.Queue : UiClick.Select);
    });

    /// <summary>The Focus cap (the user, 2026-11-21: "you can target a body part as MANY times as you want even once you run out of Focus"):
    /// a call is queued only when the plan's cost with it stays within the Focus the fighter has now (OverlayCore.Fits). Says why when not.</summary>
    static bool Affordable(string part)
    {
        var name = CatsCore.PartName(part);
        if (name is null || !s_odds.ByPart.TryGetValue(name, out var next)) return true;   // no odds read yet: the plan's own checks hold
        var any = s_odds.ByPart.Values.FirstOrDefault();
        float spent = 0;
        foreach (var c in PickPlan.Calls) if (s_odds.ByPart.TryGetValue(c, out var co)) spent += co.Cost;
        if (OverlayCore.Fits(spent, next.Cost, any?.FocusBefore ?? 0)) return true;
        Counters.Add("overlay.no_focus");
        Notice($"not enough Focus for another {OverlayCore.ShortName(name)} ({spent + next.Cost:0} of {any?.FocusBefore ?? 0:0}): play the plan, or wait for Focus to refill");
        return false;
    }
    public static void ClickPlay() => Clicks.Enqueue(Play);
    public static void ClickUndo() => Clicks.Enqueue(() => { if (PickPlan.Undo()) UiClick.Sound(s_player, UiClick.Undo); });
    public static void ClickNext() => Clicks.Enqueue(() => { UiClick.Sound(s_player, UiClick.Select); NextTarget(); });
    public static void ClickClose() => Clicks.Enqueue(() => { UiClick.Sound(s_player, UiClick.Close); Close(); });
    public static void ClickHelp() => Clicks.Enqueue(() => { UiClick.Sound(s_player, UiClick.Select); s_help = !s_help; });

    /// <summary>The pad through CatsApi.Pad (any thread; run on the host thread): "up" / "down" / "left" / "right" move the selection between
    /// plaques (OverlayCore.StepPart), "a" queues the selected part (nothing selected: selects Chest first), "x" undoes, "y" next target.</summary>
    public static bool PadInput(string input)
    {
        if (!IsOpen) return false;
        (int dx, int dy)? dir = input switch { "up" => (0, -1), "down" => (0, 1), "left" => (-1, 0), "right" => (1, 0), _ => null };
        if (dir is { } d)
        {
            Clicks.Enqueue(() => PadStep(d.dx, d.dy));
            return true;
        }
        switch (input)
        {
            case "a": Clicks.Enqueue(PadQueue); return true;
            case "x": ClickUndo(); Counters.Add("overlay.pad_undo"); return true;
            case "y": ClickNext(); Counters.Add("overlay.pad_next"); return true;
            default: return false;
        }
    }

    /// <summary>The plaque the pad is on (the selected part), "" when none (CatsApi.Focused).</summary>
    public static string Focused => IsOpen ? PickPlan.Selected ?? "" : "";

    /// <summary>CatsApi.Nav: the pad focus one plaque that way (dx / dy -1, 0, +1); with nothing focused, the plaque nearest the pointer
    /// (the crosshair). True when picking is open and there is a plaque.</summary>
    public static bool Nav(int dx, int dy)
    {
        if (!IsOpen) return false;
        Clicks.Enqueue(() => PadStep(Math.Sign(dx), Math.Sign(dy)));
        return true;
    }

    /// <summary>CatsApi.Press: the focused plaque is queued; with nothing focused, the plaque nearest the pointer is focused first.</summary>
    public static bool Press()
    {
        if (!IsOpen) return false;
        Clicks.Enqueue(PadQueue);
        return true;
    }

    static List<(string Part, OverlayCore.Box Box)> Plaques() => Shown?.Labels.Select(l => (l.Part, l.Box)).ToList() ?? [];

    /// <summary>The plaque nearest the pointer (the crosshair in a WASD view), else Chest / the first one.</summary>
    static string? FirstFocus(List<(string Part, OverlayCore.Box Box)> shown)
    {
        int at = OverlayCore.Nearest(s_mouse, shown.Select(p => (Vector2?)new Vector2(p.Box.X + p.Box.W / 2, p.Box.Y + p.Box.H / 2)).ToList(), 400 * Scale());
        return at >= 0 ? shown[at].Part : OverlayCore.StepPart(shown, null, 0, 0);
    }

    static void PadStep(int dx, int dy)
    {
        var shown = Plaques();
        var part = PickPlan.Selected is null ? FirstFocus(shown) : OverlayCore.StepPart(shown, PickPlan.Selected, dx, dy);
        if (part is not null && part != PickPlan.Selected && PickPlan.Select(part)) { Counters.Add("overlay.pad_step"); UiClick.Sound(s_player, UiClick.Select); }
    }

    static void PadQueue()
    {
        if (PickPlan.Selected is null)
        {
            if (FirstFocus(Plaques()) is { } first && PickPlan.Select(first)) UiClick.Sound(s_player, UiClick.Select);
            Counters.Add("overlay.pad_first");
            return;
        }
        if (Affordable(PickPlan.Selected) && PickPlan.QueueSelected()) { Counters.Add("overlay.pad_queue"); UiClick.Sound(s_player, UiClick.Queue); }
    }

    /// <summary>CatsApi.Undo / NextTarget: the panel's buttons.</summary>
    public static bool PadUndo() { if (!IsOpen) return false; ClickUndo(); return true; }
    public static bool PadNext() { if (!IsOpen) return false; ClickNext(); return true; }

    /// <summary>May one of the selected fighters pick this character now (the menu's line; host thread)?</summary>
    internal static bool CanPick(CharacterId target)
    {
        if (!Available) return false;
        if (RemoteMode) { var ra = RemoteAttacker(); return !ra.IsNone && RemoteCandidates(ra, out _).Contains(target); }
        if (WorldOf() is not { } world) return false;
        var attacker = Attacker(world);
        return !attacker.IsNone && Candidates(world, attacker).Contains(target);
    }

    /// <summary>The menu's "Called Strike" (any thread; run on the host thread).</summary>
    internal static void RequestOpenOn(CharacterId target) => Clicks.Enqueue(() => { if (IsOpen) Close(); BeginOn(target); });
}

/// <summary>The overlay on Meitou's HUD (UiSlots.Overlay), the look the user picked on 2026-11-20 (mock-up A, "Kenshi plaques",
/// docs/mockups): a dark plaque with a thin edge beside each body part, joined to a dot on the part by a leader line, the part's name in
/// capitals and its chance as the big amber number; the target card at the top left (name and faction, health and Focus bars with the
/// plan's cost marked in amber, numbered queue slots, the selected part's precision and luck, one rust Play button). Flat panels and bars
/// only: Meitou's UI draws no lines at an angle, no stripes, no gradients.</summary>
public sealed class OverlayUi : IUiExtension
{
    public string Id => "pza-cats-overlay";

    /// <summary>Plaque size and leader length at 1080p (scaled with the screen).</summary>
    public const float PlaqueW = 136, PlaqueH = 30, Lead = 52;
    const float CardW = 340;

    public const string HelpText =
        "Shift+N (a fighter of yours selected): pick on the\n" +
        "character nearest the pointer. Shift+N again: play.\n" +
        "Or right-click an enemy (pad: hold RT): Called Strike.\n" +
        "Click a part to select it, again to queue it.\n" +
        "Pad: D-pad picks a part, A queues it, X undo, Y next,\n" +
        "LT + RB plays, B closes.\n" +
        "Play with nothing queued: one swing at the selected part.\n" +
        "A plaque: the chance a landed blow hits that part.\n" +
        "Lands at least: the chance it is not blocked or dodged.\n" +
        "Focus pays for calls, refills while your fighter fights;\n" +
        "the amber end of the bar is what the plan spends.\n" +
        "Your fighter keeps the target and swings on command;\n" +
        "a called head or arm gets a high swing (no low strike).\n" +
        "Settings > Mods: time while picking, click sounds,\n" +
        "swing on command, lucky strike, melee pick range.\n" +
        "Aim to call (0.9.0): hold aim in PZA's WASD (right mouse / LT):\n" +
        "the part nearest the crosshair lights with its chance;\n" +
        "wheel / D-pad steps it, Shift+N / R3 next target;\n" +
        "shots land on it; melee: attack queues, let go plays.\n" +
        "WASD's dial, Attacks page: a sticky call on every attack.\n" +
        "Multiplayer: plans go to the server, its odds come back;\n" +
        "time keeps running while you pick (Meitou 0.27.1+).\n" +
        "Console: cats help (status; admin: on, off, plans, clear).";

    static readonly int HelpLines = HelpText.Split('\n').Length;

    // Themes: classic Kenshi, NarkOS Amber (phosphor amber CRT), NarkOS Green (phosphor P31 green CRT).
    readonly record struct Palette(Vector4 Ink, Vector4 Dim, Vector4 Accent, Vector4 Edge, Vector4 Panel, Vector4 SelBg,
        Vector4 TitleBg, Vector4 BarBg, Vector4 Hp, Vector4 Fill, Vector4 Short, Vector4 Dark, Vector4 Action, Vector4 Key);

    static readonly Palette KenshiPal = new(
        Ink: new(0.914f, 0.882f, 0.812f, 1), Dim: new(0.663f, 0.624f, 0.541f, 1), Accent: new(0.878f, 0.643f, 0.227f, 1),
        Edge: new(0.427f, 0.376f, 0.298f, 1), Panel: new(0.102f, 0.090f, 0.075f, 0.92f), SelBg: new(0.275f, 0.184f, 0.055f, 0.95f),
        TitleBg: new(0.227f, 0.192f, 0.153f, 1), BarBg: new(0.173f, 0.149f, 0.125f, 1), Hp: new(0.604f, 0.247f, 0.165f, 1),
        Fill: new(0.722f, 0.671f, 0.557f, 1), Short: new(0.816f, 0.396f, 0.290f, 1), Dark: new(0.118f, 0.078f, 0.024f, 1),
        Action: new(0.643f, 0.325f, 0.173f, 1), Key: new(0.231f, 0.200f, 0.161f, 1));

    static readonly Palette NarkBluePal = new(
        Ink: new(0.90f, 0.93f, 1.00f, 1), Dim: new(0.64f, 0.72f, 0.95f, 1), Accent: new(0.35f, 1.00f, 0.45f, 1),
        Edge: new(0.52f, 0.64f, 0.98f, 0.95f), Panel: new(0.13f, 0.17f, 0.78f, 0.93f), SelBg: new(0.19f, 0.27f, 0.92f, 0.96f),
        TitleBg: new(0.08f, 0.11f, 0.56f, 0.98f), BarBg: new(0.06f, 0.08f, 0.42f, 1), Hp: new(0.92f, 0.34f, 0.24f, 1),
        Fill: new(0.70f, 0.80f, 1.00f, 1), Short: new(0.96f, 0.38f, 0.28f, 1), Dark: new(0.05f, 0.07f, 0.36f, 1),
        Action: new(0.16f, 0.62f, 0.28f, 1), Key: new(0.09f, 0.13f, 0.58f, 1));

    static readonly Palette NarkAmberPal = new(
        Ink: new(0.99f, 0.86f, 0.52f, 1), Dim: new(0.68f, 0.50f, 0.20f, 1), Accent: new(0.96f, 0.67f, 0.16f, 1),
        Edge: new(0.56f, 0.38f, 0.11f, 0.95f), Panel: new(0.055f, 0.045f, 0.028f, 0.94f), SelBg: new(0.22f, 0.14f, 0.03f, 0.96f),
        TitleBg: new(0.13f, 0.09f, 0.03f, 0.98f), BarBg: new(0.12f, 0.09f, 0.04f, 1), Hp: new(0.85f, 0.32f, 0.14f, 1),
        Fill: new(0.84f, 0.60f, 0.18f, 1), Short: new(0.92f, 0.35f, 0.20f, 1), Dark: new(0.06f, 0.04f, 0.01f, 1),
        Action: new(0.76f, 0.44f, 0.08f, 1), Key: new(0.14f, 0.10f, 0.04f, 1));

    static readonly Palette NarkGreenPal = new(
        Ink: new(0.62f, 0.99f, 0.68f, 1), Dim: new(0.26f, 0.62f, 0.34f, 1), Accent: new(0.22f, 0.96f, 0.40f, 1),
        Edge: new(0.14f, 0.50f, 0.22f, 0.95f), Panel: new(0.024f, 0.055f, 0.032f, 0.94f), SelBg: new(0.06f, 0.20f, 0.09f, 0.96f),
        TitleBg: new(0.04f, 0.13f, 0.06f, 0.98f), BarBg: new(0.05f, 0.11f, 0.06f, 1), Hp: new(0.82f, 0.34f, 0.18f, 1),
        Fill: new(0.24f, 0.80f, 0.36f, 1), Short: new(0.92f, 0.36f, 0.22f, 1), Dark: new(0.02f, 0.05f, 0.02f, 1),
        Action: new(0.14f, 0.56f, 0.24f, 1), Key: new(0.05f, 0.14f, 0.07f, 1));

    readonly Dictionary<string, string> _s = [];
    string _tp = "nb_";
    string _part = "", _play = "", _undo = "", _next = "", _close = "", _help = "";

    static Vector4 A(Vector4 c, float a) => new(c.X, c.Y, c.Z, a);
    static Vector4 Lift(Vector4 c, float by) => new(Math.Min(1, c.X + by), Math.Min(1, c.Y + by), Math.Min(1, c.Z + by), c.W);

    static string ThemePrefix() => PickTime.Settings.Theme switch
    {
        "Kenshi" => "k_",
        "NarkOS Amber" => "na_",
        "NarkOS Green" => "ng_",
        _ => "nb_",
    };

    static bool IsNarkOsTheme() => PickTime.Settings.Theme != "Kenshi";

    public void Register(UiRegistration r)
    {
        void RegTheme(string p, Palette pal)
        {
            void S(string name, UiStyle style) => _s[p + name] = r.RegisterStyle(p + name, style);
            foreach (var (name, c) in new[] { ("edge", pal.Edge), ("edgeSel", pal.Accent), ("panel", pal.Panel), ("title", pal.TitleBg), ("barbg", pal.BarBg), ("hp", pal.Hp),
                         ("fill", pal.Fill), ("cost", pal.Accent), ("short", pal.Short), ("line", A(pal.Ink, 0.72f)), ("lineSel", pal.Accent), ("dot", pal.Ink), ("dotSel", pal.Accent),
                         ("slotEdge", A(pal.Edge, 0.85f)), ("slotIn", A(pal.Panel, 0.65f)), ("slotInFull", pal.SelBg) })
                S(name, new UiStyle { Background = c });
            S("plaque", new UiStyle { Background = pal.Panel, Hover = Lift(pal.Panel, 0.07f) });
            S("plaqueSel", new UiStyle { Background = pal.SelBg, Hover = Lift(pal.SelBg, 0.06f) });
            var pad = new UiInsets(10, 0, 8, 0);
            S("pname", new UiStyle { Text = pal.Ink, TextPadding = pad, TextScale = 0.92f });
            S("pct", new UiStyle { Text = pal.Accent, TextAlign = "Right VCenter", TextPadding = new UiInsets(0, 0, 8, 0), TextScale = 1.22f });
            S("pctQ", new UiStyle { Text = pal.Accent, TextAlign = "Right VCenter", TextPadding = new UiInsets(0, 0, 36, 0), TextScale = 1.22f });
            S("badge", new UiStyle { Background = pal.Accent, Text = pal.Dark, TextAlign = "Center", TextScale = 0.8f });
            S("ttl", new UiStyle { Text = pal.Ink, TextPadding = new UiInsets(12, 0, 12, 0), TextScale = 1.02f });
            S("fac", new UiStyle { Text = pal.Dim, TextAlign = "Right VCenter", TextPadding = new UiInsets(12, 0, 12, 0), TextScale = 0.8f });
            S("lbl", new UiStyle { Text = pal.Dim, TextPadding = new UiInsets(12, 0, 0, 0), TextScale = 0.86f });
            S("val", new UiStyle { Text = pal.Ink, TextAlign = "Right VCenter", TextPadding = new UiInsets(0, 0, 12, 0), TextScale = 0.9f });
            S("small", new UiStyle { Text = pal.Dim, TextPadding = new UiInsets(12, 0, 12, 0), TextScale = 0.8f });
            S("slotTxt", new UiStyle { Text = A(pal.Dim, 0.6f), TextAlign = "Center", TextScale = 0.78f });
            S("slotTxtFull", new UiStyle { Text = pal.Ink, TextAlign = "Center", TextScale = 0.78f });
            S("play", new UiStyle { Background = pal.Action, Hover = Lift(pal.Action, 0.08f), Text = pal.Ink, TextAlign = "Center", TextScale = 0.9f });
            S("key", new UiStyle { Background = pal.Key, Hover = Lift(pal.Key, 0.08f), Text = pal.Ink, TextAlign = "Center", TextScale = 0.86f });
        }
        RegTheme("k_", KenshiPal);
        RegTheme("nb_", NarkBluePal);
        RegTheme("na_", NarkAmberPal);
        RegTheme("ng_", NarkGreenPal);
        _part = r.RegisterAction("part", c => Overlay.ClickPart(c.Argument));
        _play = r.RegisterAction("play", _ => Overlay.ClickPlay());
        _undo = r.RegisterAction("undo", _ => Overlay.ClickUndo());
        _next = r.RegisterAction("next", _ => Overlay.ClickNext());
        _close = r.RegisterAction("close", _ => Overlay.ClickClose());
        _help = r.RegisterAction("help", _ => Overlay.ClickHelp());
        string control = r.RegisterControl("overlay", Build);
        r.Contribute(UiSlots.Overlay, c => c.CreateControl(control));
    }

    int _n;
    UiNode Node(UiNode parent, string style, float x, float y, float w, float h, UiNodeKind kind = UiNodeKind.Panel, string text = "",
        string action = "", string arg = "", bool pick = false)
    {
        var node = new UiNode($"{Id}.{_n++}", kind)
        {
            Style = _s[_tp + style], Text = text, Action = action, Argument = arg, Pickable = pick || action.Length > 0,
            Placement = new UiPlacement(MathF.Round(Math.Max(1, w)), MathF.Round(Math.Max(1, h)), MathF.Round(x), MathF.Round(y)),
        };
        parent.Children.Add(node);
        return node;
    }

    UiNode Build(UiFrameContext c)
    {
        _n = 0;
        _tp = ThemePrefix();
        var root = new UiNode(Id + ".root") { Placement = UiPlacement.Fill, Pickable = false };
        if (Overlay.Shown is not { } m) return root;
        float k = Math.Clamp(MathF.Round(c.Viewport.Height / 1080f * 4) / 4, 1, 3);
        if (m.Aim) { AimLayer(root, m, k, c.Viewport.Width, c.Viewport.Height); return root; }
        foreach (var l in m.Labels) Plaque(root, l, k);
        Card(root, m, k, c.Viewport.Height);
        return root;
    }

    void Plaque(UiNode root, (string Part, string Name, int Percent, OverlayCore.Box Box, Vector2 Anchor, bool Selected, int Queued) l, float k)
    {
        var b = l.Box;
        bool left = b.X + b.W <= l.Anchor.X;   // the plaque stands left of its part: the line meets its right edge
        float edgeX = left ? b.X + b.W : b.X, midY = b.Y + b.H / 2, t = l.Selected ? 2 : 1;
        string line = l.Selected ? "lineSel" : "line";
        // the leader: along from the part to the plaque's column, then up or down to the plaque's middle
        float x0 = Math.Min(l.Anchor.X, edgeX), x1 = Math.Max(l.Anchor.X, edgeX);
        Node(root, line, x0, l.Anchor.Y - t / 2, x1 - x0, t);
        if (MathF.Abs(midY - l.Anchor.Y) > 1)
            Node(root, line, edgeX - (left ? t : 0), Math.Min(midY, l.Anchor.Y), t, MathF.Abs(midY - l.Anchor.Y) + t);
        float d = (l.Selected ? 7 : 4) * k;
        Node(root, l.Selected ? "dotSel" : "dot", l.Anchor.X - d / 2, l.Anchor.Y - d / 2, d, d);
        // the plaque: a 1 px edge, the button inside, hit-chance bar, corner reticle on selected, name, number, queue badge
        Node(root, l.Selected || l.Queued > 0 ? "edgeSel" : "edge", b.X - 1, b.Y - 1, b.W + 2, b.H + 2);
        Node(root, l.Selected ? "plaqueSel" : "plaque", b.X, b.Y, b.W, b.H, UiNodeKind.Button, action: _part, arg: l.Part);
        if (IsNarkOsTheme())
        {
            // thin phosphor probability bar along the bottom edge of each plaque
            float barX = b.X + 8 * k, barW = Math.Max(1, b.W - 16 * k), barH = Math.Max(2, 2.5f * k), barY = b.Y + b.H - barH - 3 * k;
            Node(root, "barbg", barX, barY, barW, barH);
            float fillW = barW * Math.Clamp(l.Percent / 100f, 0, 1);
            if (fillW >= 1) Node(root, l.Selected || l.Queued > 0 ? "cost" : "fill", barX, barY, fillW, barH);
            // tactical corner brackets on the selected plaque
            if (l.Selected)
            {
                float m = 4 * k, len = 8 * k, bt = Math.Max(1.5f, 1.8f * k);
                Node(root, "edgeSel", b.X - m, b.Y - m, len, bt); Node(root, "edgeSel", b.X - m, b.Y - m, bt, len);
                Node(root, "edgeSel", b.X + b.W + m - len, b.Y - m, len, bt); Node(root, "edgeSel", b.X + b.W + m - bt, b.Y - m, bt, len);
                Node(root, "edgeSel", b.X - m, b.Y + b.H + m - bt, len, bt); Node(root, "edgeSel", b.X - m, b.Y + b.H + m - len, bt, len);
                Node(root, "edgeSel", b.X + b.W + m - len, b.Y + b.H + m - bt, len, bt); Node(root, "edgeSel", b.X + b.W + m - bt, b.Y + b.H + m - len, bt, len);
            }
        }
        Node(root, "pname", b.X, b.Y, b.W, b.H, UiNodeKind.Label, l.Name.ToUpperInvariant());
        Node(root, l.Queued > 0 ? "pctQ" : "pct", b.X, b.Y, b.W, b.H, UiNodeKind.Label, l.Percent + "%");
        if (l.Queued > 0) Node(root, "badge", b.X + b.W - 30 * k, b.Y + (b.H - 16 * k) / 2, 24 * k, 16 * k, UiNodeKind.Label, "x" + l.Queued);
    }

    void Card(UiNode root, Overlay.Model m, float k, float screenH)
    {
        float w = CardW * k, x = 12 * k, top = MathF.Round(screenH * 0.115f);
        int filled = m.Calls.Length, slots = filled >= 4 ? 8 : 4, rows = slots / 4;
        float title = 28 * k, nameRow = 24 * k, row = 22 * k, slotH = 26 * k, btn = 28 * k, line = 20 * k;
        float h = title + nameRow + 8 * k + row * 2 + line + 8 * k + rows * (slotH + 4 * k) + 4 * k + line + (m.Help ? HelpLines * line : 0) + 6 * k + btn + 12 * k;
        Node(root, "edge", x - 1, top - 1, w + 2, h + 2, pick: true);
        var card = Node(root, "panel", x, top, w, h, pick: true);
        float y = 0;
        // top title strip: "::: CATS.EXE" on NarkOS themes (matching DUNEBOARD.EXE / FOUNDRY.EXE), faction on the right — zero overlap
        Node(card, "title", 0, 0, w, title);
        Node(card, "edge", 0, title, w, 1);
        Node(card, "ttl", 0, 0, w, title, UiNodeKind.Label, IsNarkOsTheme() ? "::: CATS.EXE" : "PZA'S CATS");
        if (m.Faction.Length > 0) Node(card, "fac", 0, 0, w, title, UiNodeKind.Label, m.Faction.ToUpperInvariant());
        // target name on its own clean full-width line right below the header
        y = title + 4 * k;
        string targetName = (m.Name + (m.Down ? "  (down)" : "")).ToUpperInvariant();
        Node(card, "ttl", 0, y, w, nameRow, UiNodeKind.Label, targetName);
        y += nameRow + 4 * k;
        // health and Focus bars; the Focus bar's amber end is what the plan spends (red when it spends more than there is)
        float bx = 64 * k, bw = w - bx - 52 * k, bh = 10 * k;
        Node(card, "lbl", 0, y, bx, row, UiNodeKind.Label, "Health");
        Bar(card, bx, y + (row - bh) / 2, bw, bh, ("hp", 0, m.Health));
        Node(card, "val", 0, y, w, row, UiNodeKind.Label, $"{m.Health:P0}");
        y += row;
        float max = m.FocusMax > 0 ? m.FocusMax : 1, now = Math.Clamp(m.Focus / max, 0, 1), after = Math.Clamp((m.Focus - m.Cost) / max, 0, 1);
        Node(card, "lbl", 0, y, bx, row, UiNodeKind.Label, "Focus");
        Bar(card, bx, y + (row - bh) / 2, bw, bh, ("fill", 0, after), (m.Short ? "short" : "cost", after, now - after));
        Node(card, "val", 0, y, w, row, UiNodeKind.Label, $"{m.Focus:0}");
        y += row;
        Node(card, "small", bx - 12 * k, y, w - bx, line, UiNodeKind.Label,
            (m.Cost > 0 ? $"plan costs {m.Cost:0}" + (m.Short ? " (short: less precise)" : "") : "nothing queued") + (m.Lands.Length > 0 ? " · " + m.Lands : ""));
        y += line + 8 * k;
        // the queue: numbered slots, four to a row
        float gap = 4 * k, sw = (w - 24 * k - gap * 3) / 4;
        for (int i = 0; i < slots; i++)
        {
            float sx = 12 * k + (i % 4) * (sw + gap), sy = y + (i / 4) * (slotH + gap);
            bool full = i < filled;
            Node(card, full ? "edgeSel" : "slotEdge", sx, sy, sw, slotH);
            Node(card, full ? "slotInFull" : "slotIn", sx + 1, sy + 1, sw - 2, slotH - 2);
            Node(card, full ? "slotTxtFull" : "slotTxt", sx, sy, sw, slotH, UiNodeKind.Label,
                full ? $"{i + 1} {OverlayCore.ShortName(m.Calls[i]).ToUpperInvariant()}" : $"{i + 1}");
        }
        y += rows * (slotH + gap) + 4 * k;
        Node(card, "small", 0, y, w, line, UiNodeKind.Label, m.Detail);
        y += line;
        if (m.Help)
        {
            foreach (var hl in HelpText.Split('\n')) { Node(card, "small", 0, y, w, line, UiNodeKind.Label, hl); y += line; }
        }
        y += 6 * k;
        // the buttons: one rust Play, the rest plain keys
        float bg = 6 * k, small = 54 * k, tiny = 30 * k, play = w - 24 * k - small * 2 - tiny * 2 - bg * 4;
        float px = 12 * k;
        Node(card, "play", px, y, play, btn, UiNodeKind.Button, "PLAY  " + CatsKeys.KeyLabel().ToUpperInvariant(), _play); px += play + bg;
        Node(card, "key", px, y, small, btn, UiNodeKind.Button, "UNDO", _undo); px += small + bg;
        Node(card, "key", px, y, small, btn, UiNodeKind.Button, "NEXT", _next); px += small + bg;
        Node(card, "key", px, y, tiny, btn, UiNodeKind.Button, "X", _close); px += tiny + bg;
        Node(card, "key", px, y, tiny, btn, UiNodeKind.Button, "?", _help);
    }

    /// <summary>0.9.0 aim mode: corner brackets on the lit part, a ribbon of the parts beside it (chance and Focus cost, the lit one amber), a
    /// small Focus card at the top left with the queued calls, and the prompt along the bottom. Flat panels only, as the click overlay.</summary>
    void AimLayer(UiNode root, Overlay.Model m, float k, float sw, float sh)
    {
        // the Focus card
        float cw = 250 * k, cx = 12 * k, cy = MathF.Round(sh * 0.115f), row = 22 * k, bh = 10 * k;
        float cardH = row * 3 + 12 * k;
        Node(root, "edge", cx - 1, cy - 1, cw + 2, cardH + 2);
        var card = Node(root, "panel", cx, cy, cw, cardH);
        Node(card, "ttl", 0, 0, cw, row + 4 * k, UiNodeKind.Label, (m.Name.Length > 0 ? m.Name + (m.Down ? "  (down)" : "") : "CALLED SHOT").ToUpperInvariant());
        float bx = 64 * k, bw = cw - bx - 52 * k, y = row + 6 * k;
        Node(card, "lbl", 0, y, bx, row, UiNodeKind.Label, "Focus");
        float max = m.FocusMax > 0 ? m.FocusMax : 1, now = Math.Clamp(m.Focus / max, 0, 1), after = Math.Clamp((m.Focus - m.Cost) / max, 0, 1);
        Bar(card, bx, y + (row - bh) / 2, bw, bh, ("fill", 0, after), (m.Short ? "short" : "cost", after, now - after));
        Node(card, "val", 0, y, cw, row, UiNodeKind.Label, $"{m.Focus:0}");
        y += row;
        string queue = m.Calls.Length == 0 ? (m.Sticky.Length > 0 ? $"sticky: {OverlayCore.ShortName(m.Sticky)}" : m.Lands)
            : "queued: " + string.Join(" ", m.Calls.Select(OverlayCore.ShortName));
        Node(card, "small", 0, y, cw, row, UiNodeKind.Label, queue);
        // the brackets on the lit part
        if (m.LitAt is { } at)
        {
            float r = 22 * k, len = 9 * k, t = 2 * k;
            foreach (var (sx, sy) in new[] { (-1f, -1f), (1f, -1f), (-1f, 1f), (1f, 1f) })
            {
                float ex = at.X + sx * r, ey = at.Y + sy * r;
                Node(root, "lineSel", sx < 0 ? ex : ex - len, ey - t / 2, len, t);
                Node(root, "lineSel", ex - t / 2, sy < 0 ? ey : ey - len, t, len);
            }
        }
        // the ribbon of parts beside the target (to the right of the lit part, or of the screen's middle)
        if (m.Ribbon.Length > 0 && m.Name.Length > 0)
        {
            float rw = 170 * k, rh = 20 * k, pad = 6 * k;
            float rx = Math.Min((m.LitAt?.X ?? sw / 2) + 48 * k, sw - rw - 12 * k), ry = Math.Clamp((m.LitAt?.Y ?? sh / 2) - rh * 2, 12 * k, sh - rh * m.Ribbon.Length - 80 * k);
            float hgt = rh * m.Ribbon.Length + pad * 2 + (m.Detail.Length > 0 ? rh : 0);
            Node(root, "edge", rx - 1, ry - 1, rw + 2, hgt + 2);
            var rib = Node(root, "panel", rx, ry, rw, hgt);
            float yy = pad;
            foreach (var (part, name, pct, cost) in m.Ribbon)
            {
                bool lit = part == m.Lit;
                if (lit) Node(rib, "slotInFull", 2 * k, yy, rw - 4 * k, rh);
                Node(rib, lit ? "slotTxtFull" : "lbl", 0, yy, rw * 0.55f, rh, UiNodeKind.Label, name.ToUpperInvariant());
                Node(rib, lit ? "pct" : "val", 0, yy, rw, rh, UiNodeKind.Label, $"{pct}%  {cost:0}f");
                yy += rh;
            }
            if (m.Detail.Length > 0) Node(rib, "small", 0, yy, rw, rh, UiNodeKind.Label, m.Detail);
        }
        else if (m.Detail.Length > 0) Node(root, "small", sw / 2 - 60 * k, sh / 2 + 30 * k, 200 * k, 20 * k, UiNodeKind.Label, m.Detail);
        // the prompt
        float ph = 26 * k;
        Node(root, "panel", 0, sh - ph - 64 * k, sw, ph);
        Node(root, "small", 0, sh - ph - 64 * k, sw, ph, UiNodeKind.Label, m.Prompt);
    }

    void Bar(UiNode parent, float x, float y, float w, float h, params (string Style, float From, float Width)[] fills)
    {
        Node(parent, "edge", x - 1, y - 1, w + 2, h + 2);
        Node(parent, "barbg", x, y, w, h);
        foreach (var (style, from, width) in fills)
            if (width > 0.002f) Node(parent, style, x + w * Math.Clamp(from, 0, 1), y, w * Math.Clamp(width, 0, 1 - Math.Clamp(from, 0, 1)), h);
    }
}
