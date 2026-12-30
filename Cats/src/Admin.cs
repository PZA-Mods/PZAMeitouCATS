// PZA's CATS for Meitou. Author: PZA. Licence: GPLv3 or later.
// 0.8.1: the admin console command `cats` (handoff multiplayer how-to, section 9; the user, 2026-12-13: "all multiplayer mods need to have
// admin console commands with documentation"):
//   anyone   help, status
//   admin    on | off (called shots for this world, until the game restarts: CATS saves nothing), reset [--yes], reload, plans, clear
// The console runs on the host's thread and never touches the world. Everything an admin runs is queued as a PzaAdminCommand and run by
// CatsSystem.Inputs (CatsNet.Take) on the simulation thread, logged, and answered in the message line. A local world (single player, a
// dedicated server's own console) runs it as seat 0; a joined player's goes through the net shim, whose check takes it only from a seat whose
// verified identity is on the server's multiplayer/pza-admins.txt. `plans` is an admin command because the queues live only in the server's
// world. CATS builds against Meitou 0.20.1, so the console command (Meitou 0.25+) is registered by reflection; older Meitou has none.
using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using Meitou.Modding;
using Meitou.Simulation;

namespace PZA.Cats.Meitou;

/// <summary>An admin subcommand of the mod's console command, run by the world (and sent from a replica to the server).</summary>
public sealed record PzaAdminCommand : SimCommand
{
    /// <summary>The console command's name (here always "cats").</summary>
    public string Key { get; init; } = "";

    /// <summary>The words after it, joined by spaces ("off", "reset --yes", "plans").</summary>
    public string Args { get; init; } = "";

    public const int MaxKey = 32, MaxArgs = 256;

    public static void Write(BinaryWriter w, PzaAdminCommand c)
    {
        w.Write((byte)1);
        w.Write(Cut(c.Key, MaxKey));
        w.Write(Cut(c.Args, MaxArgs));
    }

    /// <summary>Reads <see cref="Write"/>'s bytes back; throws InvalidDataException (or EndOfStreamException) on anything else.</summary>
    public static PzaAdminCommand Read(BinaryReader r, long tick)
    {
        try
        {
            if (r.ReadByte() is var v && v != 1) throw new InvalidDataException($"admin command version {v}");
            string key = r.ReadString(), args = r.ReadString();
            if (key.Length > MaxKey || args.Length > MaxArgs) throw new InvalidDataException("admin command too long");
            return new PzaAdminCommand { Tick = tick, Key = key, Args = args };
        }
        catch (FormatException e) { throw new InvalidDataException("a bad admin command: " + e.Message, e); }
    }

    static string Cut(string? s, int n) => s is null ? "" : s.Length <= n ? s : char.IsHighSurrogate(s[n - 1]) ? s[..(n - 1)] : s[..n];
}

/// <summary>A server's PZA admin list: one verified identity a line, text after '#' and blank lines ignored; re-read when the file changes;
/// a missing or unreadable file means nobody.</summary>
public sealed class AdminList(Func<string> path)
{
    readonly object _lock = new();
    HashSet<string> _ids = new(StringComparer.Ordinal);
    (bool Exists, DateTime Written, long Length) _stamp = (false, DateTime.MinValue, -1);

    public static HashSet<string> Parse(string text)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in text.Split('\n'))
        {
            int hash = raw.IndexOf('#');
            var line = (hash >= 0 ? raw[..hash] : raw).Trim();
            if (line.Length > 0 && line.Length <= 128) ids.Add(line);
        }
        return ids;
    }

    public bool Contains(string? identity)
    {
        if (string.IsNullOrEmpty(identity)) return false;
        lock (_lock) { Refresh(false); return _ids.Contains(identity); }
    }

    public int Count(bool force = false)
    {
        lock (_lock) { Refresh(force); return _ids.Count; }
    }

    void Refresh(bool force)
    {
        try
        {
            var p = path();
            var info = new FileInfo(p);
            var stamp = info.Exists ? (true, info.LastWriteTimeUtc, info.Length) : (false, DateTime.MinValue, -1L);
            if (!force && stamp == _stamp) return;
            _stamp = stamp;
            _ids = info.Exists && info.Length <= 1 << 20 ? Parse(File.ReadAllText(p)) : new HashSet<string>(StringComparer.Ordinal);
        }
        catch
        {
            _ids = new HashSet<string>(StringComparer.Ordinal);   // unreadable: nobody
            _stamp = (false, DateTime.MinValue, -1);
        }
    }
}

