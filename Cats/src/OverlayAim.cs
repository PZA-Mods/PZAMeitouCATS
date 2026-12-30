// PZA's CATS for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.9.0 aim to call (docs/redesign-aim-to-call-2026-12-15.md; the user, 2026-12-15: "Yes, build it": hold to aim, 0.15x, the click overlay
// kept for the strategy camera). While the aim is held (CatsApi v3 Aim: PZA's WASD & Controller Support's right mouse or LT):
//   - the target is the character nearest the crosshair (AimPoint, else the pointer) within "Aim range", kept while the crosshair stays near it;
//   - the lit part is the body part nearest the crosshair, or the one stepped to with the wheel / D-pad (StepPart) until the aim moves on;
//   - the world is told (CatsAim, again every second): rounds the attacker fires and swings it makes without a plan land on the lit part;
//   - Commit queues a swing at the lit part (melee); letting go of the aim plays the queue as a plan (CatsPlan) and clears the aim;
//   - time follows "Time while aiming" (0.15x by default, through PZA's SlowMo); a joined game keeps the server's time.
// Host thread only (the overlay's frame), as the click overlay. The odds: the world's own (single player) or the server's CatsView (joined).
using System.Numerics;
using Meitou.Simulation;

namespace PZA.Cats.Meitou;

public static partial class Overlay
{
    static bool s_aiming;
    static Vector2? s_aimPoint;
    static string? s_stepPart;
    static Vector2 s_stepAt;
    static string? s_lit;
    static bool s_targetLocked;
    static (CharacterId Target, string? Part) s_aimSent;
    static long s_aimSentAt = long.MinValue;
    /// <summary>The aim is sent to the world again this often (ms of real time) while held; the world keeps it CalledShots.AimTicks.</summary>
    const long AimRepeatMs = 1000;

    /// <summary>The aim is held now (CatsApi v3 Aiming).</summary>
    public static bool Aiming => s_aiming;

    /// <summary>The lit body part ("" when none) (CatsApi v3 LitPart).</summary>
    public static string LitPart => s_aiming ? s_lit ?? "" : "";

    /// <summary>The sticky call last set on this machine ("" none), for CatsApi v3 Sticky.</summary>
    public static string StickyPart { get; private set; } = "";

    // ---- the API's doors (any thread: queued for the host thread)

    public static bool RequestAim(bool on) { if (!Available) return false; Clicks.Enqueue(() => { if (on) AimOn(); else AimOff(play: true); }); return true; }
    public static void RequestAimPoint(float x, float y) => Clicks.Enqueue(() => s_aimPoint = float.IsFinite(x) && float.IsFinite(y) ? new Vector2(x, y) : null);
    public static bool RequestStep(int dir) { if (!s_aiming) return false; Clicks.Enqueue(() => StepPart(Math.Sign(dir))); return true; }
    public static bool RequestAimNext() { if (!s_aiming) return false; Clicks.Enqueue(AimNext); return true; }
    public static bool RequestCommit() { if (!s_aiming) return false; Clicks.Enqueue(Commit); return true; }
    public static bool RequestSticky(string part) { if (!Available) return false; Clicks.Enqueue(() => SetSticky(part)); return true; }

    static Vector2 AimPoint() => s_aimFollow is { } f && Project(PartAt(f.Id, f.Part)) is { } fp ? fp : s_aimPoint ?? s_mouse;

    /// <summary>The console's `cats aim on <name> [part]` (tests, players without a mouse over the target): the crosshair follows that character's
    /// part on screen. Cleared when the aim is let go.</summary>
    static (CharacterId Id, string Part)? s_aimFollow;

