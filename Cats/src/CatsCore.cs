// PZA's CATS (Combat Assisted Targeting System) for Meitou. Author: PZA. Licence: GPLv3 or later.
// The pure rules (no game types), shared by the game code, the offline check and the fuzz harness.
//   Proof      the test rule, read from pza.cats.proof.json in the mod folder (step 2): "the player's characters' next swings are called
//              shots, in this order": {"attacker": "player"|"any", "calls": ["Head", "Right Leg", ...]}. Off (null) when the file is
//              missing, broken or names no known part. Never shipped switched on.
//   SwingQueue one attacker's queued calls. The first blow it throws locks the target; every new swing (a new attack sequence) at that
//              target takes the next call, and every blow of that swing (a combo) uses it. A swing that lands nothing (blocked, dodged,
//              missed) still spends its call: the queue is a list of swings, not of hits. Blows at anyone else are never called.
//   Called     whether a landed blow may be forced onto its call: a low strike cannot reach the head or the arms (Meitou's own rule), so
//              that blow is left to the game's roll. A part that is gone or a stump is left to Meitou itself (its forced part falls back
//              to the roll), checked afterwards (Judge).
using System.Text.Json;

namespace PZA.Cats.Meitou;

public static class CatsCore
{
    /// <summary>The seven parts a person has (Meitou's LOCATIONAL_DAMAGE names, case-insensitive), with whether a low strike can reach them.</summary>
    public static readonly (string Name, bool HighOnly)[] Parts =
    [
        ("Head", true), ("Chest", false), ("Stomach", false), ("Left Arm", true), ("Right Arm", true), ("Left Leg", false), ("Right Leg", false),
    ];