public static class Admin
{
    public const string Key = "cats";
    public const string Usage = "cats [help | status | sound [name] | on | off | reset [--yes] | reload | plans | clear | aim on [name [part]] | aim off | step <+1|-1> | next | commit | sticky <part|clear>]";

    public const string HelpText =
        "PZA's CATS console command (cats <subcommand>):\n" +
        "  help              this list (anyone)\n" +
        "  status            version, on/off, multiplayer, queued plans and picks, counters (anyone)\n" +
        "  sound [name]      audition a Kenshi interface sound (no name: list suggestions) (anyone)\n" +
        "  on | off          called shots for this world, until the game restarts (admin); off drops every queued plan and pick\n" +
        "  reset [--yes]     forget every plan, Focus pool, Guard stack and pick of this world; without --yes it only says what (admin)\n" +
        "  reload            re-read pza-admins.txt; CATS's settings are Meitou's own (Settings > Mods), read live (admin)\n" +
        "  plans             every queued plan: attacker, faction, target, calls left (admin)\n" +
        "  clear             drop every queued plan; Focus and Guard stay (admin)\n" +
        "  aim on [name [part]]  aim mode as WASD's hold aim; with a name the crosshair follows that character's part (anyone, this game)\n" +
        "  aim off           let go of the aim: a queued melee plan plays (anyone)\n" +
        "  step <+1|-1>, next, commit   while aiming: the lit part, the next target, a swing queued at the lit part (anyone)\n" +
        "  sticky <part|clear>   every attack of the selected fighter called on that part while Focus lasts (anyone)\n" +
        "Admin: single player, or the server's own console; in a joined game only an identity on the server's\n" +
        "multiplayer/pza-admins.txt (Meitou 0.27.1+). The answer comes in the message line. Every admin command is logged on the server.";

    /// <summary>The server's PZA admins (beside Meitou's own multiplayer allowlist.txt).</summary>
    public static readonly AdminList Admins = new(AdminsPath);