    public static void RequestAimFollow(string name, string part) => Clicks.Enqueue(() =>
    {
        s_aimFollow = null;
        string p = CatsCore.PartName(part) ?? "Chest";
        if (TryId(name) is { } byId) s_aimFollow = (byId, p);   // c:<slot>.<generation>, as the agent channel names characters
        else if (WorldOf() is { } world)
        {
            var t = world.Characters;
            for (int i = 0; i < t.HighWater; i++)
                if (t.Previous[i].Alive && t.Cold(i) is { IsPlayer: false, Medical.Dead: false } c && c.Name.Contains(name, StringComparison.OrdinalIgnoreCase))
                { s_aimFollow = (t.IdOf(i), p); break; }
        }
        else if (s_frame is { } f && f.Characters.FirstOrDefault(c => !c.Dead && c.Name.Contains(name, StringComparison.OrdinalIgnoreCase)) is { Id.IsNone: false } rc)
            s_aimFollow = (rc.Id, p);
        Log.Line(s_aimFollow is { } a ? $"aim: the crosshair follows {name}'s {p} ({a.Id})" : $"aim: nobody called {name} to follow");
    });

    /// <summary>The F10 row: aim mode on or off (off plays a queued melee plan), as WASD's hold aim.</summary>
    public static string DebugAim()
    {
        bool on = !s_aiming;
        RequestAim(on);
        return on ? "aim on: the pointer is the crosshair, the wheel steps parts, Shift+N next target" : "aim off";
    }

    static void AimOn()
    {
        if (s_aiming) return;
        if (Joined && !RemoteMode) { Counters.Add("mp.refused"); Notice(MpNote); return; }
        if (IsOpen) Close();   // the click overlay gives way
        var attacker = RemoteMode ? RemoteAttacker() : WorldOf() is { } world ? Attacker(world) : CharacterId.None;
        if (attacker.IsNone) { Notice("select one of your fighters first"); return; }
        s_openWorld = WorldOf();
        s_openSession = RawSession();
        s_attacker = attacker;
        s_target = CharacterId.None;
        s_targetLocked = false;
        s_stepPart = null;
        s_lit = null;
        s_aimSent = (CharacterId.None, null);
        s_aimSentAt = long.MinValue;
        PickPlan.Clear();
        s_odds = new();
        s_aiming = true;
        PickTime.Aiming = true;
        Picking.Set(true);
        Counters.Add("aim.on");
        Log.Line($"aim: on for {AimName(attacker)} (time while aiming: {PickTime.Settings.AimTime})");
    }

    /// <summary>The aim let go: a queued melee plan plays (when <paramref name="play"/>), the world's aim is cleared, time comes back.</summary>
    static void AimOff(bool play)
    {
        if (!s_aiming) return;
        var calls = PickPlan.Calls.ToArray();
        if (play && calls.Length > 0 && !s_attacker.IsNone && !s_target.IsNone)
        {
            if (Send(new CatsPlan(s_attacker, s_target, calls) { Tick = WorldOf()?.Tick ?? 0 }))
            {
                Counters.Add("aim.play");
                Log.Line($"aim: {calls.Length} queued call(s) play: {string.Join(", ", calls)}");
                UiClick.Sound(s_player, UiClick.Play);
            }
        }
        if (!s_attacker.IsNone) Send(new CatsAim(s_attacker, CharacterId.None, "", false) { Tick = WorldOf()?.Tick ?? 0 });
        if (RemoteMode && !s_attacker.IsNone && !s_target.IsNone) Send(new CatsPick(s_attacker, CharacterId.None) { Tick = 0 });
        s_aiming = false;
        s_aimFollow = null;
        s_attacker = s_target = CharacterId.None;
        s_lit = null;
        PickPlan.Clear();
        Shown = null;
        Picking.Set(false);
        PickTime.Aiming = false;
        Counters.Add("aim.off");
    }

    static void StepPart(int dir)
    {
        if (!s_aiming || dir == 0) return;
        int at = Array.FindIndex(CatsCore.Parts, p => p.Name == s_lit);
        int next = ((at < 0 ? 0 : at + dir) % CatsCore.Parts.Length + CatsCore.Parts.Length) % CatsCore.Parts.Length;
        s_stepPart = CatsCore.Parts[next].Name;
        s_stepAt = AimPoint();
        Counters.Add("aim.step");
        UiClick.Sound(s_player, UiClick.Select);
    }

    static void AimNext()
    {
        var c = AimCandidates(out _);
        if (c.Count == 0) return;
        int i = c.IndexOf(s_target);
        SetTarget(c[(i + 1) % c.Count]);
        s_targetLocked = true;
        Counters.Add("aim.next_target");
        UiClick.Sound(s_player, UiClick.Select);
    }