    /// <summary>The known part name for <paramref name="name"/> (trimmed, any case), or null.</summary>
    public static string? PartName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        string n = name.Trim();
        foreach (var p in Parts)
            if (string.Equals(p.Name, n, StringComparison.OrdinalIgnoreCase)) return p.Name;
        return null;
    }

    /// <summary>Whether a call for <paramref name="part"/> may be forced on a blow with this <paramref name="lowStrike"/> flag.</summary>
    public static bool Reachable(string part, bool lowStrike)
    {
        foreach (var p in Parts)
            if (p.Name == part) return !(lowStrike && p.HighOnly);
        return false;
    }

    /// <summary>The test rule: <see cref="Calls"/> in order for each attacker (the player's characters, or <see cref="AnyAttacker"/>).</summary>
    public sealed record Proof(IReadOnlyList<string> Calls, bool AnyAttacker)
    {
        public bool Equals(Proof? other) => other is not null && AnyAttacker == other.AnyAttacker && Calls.SequenceEqual(other.Calls);
        public override int GetHashCode() => HashCode.Combine(AnyAttacker, Calls.Count);
        public override string ToString() => $"{(AnyAttacker ? "any" : "player")}: {string.Join(", ", Calls)}";
    }

    /// <summary>Most calls a proof may queue per attacker.</summary>
    public const int MaxCalls = 64;

    /// <summary>The proof file's text. Null (off) for anything that is not a JSON object with a "calls" array naming at least one known
    /// part; unknown entries are skipped, at most <see cref="MaxCalls"/> are kept; "attacker" other than "any" is the player. Never throws.</summary>
    public static Proof? ParseProof(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 8192) return null;
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, MaxDepth = 8 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("calls", out var c) || c.ValueKind != JsonValueKind.Array) return null;
            var calls = new List<string>();
            foreach (var e in c.EnumerateArray())
            {
                if (calls.Count >= MaxCalls) break;
                if (e.ValueKind == JsonValueKind.String && PartName(e.GetString()) is { } p) calls.Add(p);
            }
            if (calls.Count == 0) return null;
            bool any = root.TryGetProperty("attacker", out var a) && a.ValueKind == JsonValueKind.String
                       && string.Equals(a.GetString()?.Trim(), "any", StringComparison.OrdinalIgnoreCase);
            return new Proof(calls, any);
        }
        catch (Exception e) when (e is JsonException or ArgumentException)   // ArgumentException: invalid UTF-16 (lone surrogates); found by core.proof
        {
            return null;
        }
    }

    /// <summary>Whether the proof file wants the cinematic shots (anything but "camera": false). Never throws.</summary>
    public static bool CameraWanted(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 8192) return true;
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, MaxDepth = 8 });
            return !(doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("camera", out var c) && c.ValueKind == JsonValueKind.False);
        }
        catch (Exception e) when (e is JsonException or ArgumentException)
        {
            return true;
        }
    }

    /// <summary>Mercy (the proof file's "mercy": true): no follow-up blows on a downed target. Off unless the file says true. Never throws.</summary>
    public static bool MercyWanted(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 8192) return false;
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, MaxDepth = 8 });
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("mercy", out var m) && m.ValueKind == JsonValueKind.True;
        }
        catch (Exception e) when (e is JsonException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>TEST ONLY: the proof file's "luck" multiplier for the lucky-strike chance (1 when missing; 0..100). Never throws.</summary>
    public static float LuckScale(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 8192) return 1;
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, MaxDepth = 8 });
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("luck", out var l) && l.ValueKind == JsonValueKind.Number
                && l.TryGetDouble(out double v) && double.IsFinite(v))
                return (float)Math.Clamp(v, 0, 100);
            return 1;
        }
        catch (Exception e) when (e is JsonException or ArgumentException)
        {
            return 1;
        }
    }

    /// <summary>How one queued swing ended.</summary>
    public enum SwingResult { Landed, NotLanded }

    /// <summary>One attacker's queue (see the file header). Pure: the game code feeds it blows and landings.</summary>
    public sealed class SwingQueue(IEnumerable<string> calls)
    {
        readonly Queue<string> _calls = new(calls);
        public ulong Target { get; private set; }
        public bool Locked { get; private set; }
        public int OpenSeq { get; private set; } = int.MinValue;
        /// <summary>The call of the swing now open, or null (no swing open, or the queue ran out before it).</summary>
        public string? Open { get; private set; }
        bool _openLanded;
        public List<(string Part, SwingResult Result)> Done { get; } = [];
        public int Left => _calls.Count;
        /// <summary>The call the next swing will take (null: none left).</summary>
        public string? Next => _calls.Count > 0 ? _calls.Peek() : null;

        /// <summary>A plan from the overlay names its target before the first blow: only blows at it are called.</summary>
        public void LockOn(ulong target)
        {
            if (Locked) return;
            Locked = true;
            Target = target;
        }
        public bool Finished => !Locked ? _calls.Count == 0 : Open is null && _calls.Count == 0;

        /// <summary>A blow of swing <paramref name="seq"/> at <paramref name="target"/> is about to resolve; returns its call, or null.</summary>
        public string? Blow(ulong target, int seq)
        {
            if (!Locked)
            {
                if (_calls.Count == 0) return null;
                Locked = true;
                Target = target;
            }
            if (target != Target) return null;   // someone else: never called
            if (seq != OpenSeq)
            {
                Close();
                OpenSeq = seq;
                Open = _calls.Count > 0 ? _calls.Dequeue() : null;
            }
            return Open;
        }

        /// <summary>A blow of swing <paramref name="seq"/> at <paramref name="target"/> landed (the game picked a part for it): counts only for
        /// the open swing itself (a blow at another target never marks ours; found by core.queue).</summary>
        public void Landed(ulong target, int seq)
        {
            if (Open is not null && Locked && target == Target && seq == OpenSeq) _openLanded = true;
        }

        /// <summary>Ends the open swing (a new swing started, or the fight is over).</summary>
        public void Close()
        {
            if (Open is not null) Done.Add((Open, _openLanded ? SwingResult.Landed : SwingResult.NotLanded));
            Open = null;
            _openLanded = false;
        }
    }

    /// <summary>The part to force for a landed blow, or null to leave it to the game's roll.</summary>
    public static string? Called(string? open, bool lowStrike) => open is not null && Reachable(open, lowStrike) ? open : null;

    /// <summary>How a forced call ended: the forced part is the one the game picked (Served), or another part (FellBack: the part was
    /// gone or a stump, or another mod picked first).</summary>
    public enum Outcome { Served, FellBack }

    public static Outcome Judge(string wanted, string? pickedName) =>
        pickedName is not null && string.Equals(wanted, pickedName, StringComparison.OrdinalIgnoreCase) ? Outcome.Served : Outcome.FellBack;
}
