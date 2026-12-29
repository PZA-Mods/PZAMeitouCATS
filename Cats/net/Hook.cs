// PZA's CATS for Meitou: the net shim (PZACats.Meitou.Net.dll). Author: PZA. Licence: GPLv3 or later.
// Built against Meitou's API 9 (0.27.1 nightlies: RegisterCommand, RegisterSnapshotExtra, ClientSession), which the main DLL (built against
// 0.20.1) cannot name. It lies at the mod folder's root, so a server and its players hash it (mod parity), but meitou.json does not list it:
// Meitou's mod load context finds it when CatsMod's NetHook first touches it, and CatsMod does that only on a Meitou that has RegisterCommand.
//   RegisterCommand<CatsPlan>  "pza.cats:plan"  allow: the attacker is of the sender's seat's faction (the world's own seat 0: any)
//   RegisterCommand<CatsPick>  "pza.cats:pick"  same rule
//   RegisterSnapshotExtra<CatsView> "pza.cats:view" from the system "pza.cats.view" (ISnapshotSource: CatsNet.Publish)
//   CatsNet.Remote             a joined player's snapshot read and command send (ClientSession.CurrentSnapshot / Enqueue / CommandTick)
using Meitou.Game.Host;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Network;

namespace PZA.Cats.Meitou.Net;

public static class Hook
{
    public static void Register(ModContext context)
    {
        context.RegisterCommand(CatsNet.PlanName, new PlanCodec(), (world, c) => SeatOwns(world, c, c.Attacker));
        context.RegisterCommand(CatsNet.PickName, new PickCodec(), (world, c) => SeatOwns(world, c, c.Attacker));
        context.RegisterCommand(CatsNet.AimName, new AimCodec(), (world, c) => SeatOwns(world, c, c.Attacker));   // 0.9.0 aim to call
        context.RegisterSnapshotExtra(CatsNet.ViewName, new ViewCodec());
        // 0.8.1: the admin console's commands from a joined player: taken only from seat 0 or an identity on the server's pza-admins.txt
        context.RegisterCommand("admin", new AdminCodec(), AllowAdmin);
        Admin.WhoOf = static (w, c) => { try { return w.Players.SeatOf(c) is { Id: > 0 } s ? s.PlayerId ?? $"seat {s.Id} with no identity" : "server"; } catch { return "server"; } };
        Admin.Reply = static (w, c, text) => w.Post(c, text);
        context.AddSystem("pza.cats.view", _ => new ViewSource(), SystemAnchor.End);
        CatsNet.Remote = new Remote();
    }

    /// <summary>The server's check of a remote seat's admin command: seat 0, or a verified identity on pza-admins.txt (Admin.Allowed logs a refusal).</summary>
    static bool AllowAdmin(World world, PzaAdminCommand c)
    {
        try
        {
            if (c.Key != Admin.Key || world.Players.SeatOf(c) is not { } seat) return false;
            return Admin.Allowed(c, seat.Id, seat.PlayerId, c.Args);
        }
        catch { return false; }
    }

    /// <summary>The seat rule: the command's seat exists, and the world's own seat (0) may order any player character, a player's seat only
    /// characters of its own faction. A throw refuses (Meitou's rule).</summary>
    public static bool SeatOwns(World world, SimCommand command, CharacterId attacker) =>
        world.Players.SeatOf(command) is { } seat && CatsNet.Allows(world, seat.Faction?.Index ?? -1, seat.Id == 0, attacker);
}

/// <summary>Publishes CATS's view at every snapshot (nothing while nobody picks).</summary>
sealed class ViewSource : ISnapshotSource
{
    public object? Publish(World world) => CatsNet.Publish(world);
}

/// <summary>A joined player's side: the snapshot as CATS reads it (made again only when the snapshot changes) and the command path.</summary>
sealed class Remote : ICatsRemote
{
    WorldSnapshot? _last;
    RemoteFrame? _frame;

    public RemoteFrame? Read(object session)
    {
        if (session is not ClientSession cs || cs.CurrentSnapshot is not { } snap) return null;
        if (ReferenceEquals(snap, _last)) return _frame;
        var list = new List<RemoteChar>(snap.Characters.Count);
        foreach (var c in snap.Characters)
            list.Add(new RemoteChar(c.Id, c.Position, c.Yaw, c.Name, c.Faction, c.Body?.Dead ?? false, c.Body?.Unconscious ?? false));
        _frame = new RemoteFrame(snap.Tick, list, snap.Extra<CatsView>());
        _last = snap;
        return _frame;
    }

    public bool Send(object session, SimCommand command)
    {
        if (session is not ClientSession cs) return false;
        cs.Enqueue(command with { Tick = cs.CommandTick });
        return true;
    }
}

public sealed class AdminCodec : ICommandCodec<PzaAdminCommand>
{
    public void Write(BinaryWriter w, PzaAdminCommand c) => PzaAdminCommand.Write(w, c);
    public PzaAdminCommand Read(BinaryReader r, long tick) => PzaAdminCommand.Read(r, tick);
}

static class Ids
{
    public static void Write(BinaryWriter w, CharacterId id) { w.Write(id.Slot); w.Write(id.Generation); }
    public static CharacterId Read(BinaryReader r) => new(r.ReadInt32(), r.ReadInt32());
}