    /// <summary>A swing queued at the lit part (melee; a round needs no queue: the world sees it). Focus caps the queue as in the click overlay.</summary>
    static void Commit()
    {
        if (!s_aiming || s_target.IsNone || s_lit is null) return;
        if (!Affordable(s_lit) || PickPlan.Calls.Count >= CatsCore.MaxCalls) return;
        PickPlan.Select(s_lit);
        if (PickPlan.QueueSelected()) { Counters.Add("aim.commit"); UiClick.Sound(s_player, UiClick.Queue); Log.Line($"aim: queued {s_lit} at {AimName(s_target)} ({PickPlan.Calls.Count} queued)"); }
    }

    static void SetSticky(string part)
    {
        string name = CatsCore.PartName(part) ?? "";
        var attacker = RemoteMode ? RemoteAttacker() : WorldOf() is { } world ? Attacker(world) : CharacterId.None;
        if (attacker.IsNone) { Notice("select one of your fighters first"); return; }
        if (!Send(new CatsAim(attacker, CharacterId.None, name, true) { Tick = WorldOf()?.Tick ?? 0 })) return;
        StickyPart = name;
        Counters.Add(name.Length > 0 ? "aim.sticky" : "aim.sticky_clear");
        Notice(name.Length > 0 ? $"called {name} on every attack (while Focus lasts)" : "sticky call cleared: the game picks the part");
    }

    static int s_aimLines;