    /// <summary>Meitou.Content.DataFolder.Folder("multiplayer", "pza-admins.txt"), found by name; "" without it. DataFolder is in Meitou.Core.dll,
    /// not MeitouClient.dll (0.8.1 looked there and always found nobody: the 2026-12-13 test server), so every loaded Meitou assembly is asked.</summary>
    public static string AdminsPath()
    {
        try
        {
            var type = Type.GetType("Meitou.Content.DataFolder, Meitou.Core")
                ?? AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("Meitou.Content.DataFolder")).FirstOrDefault(t => t is not null);
            var folder = type?.GetMethod("Folder", [typeof(string[])]);
            return folder?.Invoke(null, [new[] { "multiplayer", "pza-admins.txt" }]) as string ?? "";
        }
        catch { return ""; }
    }

    /// <summary>Who gave a command: set by the net shim (a seat's verified identity, "server" for seat 0); null before 0.27.1.</summary>
    public static Func<World, SimCommand, string>? WhoOf;

    /// <summary>Answers the seat that gave a command in its message line (world.Post): set by the net shim; null before 0.27.1.</summary>
    public static Action<World, SimCommand, string>? Reply;

    /// <summary>Answers to post at the next inputs phase (the shim's refusals: its check runs between ticks).</summary>
    public static readonly ConcurrentQueue<(SimCommand Command, string Text)> PendingReplies = new();

    /// <summary>Called shots on for this world (the admin's on / off; until the game restarts: CATS saves nothing).</summary>
    public static volatile bool On = true;

    /// <summary>The newest admin result in this process, for `cats status`.</summary>
    public static volatile string? LastResult;

    static string s_version = "?";

    // ---- registration (by reflection: ModContext.AddConsoleCommand is Meitou 0.25+, this mod builds against 0.20.1)

    static PropertyInfo? s_args, s_tick, s_enqueue;

    public static void Register(ModContext context, string version)
    {
        s_version = version;
        try
        {
            var add = context.GetType().GetMethod("AddConsoleCommand");
            var funcType = add?.GetParameters() is { Length: 4 } ps ? ps[3].ParameterType : null;
            var ctxType = funcType is { IsGenericType: true } ? funcType.GetGenericArguments()[0] : null;
            if (add is null || funcType is null || ctxType is null) { Log.Line("admin: no console commands on this Meitou (needs 0.25+)"); return; }
            s_args = ctxType.GetProperty("Arguments");
            s_tick = ctxType.GetProperty("Tick");
            s_enqueue = ctxType.GetProperty("Enqueue");
            var p = Expression.Parameter(ctxType, "c");
            var body = Expression.Call(typeof(Admin).GetMethod(nameof(ConsoleBoxed), BindingFlags.NonPublic | BindingFlags.Static)!, Expression.Convert(p, typeof(object)));
            add.Invoke(context, [Key, Usage, "PZA's CATS: called shots status and admin commands (cats help)", Expression.Lambda(funcType, body, p).Compile()]);
            Log.Line($"admin: console command '{Key}' ({Usage})");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            var inner = e is TargetInvocationException { InnerException: { } i } ? i : e;
            Log.Line($"admin: console command off ({inner.GetType().Name}: {inner.Message})");
        }
    }

    static string ConsoleBoxed(object ctx)
    {
        try
        {
            var args = (s_args?.GetValue(ctx) as IEnumerable<string> ?? []).Select(a => a.Trim()).Where(a => a.Length > 0).ToList();
            long tick = s_tick?.GetValue(ctx) is long t ? t : 0;
            return Console(args, tick, s_enqueue?.GetValue(ctx) as Action<SimCommand>, Overlay.Joined);
        }
        catch (Exception e) { return $"cats: {e.GetType().Name}: {e.Message}"; }
    }

    /// <summary>The console command (host's thread). <paramref name="joined"/>: this game is a replica of a server.</summary>
    public static string Console(IReadOnlyList<string> args, long tick, Action<SimCommand>? enqueue, bool joined)
    {
        string sub = args.Count == 0 ? "help" : args[0].ToLowerInvariant();
        var rest = args.Skip(1).ToList();
        switch (sub)
        {
            case "help": return HelpText;
            case "sound":
                if (rest.Count == 0)
                    return "cats sound <name>: General_Click, Tab, Hover, Building_Confirm, Building_Undo, Building_Lock_Unlock, Building_Cant_Build_There, Tech_Open, Tech_Close, Stats_Open, Stats_Close, Blocks_Only, Taunt";
                return Overlay.RequestPlaySound(rest[0]) ? $"cats sound: playing {rest[0]}" : "cats sound: overlay not available";
            // 0.9.0 aim to call: the player's own actions, as CatsApi v3 (for tests and players without PZA's WASD & Controller Support)
            case "aim" when rest.FirstOrDefault()?.ToLowerInvariant() == "on":
                if (rest.Count >= 2)
                {   // the name may have spaces; a part name at the end (one or two words: "Left Leg") is the part
                    var words = rest.Skip(1).ToList();
                    string aimPart = "Chest";
                    for (int n = Math.Min(2, words.Count - 1); n >= 1; n--)
                        if (CatsCore.PartName(string.Join(" ", words.TakeLast(n))) is { } pn) { aimPart = pn; words = words.SkipLast(n).ToList(); break; }
                    Overlay.RequestAimFollow(string.Join(" ", words), aimPart);
                }
                return Overlay.RequestAim(true) ? "cats aim: on" + (rest.Count >= 2 ? $" (the crosshair follows {rest[1]})" : " (the pointer is the crosshair)") : "cats aim: the overlay is not available";
            case "aim" when rest.FirstOrDefault()?.ToLowerInvariant() == "off":
                return Overlay.RequestAim(false) ? "cats aim: off (a queued melee plan plays)" : "cats aim: the overlay is not available";
            case "step": return Overlay.RequestStep(rest.Count > 0 && rest[0].StartsWith('-') ? -1 : 1) ? "cats step: queued" : "cats step: not aiming";
            case "next": return Overlay.RequestAimNext() ? "cats next: queued" : "cats next: not aiming";
            case "commit": return Overlay.RequestCommit() ? "cats commit: queued" : "cats commit: not aiming";
            case "sticky":
                string part = rest.Count == 0 || rest[0].Equals("clear", StringComparison.OrdinalIgnoreCase) ? "" : string.Join(" ", rest);
                if (part.Length > 0 && CatsCore.PartName(part) is null) return $"cats sticky: no part '{part}'";
                return Overlay.RequestSticky(part) ? $"cats sticky: {(part.Length == 0 ? "clear" : part)} queued" : "cats sticky: the overlay is not available";
            case "status": return Status(joined);
            case "on" or "off" or "reload" or "plans" or "clear": return Send(enqueue, tick, joined, sub);
            case "reset":
                if (!rest.Contains("--yes"))
                    return "cats reset: would forget every queued plan, Focus pool, Guard stack and pick of this world"
                         + (joined ? "" : $" ({CalledShots.AllQueues.Count()} plans, {CatsNet.PickCount} picks now)") + ". Add --yes to do it.";
                return Send(enqueue, tick, joined, "reset --yes");
            default: return $"cats: no subcommand '{sub}'.\n" + HelpText;
        }
    }

    static string Send(Action<SimCommand>? enqueue, long tick, bool joined, string args)
    {
        if (joined && CatsNet.Remote is null)
            return $"cats {args}: admin commands from a joined game need Meitou 0.27.1+ (the networked mod API) on both sides.";
        var cmd = new PzaAdminCommand { Tick = tick, Key = Key, Args = args };
        if (!Overlay.SendCommand(cmd))
        {
            if (enqueue is null) return $"cats {args}: this console cannot queue commands";
            enqueue(cmd);
        }
        return joined
            ? $"cats {args}: sent to the server; its answer comes in the message line (only an admin on the server's pza-admins.txt is taken)."
            : $"cats {args}: queued for the next tick; the result goes to the message line and the log (and `cats status`).";
    }

    static string Status(bool joined)
    {
        var sb = new StringBuilder($"PZA's CATS {s_version}: ");
        if (joined)
        {
            var f = Overlay.Frame;
            sb.Append("joined game (called shots run on the server); ")
              .Append(f is null ? "no picture from the server yet" : $"picks the server publishes now: {f.View?.Entries.Length ?? 0}");
        }
        else
        {
            sb.Append($"called shots {(On ? "ON" : "OFF")} (until restart); queued plans {CalledShots.AllQueues.Count()}; picks {CatsNet.PickCount}");
        }
        sb.Append($"; multiplayer: {(CatsNet.Remote is not null ? "on (plans as commands, odds from the server)" : "single player only on this Meitou (needs 0.27.1+)")}");
        if (CatsNet.Remote is not null && !joined) sb.Append($"; pza-admins.txt: {Admins.Count()} identities");
        var c = Counters.Dump();
        sb.Append("; counters: ").Append(c.Length == 0 ? "none" : c.Length > 400 ? c[..400] + "..." : c);
        if (LastResult is { } last) sb.Append($"; last admin command: {last}");
        return sb.ToString();
    }

    /// <summary>The server's check of a remote seat's admin command (called by the net shim). Logs a refusal and queues its answer.</summary>
    public static bool Allowed(SimCommand cmd, int seat, string? identity, string args)
    {
        if (seat == 0) return true;
        if (Admins.Contains(identity)) return true;
        Log.Line($"admin: refused \"{Key} {args}\" from {identity ?? $"seat {seat} with no identity"} (not on pza-admins.txt)");
        if (PendingReplies.Count < 64) PendingReplies.Enqueue((cmd, "admin command: you are not on this server's PZA admin list"));
        return false;
    }

    static string Who(World world, SimCommand cmd) => WhoOf?.Invoke(world, cmd) ?? "single player";

    /// <summary>Runs one admin subcommand on the simulation thread (CatsNet.Take; the server's check already took it), logs and answers it.</summary>
    public static void Run(World world, PzaAdminCommand cmd)
    {
        string result;
        try { result = Do(world, cmd.Args); }
        catch (Exception e) { result = $"failed: {e.GetType().Name}: {e.Message}"; }
        Log.Line($"admin: {Who(world, cmd)} ran \"{cmd.Key} {cmd.Args}\" -> {result}");
        LastResult = $"{cmd.Key} {cmd.Args}: {result}";
        Answer(world, cmd, $"{cmd.Key} {cmd.Args}: {result}");
        Counters.Add("admin.run");
    }

    static string Do(World world, string args)
    {
        switch (args)
        {
            case "on":
                On = true;
                return "called shots ON for this world (until the game restarts)";
            case "off":
            {
                On = false;
                int plans = CalledShots.ClearQueues(), picks = CatsNet.ClearPicks();
                return $"called shots OFF for this world (until the game restarts): {plans} plan(s) and {picks} pick(s) dropped; new plans are refused";
            }
            case "reset --yes":
            {
                int plans = CalledShots.AllQueues.Count(), picks = CatsNet.ClearPicks();
                CalledShots.NewWorld();
                return $"forgot {plans} plan(s), every Focus pool and Guard stack, and {picks} pick(s); on/off unchanged ({(On ? "on" : "off")})";
            }
            case "reload":
                return $"re-read pza-admins.txt ({Admins.Count(force: true)} identities); CATS's settings are Meitou's own (Settings > Mods), read live";
            case "clear":
                return $"dropped {CalledShots.ClearQueues()} queued plan(s); Focus and Guard stay";
            case "plans": return Plans(world);
            default: return $"no admin subcommand '{args}'";
        }
    }

    /// <summary>Every queued plan: attacker, its faction, target, calls left (at most 20 lines).</summary>
    public static string Plans(World world)
    {
        var t = world.Characters;
        string Name(CharacterId id) => t.TryResolveNext(id, out int i) && t.Cold(i) is { } c ? c.Name : "(gone)";
        var lines = new List<string>();
        foreach (var (id, q) in CalledShots.AllQueues)
        {
            int left = q.Left + (q.Open is null ? 0 : 1);
            if (left == 0) continue;
            int faction = t.TryResolveNext(id, out int a) && t.Cold(a) is { } ac ? ac.Faction : -1;
            var target = q.Locked ? Name(new CharacterId((int)(q.Target & 0xffffffff), (int)(q.Target >> 32))) : "(first it swings at)";
            lines.Add($"{Name(id)} (faction {faction}) -> {target}: {left} call(s) left");
        }
        if (lines.Count == 0) return "no queued plans";
        return $"{lines.Count} queued plan(s): " + string.Join("; ", lines.Take(20)) + (lines.Count > 20 ? $"; and {lines.Count - 20} more" : "");
    }

    static void Answer(World world, SimCommand cmd, string text)
    {
        if (Reply is { } r) { try { r(world, cmd, text); return; } catch (Exception e) { Log.Line("admin: reply failed: " + e.GetType().Name); } }
        Overlay.Report(text);   // single player before 0.27.1: CATS's own notice on the message line
    }

    /// <summary>Posts the queued answers (CatsNet.Take, serial).</summary>
    public static void Drain(World world)
    {
        while (PendingReplies.TryDequeue(out var r)) Answer(world, r.Command, r.Text);
    }
}
