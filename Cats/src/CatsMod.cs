// PZA's CATS (Combat Assisted Targeting System) for Meitou. Author: PZA. Licence: GPLv3 or later.
// The code mod's entry (meitou.json "entry"). Called shots picked in the in-world overlay (Shift+N, Overlay.cs); pza.cats.proof.json in the
// mod folder is the test file of steps 1-3 (calls without the overlay, test switches). Without a plan or a proof the patches change nothing.
using System.Reflection;
using HarmonyLib;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;

namespace PZA.Cats.Meitou;

public sealed class CatsMod : IMod
{
    /// <summary>The manifest id.</summary>
    public const string Id = "pza.cats";
    public const string ProofFile = "pza.cats.proof.json";

    public void Initialize(ModContext context)
    {
        Log.Sink = context.Log;
        CalledShots.Purpose = context.RngPurpose;
        string version = typeof(CatsMod).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";
        int plus = version.IndexOf('+');
        if (plus >= 0) version = version[..plus];
        Log.Line($"{version} for Meitou, by PZA (called shots, odds, Focus budget, lucky strikes, cinematic shots)");

        // picking time (Settings > Mods: "Time while picking", Pause by default), live without a proof file
        // Lucky strike is read on the tick thread (CalledShots.LuckyStrike), so on a server it must be the server's choice for everyone, or two
        // players with different choices get different worlds. Meitou 0.53+ has server-wide settings; by name, older games have none.
        object? group = context.AddSettings(PickTime.Settings);
        ManualCombatLink.Init(context.Harmony);
        try
        {
            if (group?.GetType().GetMethod("MakeServerWide", [typeof(string[])]) is { } make)
            {
                make.Invoke(group, [new[] { nameof(CatsSettings.LuckyStrike), nameof(CatsSettings.FocusRefill), nameof(CatsSettings.ManualCombatMode) }]);
                Log.Line("lucky strike, focus refill, and manual combat mode are the server's settings in multiplayer");
            }
        }
        catch (Exception e) { Log.Line("server-wide settings could not be registered: " + (e.InnerException ?? e).GetType().Name); }
        if (Picking.Patch(context.Harmony))
        {
            context.AddDebugCommand("PZA's CATS: picking on / off", _ => Picking.Toggle());
            Log.Line($"picking time: {PickTime.Settings.PickTime}, lucky strike: {PickTime.Settings.LuckyStrike} (Settings > Mods); Shift+N opens the overlay");
        }

        string path = Path.Combine(context.Folder, ProofFile);
        string? text = null;
        try { if (File.Exists(path)) text = File.ReadAllText(path); }
        catch (Exception e) { Log.Line($"{ProofFile} unreadable ({e.GetType().Name}): proof off"); }
        CalledShots.Proof = CatsCore.ParseProof(text);
        if (CalledShots.Proof is { } proof)
            Log.Line($"PROOF ON: each {(proof.AnyAttacker ? "character's" : "player character's")} next {proof.Calls.Count} swings at the first target it swings at are called: {string.Join(", ", proof.Calls)}");
        else if (text is not null) Log.Line($"{ProofFile} names no known part: proof off");
        // the test switches (the proof file; defaults without it): cinematic shots on, real luck, heads by choice
        CameraLink.Enabled = text is null || CatsCore.CameraWanted(text);
        CalledShots.LuckScale = text is null ? 1 : CatsCore.LuckScale(text);
        CalledShots.Mercy = text is not null && CatsCore.MercyWanted(text);
        Log.Line(CalledShots.Mercy ? "Mercy on: no follow-up blows on a downed target" : "heads by choice: queued calls keep going on a downed target (Mercy off)");
        if (CalledShots.LuckScale != 1) Log.Line($"TEST: lucky-strike chance x{CalledShots.LuckScale:0.##} (proof file \"luck\")");
        Log.Line(CameraLink.Enabled ? "cinematic shots: on (PZA's Director's Kit, if installed)" : "cinematic shots: off (proof file \"camera\": false)");
        // 0.8.1: the admin console command `cats` (help / status for anyone; on, off, reset, reload, plans, clear for admins)
        Admin.Register(context, version);
        if (!Patch(context.Harmony)) return;
        context.AddSystem("pza.cats", _ => new CatsSystem(), SystemAnchor.End);
        // 0.8.0 multiplayer: on a Meitou with mods' networked commands (API 9, 0.27.1 nightlies) the shim PZACats.Meitou.Net.dll registers the
        // plan, the pick and the view; on an older one a joined game keeps called shots off (Overlay's note) and single player is unchanged
        if (NetApi(context))
        {
            try { NetHook.Register(context); Log.Line("multiplayer: plans and picks are commands (pza.cats:plan, pza.cats:pick), odds in pza.cats:view"); }
            catch (Exception e) { CatsNet.Remote = null; Log.Line("multiplayer unavailable: the net shim failed (" + e.GetType().Name + ": " + e.Message + ")"); }
        }
        else Log.Line("multiplayer: this Meitou has no networked mod API (before 0.27.1): called shots work in single player only");
        try { foreach (var line in CalledSwings.Install(context.Harmony)) Log.Line("called swings: " + line); }
        catch (Exception e) { Log.Line("called swings unavailable: " + e.GetType().Name + ": " + e.Message); }
        Finisher.HookAnimation(context);
        if (Overlay.Install(context, context.Harmony))
        {
            context.AddDebugCommand("PZA's CATS: targeting overlay (as Shift+N)", _ => Overlay.DebugOpen());
            // 0.9.0: aim mode without PZA's WASD & Controller Support (it holds the aim itself through CatsApi v3); the pointer is the crosshair
            context.AddDebugCommand("PZA's CATS: aim mode on / off (as WASD's hold aim)", _ => Overlay.DebugAim());
            try { MenuVerb.Install(context.Harmony); }
            catch (Exception e) { Log.Line("menu unavailable: " + e.GetType().Name + ": " + e.Message); }
        }
    }