    /// <summary>"c:12.3" (the agent channel's form) as a character id, else null.</summary>
    static CharacterId? TryId(string s)
    {
        if (!s.StartsWith("c:", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = s[2..].Split('.');
        return parts.Length == 2 && int.TryParse(parts[0], out int slot) && int.TryParse(parts[1], out int gen) ? new CharacterId(slot, gen) : null;
    }

    static string AimName(CharacterId id) => RemoteMode ? RChar(id)?.Name ?? "?" : WorldOf() is { } w ? NameOf(w, id) : "?";

    static void SetTarget(CharacterId target)
    {
        if (target == s_target) return;
        s_target = target;
        s_stepPart = null;
        s_odds = new();
        PickPlan.Clear();
        if (RemoteMode && !target.IsNone) { s_pickSentAt = long.MinValue; RepeatPick(); }
    }

    // ---- the frame (SteerPrefix, after the clicks)

    static void AimFrame()
    {
        if (!s_aiming) return;
        var p = AimPoint();
        float k = Scale();
        // the target: kept while the crosshair stays near it (or locked by Next), else the one nearest the crosshair
        var cands = AimCandidates(out _);
        if (!s_target.IsNone && !cands.Contains(s_target)) { s_targetLocked = false; SetTarget(CharacterId.None); }
        if (s_aimFollow is { } follow && follow.Id != s_target && cands.Contains(follow.Id)) { SetTarget(follow.Id); s_targetLocked = true; }   // the followed character is the target
        var near = cands.Select(c => (Id: c, At: Project(PartAt(c, "Chest")))).Where(x => x.At is not null)
            .Select(x => (x.Id, D: Vector2.Distance(x.At!.Value, p))).OrderBy(x => x.D).FirstOrDefault();
        bool keep = !s_target.IsNone && (s_targetLocked || Project(PartAt(s_target, "Chest")) is { } cur && Vector2.Distance(cur, p) < 320 * k);
        if (!keep) SetTarget(!near.Id.IsNone && near.D < 240 * k ? near.Id : CharacterId.None);
        // the lit part: the step's, while the aim stays where it was stepped; else the part nearest the crosshair
        if (s_stepPart is not null && Vector2.Distance(p, s_stepAt) > 90 * k) s_stepPart = null;
        string? lit = null;
        if (!s_target.IsNone)
        {
            if (s_stepPart is not null) lit = s_stepPart;
            else
            {
                float best = float.MaxValue;
                foreach (var (name, _) in CatsCore.Parts)
                    if (Project(PartAt(s_target, name)) is { } a && Vector2.Distance(a, p) is var d && d < best) { best = d; lit = name; }
            }
        }
        s_lit = lit;
        // the world's aim: on a change, and again every second while held
        long now = Environment.TickCount64;
        if ((s_target, lit) != s_aimSent || now - s_aimSentAt >= AimRepeatMs)
        {
            if ((s_target, lit) != s_aimSent && s_aimLines++ < 200)
                Log.Line(s_target.IsNone ? "aim: no target under the crosshair" : $"aim: {AimName(s_target)}, lit {lit ?? "none"}" +
                    (lit is not null && s_odds.ByPart.TryGetValue(lit, out var lo) ? $" ({lo.PartChance:P0} on a landed hit, {lo.Cost:0} Focus)" : ""));
            if (lit is not null || s_aimSent.Part is not null)
                Send(new CatsAim(s_attacker, s_target, lit ?? "", false) { Tick = WorldOf()?.Tick ?? 0 });
            s_aimSent = (s_target, lit);
            s_aimSentAt = now;
        }
        if (RemoteMode && !s_target.IsNone) RepeatPick();
    }

    /// <summary>Characters within "Aim range" of the attacker, not its own side, nearest first (the world, or a joined game's snapshot).</summary>
    static List<CharacterId> AimCandidates(out float nearestOutside)
    {
        nearestOutside = float.PositiveInfinity;
        float range = Math.Clamp(PickTime.Settings.AimRange, 5, 200) * 10;   // metres to units
        if (RemoteMode)
        {
            if (s_frame is not { } f || RChar(s_attacker) is not { } me) return [];
            return f.Characters.Where(c => c.Id != s_attacker && c.Faction != me.Faction && !c.Dead && Vector3.Distance(c.Position, me.Position) <= range)
                .OrderBy(c => Vector3.Distance(c.Position, me.Position)).Take(32).Select(c => c.Id).ToList();
        }
        if (WorldOf() is not { } world) return [];
        var t = world.Characters;
        if (!t.TryResolveNext(s_attacker, out int a) || t.Cold(a) is not { } ac) return [];
        var prev = t.Previous;
        var from = prev[a].Position;
        var list = new List<(CharacterId, float)>();
        for (int i = 0; i < prev.Length; i++)
        {
            if (i == a || !prev[i].Alive || prev[i].Dormant) continue;
            if (t.Cold(i) is not { Medical.Dead: false } c || c.Faction == ac.Faction || c.IsPlayer) continue;
            float d = Vector3.Distance(prev[i].Position, from);
            if (d <= range) list.Add((t.IdOf(i), d));
            else if (d < nearestOutside) nearestOutside = d;
        }
        return list.OrderBy(x => x.Item2).Take(32).Select(x => x.Item1).ToList();
    }

    /// <summary>Where a body part of <paramref name="id"/> is (body proportions from its place and facing; NaN when it is not there).</summary>
    static Vector3 PartAt(CharacterId id, string part)
    {
        if (RemoteMode) return RChar(id) is { } rc ? BoneAnchors.PartAt(s_player, id, rc.Position, rc.Yaw, part) : new(float.NaN);
        if (WorldOf() is not { } world || !world.Characters.TryResolveNext(id, out int i)) return new(float.NaN);
        var hot = world.Characters.Previous[i];
        return BoneAnchors.PartAt(s_player, id, hot.Position, hot.Yaw, part);
    }

    /// <summary>The frame's picture while aiming: the bracket on the lit part, the ribbon of parts with their odds, the plan's pips, the prompt.</summary>
    static Model? AimBuild()
    {
        var m = new Model { Aim = true, Lit = s_lit ?? "", Calls = [.. PickPlan.Calls], Sticky = StickyPart, Help = s_help };
        m.Prompt = s_aimPoint is null
            ? "Wheel: part  ·  Shift+N: next target  ·  attack: called on the lit part  ·  let go: play the queue"
            : "D-pad: part  ·  R3: next target  ·  RT: shoot or queue a swing  ·  let go of LT: play the queue";
        if (s_target.IsNone) { m.Name = ""; m.Detail = "aim at an enemy"; return m; }
        bool down = false, waiting = false;
        float health = 0, focusMax = 0;
        if (RemoteMode)
        {
            if (RChar(s_target) is not { } tc) return m;
            m.Name = tc.Name;
            down = tc.Down;
            var entry = s_frame?.View?.Entries.FirstOrDefault(e => e.Attacker == s_attacker && e.Target == s_target);
            waiting = entry is null;
            if (entry is not null)
            {
                s_odds = new() { Attacker = s_attacker, Target = s_target };
                foreach (var p in entry.Parts)
                    if (p.Part < CatsCore.Parts.Length)
                        s_odds.ByPart[CatsCore.Parts[p.Part].Name] = new CalledShots.SwingOdds
                            { Part = CatsCore.Parts[p.Part].Name, PartChance = p.Chance, Cost = p.Cost, Q = p.Q, LuckBase = p.Luck, FocusBefore = entry.Focus, Floor = entry.Floor };
                health = entry.Health; focusMax = entry.FocusMax; down |= entry.Down;
            }
        }
        else
        {
            if (WorldOf() is not { } world) return m;
            var table = world.Characters;
            if (!table.TryResolveNext(s_target, out int d) || table.Cold(d) is not { Medical: { } med } dc
                || !table.TryResolveNext(s_attacker, out int a) || table.Cold(a) is not { Fighter: not null }) return m;
            m.Name = dc.Name;
            down = med.Incapacitated;
            if (s_odds.Tick != world.Tick || s_odds.Attacker != s_attacker || s_odds.Target != s_target || ++s_odds.Frames >= 15)
            {
                s_odds = new() { Tick = world.Tick, Attacker = s_attacker, Target = s_target };
                foreach (var (part, _) in CatsCore.Parts)
                    if (CalledShots.Preview(world, a, d, part, down) is { } o) s_odds.ByPart[part] = o;
            }
            float hp = 0; int n = 0;
            foreach (var p in med.Parts) { if (p.MaxHp > 0) { hp += Math.Clamp(p.Flesh / p.MaxHp, 0, 1); n++; } }
            health = n > 0 ? hp / n : 0;
            var any0 = s_odds.ByPart.Values.FirstOrDefault();
            focusMax = any0 is null ? 0 : Budget.FocusMax(any0.S);
        }
        var any = s_odds.ByPart.Values.FirstOrDefault();
        float cost = 0;
        foreach (var c in PickPlan.Calls) if (s_odds.ByPart.TryGetValue(c, out var co)) cost += co.Cost;
        m.Down = down;
        m.Health = health;
        m.Focus = any?.FocusBefore ?? 0;
        m.FocusMax = focusMax;
        m.Cost = cost;
        m.Short = cost > m.Focus;
        m.Lands = waiting ? "odds: asking the server" : down ? "down: no block, no dodge" : any is null ? "" : $"lands at least {any.Floor:P0}";
        m.Ribbon = [.. CatsCore.Parts.Select(p => (p.Name, OverlayCore.ShortName(p.Name),
            s_odds.ByPart.TryGetValue(p.Name, out var o) && float.IsFinite(o.PartChance) ? (int)MathF.Round(Math.Clamp(o.PartChance, 0, 1) * 100) : 0,
            s_odds.ByPart.TryGetValue(p.Name, out var oc) ? oc.Cost : 0f))];
        if (s_lit is not null && Project(PartAt(s_target, s_lit)) is { } at) m.LitAt = at;
        var sel = s_lit is not null && s_odds.ByPart.TryGetValue(s_lit, out var so) ? so : null;
        m.Detail = sel is null ? "" : $"{OverlayCore.ShortName(sel.Part)}: precision {sel.Q:P0} · lucky strike {sel.LuckBase:P1}";
        return m;
    }

    /// <summary>The wheel while aiming (InputBindings.Resolve postfix): one step a notch ("Wheel picks parts while aiming").</summary>
    static void AimWheel(float wheel)
    {
        if (!s_aiming || wheel == 0 || PickTime.Settings.WheelPicks == "Off") return;
        int dir = wheel > 0 ? -1 : 1;   // up: towards the head
        Clicks.Enqueue(() => StepPart(dir));
    }
}
