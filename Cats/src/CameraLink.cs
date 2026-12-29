// PZA's CATS for Meitou. Author: PZA. Licence: GPLv3 or later.
// The soft link to PZA's Director's Kit's cinematic shots (contract: handoff camera-cinematic-api-2026-11-19.md, CameraApi v1): the type
// "PZA.Camera.Meitou.CameraApi" is found by name and called through reflection; neither mod references the other and each works without
// the other. Time: CATS passes time = true, so the Kit holds PZA's SlowMo for each phase itself (CATS holds no slow motion of its own).
// Display only: nothing here changes the simulation, so the run stays deterministic. The calls are queued by the Kit for its next frame,
// so they are safe from the tick thread.
using System.Diagnostics;
using System.Reflection;
using Meitou.Simulation;

namespace PZA.Cats.Meitou;

public static class CameraLink
{
    public const string Caller = "pza.cats";
    public const string TypeName = "PZA.Camera.Meitou.CameraApi";

    /// <summary>Off by the proof file ("camera": false).</summary>
    public static bool Enabled = true;

    static readonly CameraLinkCore Core = new();
    static bool s_looked;
    static MethodInfo? s_shot, s_release;
    static PropertyInfo? s_available;
    static readonly Dictionary<ulong, CharacterId> Ids = [];
    static ulong s_target;
    static bool s_downSeen, s_hasTarget;

    /// <summary>The Kit's API was found (for the log and the offline check).</summary>
    public static bool Found => Bind();

    public static long NowMs => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

    /// <summary>For the offline check: forget the bound type (a stand-in may be defined later).</summary>
    public static void Unbind()
    {
        s_looked = false;
        s_shot = s_release = null;
        s_available = null;
        Core.Reset();
    }

    static bool Bind()
    {
        if (s_looked) return s_shot is not null;
        s_looked = true;
        try
        {
            var t = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(TypeName)).FirstOrDefault(x => x is not null);
            if (t is null) { Log.Line("cinematic shots: PZA's Director's Kit not found (no camera shots; everything else works)"); return false; }
            int version = t.GetField("Version")?.GetValue(null) is int v ? v : 0;
            s_shot = t.GetMethod("Shot", [typeof(string), typeof(CharacterId), typeof(CharacterId), typeof(string), typeof(double), typeof(bool)]);
            s_release = t.GetMethod("Release", [typeof(string)]);
            s_available = t.GetProperty("Available");
            if (version < 1 || s_shot is null || s_release is null)
            {
                Log.Line($"cinematic shots: PZA's Director's Kit's CameraApi is version {version} or lacks Shot / Release: no camera shots");
                s_shot = null;
                return false;
            }
            Log.Line($"cinematic shots: PZA's Director's Kit found (CameraApi v{version}); called swings get a shot, time through PZA's SlowMo if installed");
            return true;
        }
        catch (Exception e)
        {
            Log.Line("cinematic shots: binding failed (" + e.GetType().Name + "): no camera shots");
            s_shot = null;
            return false;
        }
    }

    /// <summary>A called swing opened (tick thread).</summary>
    public static void SwingOpened(ulong attackerKey, CharacterId attacker, CharacterId target, int seq)
    {
        if (!Enabled || !Bind()) return;
        if (Core.SwingOpened(attackerKey, seq, NowMs) != CameraLinkCore.Act.Shot) return;
        Ids[attackerKey] = attacker;
        s_target = Rng.Key(target);
        s_hasTarget = true;
        s_downSeen = false;
        try
        {
            if (s_available?.GetValue(null) is false) { Counters.Add("camera.unavailable"); return; }
            bool taken = s_shot!.Invoke(null, [Caller, attacker, target, "Auto", 0.0, true]) is true;
            Counters.Add(taken ? "camera.shot" : "camera.shot_refused");
        }
        catch (Exception e) { Counters.Add("camera.error"); Log.Line("cinematic shots: Shot failed (" + e.GetType().Name + ")"); }
    }

    /// <summary>A landed hit: the camera holder's target went down (tick thread).</summary>
    public static void Hit(ulong attackerKey, ulong victimKey, bool victimDown)
    {
        if (!Enabled || !Core.Held || !victimDown || attackerKey != Core.Holder || victimKey != s_target) return;
        Core.TargetDown(attackerKey, NowMs);
        Counters.Add("camera.target_down");
    }

    /// <summary>Each tick: hand the camera back when the holder is done. A target that is down (knocked out or dead) counts as the hit that
    /// downed it, even when the hit itself read it standing (the KO lands a frame later): the Kit's two-shot then ends 1.5 s on, never after
    /// the 12 s idle (the Kit session's finding, 2026-11-21).</summary>
    public static void Tick(Func<ulong, bool> queueDone, Func<ulong, bool>? targetDown = null)
    {
        if (!Enabled || !Core.Held) return;
        if (targetDown is not null && s_hasTarget && targetDown(s_target) && !s_downSeen)
        {
            s_downSeen = true;
            Core.TargetDown(Core.Holder, NowMs);
            Counters.Add("camera.target_down_seen");
        }
        if (Core.Tick(queueDone(Core.Holder), NowMs) != CameraLinkCore.Act.Release) return;
        try
        {
            s_release?.Invoke(null, [Caller]);
            Counters.Add("camera.release");
        }
        catch (Exception e) { Counters.Add("camera.error"); Log.Line("cinematic shots: Release failed (" + e.GetType().Name + ")"); }
    }

    static bool s_announced;

    /// <summary>Tells the Kit a called-shot mod is here (CameraApi.Announce, Kit 0.6.0+; the Kit shows its "Called-shot shots" switch only
    /// once it knows one). Once, at the first world: every mod is loaded by then, whatever the load order. Older Kits lack it: skipped.</summary>
    static void Announce()
    {
        if (s_announced || !Enabled || !Bind()) return;
        s_announced = true;
        try
        {
            var t = s_shot!.DeclaringType!;
            if (t.GetMethod("Announce", BindingFlags.Public | BindingFlags.Static, [typeof(string)]) is not { } m)
            {
                Log.Line("cinematic shots: this Director's Kit has no Announce (older than 0.6.0); its switch shows after the first shot");
                return;
            }
            m.Invoke(null, [Caller]);
            Counters.Add("camera.announce");
            Log.Line("cinematic shots: announced to PZA's Director's Kit (its Called-shot shots switch shows)");
        }
        catch (Exception e) { Counters.Add("camera.error"); Log.Line("cinematic shots: Announce failed (" + e.GetType().Name + ")"); }
    }

    public static void NewWorld()
    {
        Announce();
        Core.Reset();
        Ids.Clear();
        s_target = 0;
        s_hasTarget = false;
        s_downSeen = false;
    }
}