/// <summary>A plan: version, attacker, target, then the calls as part indices (CatsCore.Parts), at most CatsCore.MaxCalls.</summary>
public sealed class PlanCodec : ICommandCodec<CatsPlan>
{
    public void Write(BinaryWriter w, CatsPlan c)
    {
        w.Write(CatsView.Version);
        Ids.Write(w, c.Attacker);
        Ids.Write(w, c.Target);
        var idx = c.Calls.Select(PartIndex).Where(i => i >= 0).Take(CatsCore.MaxCalls).ToList();
        w.Write((byte)idx.Count);
        foreach (var i in idx) w.Write((byte)i);
    }

    public CatsPlan Read(BinaryReader r, long tick)
    {
        if (r.ReadByte() != CatsView.Version) throw new InvalidDataException("pza.cats:plan of another version");
        var a = Ids.Read(r);
        var t = Ids.Read(r);
        int n = Math.Min((int)r.ReadByte(), CatsCore.MaxCalls);
        var calls = new List<string>(n);
        for (int i = 0; i < n; i++)
        {
            int p = r.ReadByte();
            if (p < CatsCore.Parts.Length) calls.Add(CatsCore.Parts[p].Name);
        }
        return new CatsPlan(a, t, [.. calls]) { Tick = tick };
    }

    public static int PartIndex(string name)
    {
        var known = CatsCore.PartName(name);
        for (int i = 0; i < CatsCore.Parts.Length; i++) if (CatsCore.Parts[i].Name == known) return i;
        return -1;
    }
}

/// <summary>An aim: version, attacker, target, the part's index (255: clear), sticky.</summary>
public sealed class AimCodec : ICommandCodec<CatsAim>
{
    public void Write(BinaryWriter w, CatsAim c)
    {
        w.Write(CatsView.Version);
        Ids.Write(w, c.Attacker);
        Ids.Write(w, c.Target);
        int i = c.Part.Length == 0 ? -1 : PlanCodec.PartIndex(c.Part);
        w.Write((byte)(i < 0 ? 255 : i));
        w.Write(c.Sticky);
    }

    public CatsAim Read(BinaryReader r, long tick)
    {
        if (r.ReadByte() != CatsView.Version) throw new InvalidDataException("pza.cats:aim of another version");
        var a = Ids.Read(r);
        var t = Ids.Read(r);
        int p = r.ReadByte();
        bool sticky = r.ReadBoolean();
        return new CatsAim(a, t, p < CatsCore.Parts.Length ? CatsCore.Parts[p].Name : "", sticky) { Tick = tick };
    }
}

public sealed class PickCodec : ICommandCodec<CatsPick>
{
    public void Write(BinaryWriter w, CatsPick c) { w.Write(CatsView.Version); Ids.Write(w, c.Attacker); Ids.Write(w, c.Target); }

    public CatsPick Read(BinaryReader r, long tick)
    {
        if (r.ReadByte() != CatsView.Version) throw new InvalidDataException("pza.cats:pick of another version");
        return new CatsPick(Ids.Read(r), Ids.Read(r)) { Tick = tick };
    }
}

/// <summary>The view: version, entries (at most CatsNet.MaxPicks), each with its parts; floats as they are (a few hundred bytes at most).</summary>
public sealed class ViewCodec : ISnapshotExtraCodec<CatsView>
{
    public void Write(BinaryWriter w, CatsView v)
    {
        w.Write(CatsView.Version);
        int n = Math.Min(v.Entries.Length, CatsNet.MaxPicks);
        w.Write((byte)n);
        for (int i = 0; i < n; i++)
        {
            var e = v.Entries[i];
            Ids.Write(w, e.Attacker);
            Ids.Write(w, e.Target);
            w.Write(e.Down);
            w.Write(e.Health); w.Write(e.Focus); w.Write(e.FocusMax); w.Write(e.Floor);
            int m = Math.Min(e.Parts.Length, CatsCore.Parts.Length);
            w.Write((byte)m);
            for (int j = 0; j < m; j++)
            {
                var p = e.Parts[j];
                w.Write(p.Part); w.Write(p.Chance); w.Write(p.Cost); w.Write(p.Q); w.Write(p.Luck);
            }
        }
    }

    public CatsView Read(BinaryReader r)
    {
        if (r.ReadByte() != CatsView.Version) return new CatsView([]);
        int n = Math.Min((int)r.ReadByte(), CatsNet.MaxPicks);
        var entries = new CatsViewEntry[n];
        for (int i = 0; i < n; i++)
        {
            var a = Ids.Read(r);
            var t = Ids.Read(r);
            bool down = r.ReadBoolean();
            float health = r.ReadSingle(), focus = r.ReadSingle(), max = r.ReadSingle(), floor = r.ReadSingle();
            int m = Math.Min((int)r.ReadByte(), CatsCore.Parts.Length);
            var parts = new CatsViewPart[m];
            for (int j = 0; j < m; j++) parts[j] = new CatsViewPart(r.ReadByte(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            entries[i] = new CatsViewEntry(a, t, down, health, focus, max, floor, parts);
        }
        return new CatsView(entries);
    }
}