    /// <summary>0.9.0: called rounds (aim to call). A prefix and finalizer on CombatSystem.BoltHit(World, in Projectile, int, bool), the one place a
    /// crossbow bolt, a turret's or a mod's round (Stobe's Foundry's Scrap Carbine) lands on a body (the same signature 0.23.0-0.30.1). False
    /// (one line, melee unchanged) when it is not there. Public for the offline check.</summary>
    public static bool PatchBolts(Harmony harmony)
    {
        var bolt = AccessTools.GetDeclaredMethods(typeof(CombatSystem)).FirstOrDefault(m => m.Name == "BoltHit" && m.GetParameters() is
            [{ ParameterType: var w }, { ParameterType: { IsByRef: true } p }, { ParameterType: var v }, { ParameterType: var i }]
            && w == typeof(World) && v == typeof(int) && i == typeof(bool));
        var projectile = bolt?.GetParameters()[1].ParameterType.GetElementType();
        if (bolt is null || projectile is null || !CalledShots.ProjectileFields(projectile))
        {
            Log.Line("called rounds unavailable: the game lacks CombatSystem.BoltHit(World, in Projectile, int, bool) (melee called shots work)");
            return false;
        }
        try
        {
            harmony.Patch(bolt, prefix: new HarmonyMethod(typeof(CalledShots), nameof(CalledShots.BoltPrefix)),
                finalizer: new HarmonyMethod(typeof(CalledShots), nameof(CalledShots.BoltFinalizer)));
            Log.Line("patched CombatSystem.BoltHit (prefix, finalizer): rounds fired while aiming land on the aimed part");
            return true;
        }
        catch (Exception e)
        {
            Log.Line("called rounds unavailable: patching CombatSystem.BoltHit failed (" + e.GetType().Name + ": " + e.Message + ")");
            return false;
        }
    }

    /// <summary>Meitou has RegisterCommand (API 9): the net shim may be touched.</summary>
    public static bool NetApi(ModContext context) => context.GetType().GetMethod("RegisterCommand") is not null;

    /// <summary>Patches CombatSystem.Apply and MedicalState.ChoosePart, all or none; false (with a line) when anything is missing or fails.
    /// Public for the offline check.</summary>
    public static bool Patch(Harmony harmony)
    {
        var choose = AccessTools.Method(typeof(MedicalState), "ChoosePart");
        // Prefer ApplyBlow so extra / off-hand / redirected blows dispatched directly to ApplyBlow are also marked (falls back to Apply).
        var apply = AccessTools.Method(typeof(CombatSystem), "ApplyBlow", [typeof(World), typeof(Effect).MakeByRefType()])
                 ?? AccessTools.Method(typeof(CombatSystem), "Apply", [typeof(World), typeof(Effect).MakeByRefType()]);
        if (choose is null || apply is null)
        {
            Log.Line("called shots unavailable: the game lacks " + (choose is null ? "MedicalState.ChoosePart" : "CombatSystem.ApplyBlow / Apply(World, in Effect)"));
            return false;
        }
        var done = new List<MethodBase>();
        try
        {
            harmony.Patch(apply,
                prefix: new HarmonyMethod(typeof(CalledShots), nameof(CalledShots.ApplyPrefix)),
                finalizer: new HarmonyMethod(typeof(CalledShots), nameof(CalledShots.ApplyFinalizer)));
            done.Add(apply);
            harmony.Patch(choose,
                prefix: new HarmonyMethod(typeof(CalledShots), nameof(CalledShots.Prefix)),
                postfix: new HarmonyMethod(typeof(CalledShots), nameof(CalledShots.Postfix)),
                finalizer: new HarmonyMethod(typeof(CalledShots), nameof(CalledShots.Finalizer)));
            done.Add(choose);
        }
        catch (Exception e)
        {
            foreach (var m in done) harmony.Unpatch(m, HarmonyPatchType.All, harmony.Id);
            Log.Line("called shots unavailable: patching failed (" + e.GetType().Name + ": " + e.Message + "); nothing left patched");
            return false;
        }
        Log.Line("patched CombatSystem.Apply (prefix, finalizer) and MedicalState.ChoosePart (prefix, postfix, finalizer)");
        PatchBolts(harmony);
        // design note 8: another mod forcing parts too: say who else patches ChoosePart (load order decides who picks first)
        var info = Harmony.GetPatchInfo(choose);
        var others = info?.Owners.Where(o => o != harmony.Id).ToList() ?? [];
        if (others.Count > 0) Log.Line("note: MedicalState.ChoosePart is also patched by " + string.Join(", ", others) + "; a called hit may end on their part (logged as fell back)");
        return true;
    }
}

/// <summary>Loads the shim PZACats.Meitou.Net.dll (beside this DLL, through CATS's own load context) and calls its Hook.Register. By name: the shim
/// references this DLL, so this one cannot reference it.</summary>
static class NetHook
{
    public const string Assembly = "PZACats.Meitou.Net", Type = "PZA.Cats.Meitou.Net.Hook";

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static void Register(ModContext context)
    {
        var alc = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(typeof(NetHook).Assembly) ?? System.Runtime.Loader.AssemblyLoadContext.Default;
        var asm = alc.LoadFromAssemblyName(new AssemblyName(Assembly));
        var register = asm.GetType(Type)?.GetMethod("Register", [typeof(ModContext)])
            ?? throw new MissingMethodException(Type, "Register(ModContext)");
        try { register.Invoke(null, [context]); }
        catch (TargetInvocationException e) when (e.InnerException is not null) { throw e.InnerException; }
    }
}
