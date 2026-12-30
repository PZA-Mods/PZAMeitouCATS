// PZA's CATS for Meitou. Author: PZA. Licence: GPLv3 or later.
// The in-world overlay's pure rules (no game types; the offline check and the fuzz harness drive them):
//   Anchor     where each part's label is pinned on a standing body (world units: 10 per metre), from the character's
//              position and heading. A first proof: body proportions, not the drawn bones (the live-bone version is the next step).
//   Layout     the labels beside their anchors, the left column to the left of the body, the right column to the right, the head above;
//              pushed apart so no two labels overlap, kept on screen.
//   Plan       what the player is picking: a selected part and the queued calls (at most MaxPlan). A click on a part selects it; a click
//              on the part already selected queues it. Undo takes the last call back.
//   Nearest    the character nearest the pointer on screen, within a radius.
using System.Numerics;

namespace PZA.Cats.Meitou;

public static class OverlayCore
{
    /// <summary>Most calls one plan may queue.</summary>
    public const int MaxPlan = 8;

    /// <summary>Melee pick range setting, metres (the user, 2026-11-20: "you shouldn't be able to trigger it from obscenely far away when
    /// you're melee"). 10 m is a first guess: a short charge.</summary>
    public const float MinPickRange = 5, MaxPickRange = 20, DefaultPickRange = 10;

    /// <summary>The pick range in world units (10 per metre) for a setting in metres; out-of-range or broken settings are pulled into 5-20 m.</summary>
    public static float PickRangeUnits(float metres) =>
        (float.IsFinite(metres) ? Math.Min(Math.Max(metres, MinPickRange), MaxPickRange) : DefaultPickRange) * 10;

    /// <summary>May a character <paramref name="distance"/> units away be picked? Within the range, or the one the fighter is already fighting
    /// (wherever it stands). A broken distance is never in reach unless engaged.</summary>
    public static bool InReach(float distance, float rangeUnits, bool engaged) =>
        engaged || (float.IsFinite(distance) && distance >= 0 && distance <= rangeUnits);

    /// <summary>Each part's anchor on a standing person: sideways (+ = the character's right) and height, world units.</summary>
    public static (float Side, float Up) AnchorOf(string part) => part switch
    {
        // measured on a Dust Bandit headless (Meitou 0.22.1, 2026-11-20): the first guess (a person 18 tall) sat about 20% low
        "Head" => (0, 20.2f),
        "Chest" => (0, 15.2f),
        "Stomach" => (0, 12.4f),
        "Left Arm" => (-3.2f, 14.6f),
        "Right Arm" => (3.2f, 14.6f),
        "Left Leg" => (-1.3f, 5.6f),
        "Right Leg" => (1.3f, 5.6f),
        _ => (0, 11),
    };

    /// <summary>The character's right in the world for heading <paramref name="yaw"/> (0 along +Z, turning towards +X; Meitou's convention). Forward is
    /// (sin, 0, cos); right-handed with Y up, so the right is forward x up = (-cos, 0, sin). Seen right headless 2026-11-20 (a bandit facing the camera had his right arm and leg on screen-left).</summary>
    public static Vector3 RightOf(float yaw) => new(-MathF.Cos(yaw), 0, MathF.Sin(yaw));

    /// <summary>A part's anchor in the world.</summary>
    public static Vector3 Anchor(Vector3 position, float yaw, string part)
    {
        var (side, up) = AnchorOf(part);
        if (!float.IsFinite(yaw)) yaw = 0;
        return position + RightOf(yaw) * side + new Vector3(0, up, 0);
    }

    /// <summary>One label's box on screen.</summary>
    public readonly record struct Box(float X, float Y, float W, float H)
    {
        public bool Overlaps(Box o) => X < o.X + o.W && o.X < X + W && Y < o.Y + o.H && o.Y < Y + H;
    }

    /// <summary>The labels' boxes. <paramref name="anchors"/> are the parts' pixels (null: behind the camera, no label); <paramref name="centreX"/>
    /// the body's middle on screen. A label sits to the side its anchor is on (the head above), its near edge <paramref name="gap"/> from the
    /// anchor; boxes in one column are pushed down until none overlap; everything is clamped into the screen. Never throws.</summary>
    public static Box?[] Layout(IReadOnlyList<Vector2?> anchors, float centreX, float w, float h, float gap, float screenW, float screenH)
    {
        var boxes = new Box?[anchors.Count];
        if (!(w > 0) || !(h > 0) || !float.IsFinite(w + h) || !(screenW > w) || !(screenH > h) || !float.IsFinite(screenW + screenH)) return boxes;
        if (!float.IsFinite(gap) || gap < 0) gap = 0;
        if (!float.IsFinite(centreX)) centreX = screenW / 2;
        var left = new List<(int I, float Y, float X)>();
        var right = new List<(int I, float Y, float X)>();
        for (int i = 0; i < anchors.Count; i++)
        {
            if (anchors[i] is not { } a || !float.IsFinite(a.X) || !float.IsFinite(a.Y)) continue;
            float ax = Math.Clamp(a.X, -screenW, 2 * screenW), ay = Math.Clamp(a.Y, -screenH, 2 * screenH);
            if (ax < centreX - 0.5f) left.Add((i, ay - h / 2, ax - gap - w));
            else right.Add((i, ay - h / 2, ax + gap));
        }
        // the two columns never cross: the left one ends at least 4 px before the right one starts (both kept on screen); a screen too
        // narrow for two columns gets one
        const float between = 4;
        if (screenW < 2 * w + between) { left.AddRange(right); right.Clear(); }
        float leftMax = 0;
        bool twoColumns = left.Count > 0 && right.Count > 0;
        // Align each side into a clean vertical column instead of a jagged staircase.
        float leftColX = left.Count > 0 ? left.Min(e => e.X) : 0;
        leftColX = Math.Max(0, Math.Min(leftColX, twoColumns ? screenW - 2 * w - between : screenW - w));
        for (int k = 0; k < left.Count; k++)
        {
            left[k] = (left[k].I, left[k].Y, leftColX);
            leftMax = Math.Max(leftMax, leftColX);
        }
        float rightLo = twoColumns ? leftMax + w + between : 0;
        float rightColX = right.Count > 0 ? right.Max(e => e.X) : rightLo;
        rightColX = Math.Min(Math.Max(rightColX, rightLo), screenW - w);
        for (int k = 0; k < right.Count; k++)
            right[k] = (right[k].I, right[k].Y, rightColX);
        Column(left, boxes, w, h, screenW, screenH);
        Column(right, boxes, w, h, screenW, screenH);
        return boxes;
    }

    static void Column(List<(int I, float Y, float X)> col, Box?[] boxes, float w, float h, float screenW, float screenH)
    {
        if (col.Count == 0) return;
        col.Sort((a, b) => a.Y.CompareTo(b.Y));
        float pad = MathF.Max(8f, h * 0.35f);
        float maxPad = col.Count > 1 ? MathF.Max(2f, (screenH - col.Count * h) / (col.Count - 1)) : pad;
        float spacing = h + MathF.Min(pad, maxPad);
        // the stack's height must fit the screen: start no lower than that allows
        float maxStart = screenH - h - spacing * (col.Count - 1);
        float y = float.NegativeInfinity;
        for (int k = 0; k < col.Count; k++)
        {
            var (i, wantY, x) = col[k];
            float top = Math.Min(wantY, maxStart + spacing * k);   // low enough that the rest of the stack still fits
            top = Math.Max(top, k == 0 ? 0 : y + spacing);         // below the one above, and on screen
            y = top;
            boxes[i] = new Box(x, top, w, h);
        }
    }

    /// <summary>What the player is picking: the selected part (or null) and the queued calls.</summary>
    public sealed class Plan
    {
        readonly List<string> _calls = [];
        public string? Selected { get; private set; }
        public IReadOnlyList<string> Calls => _calls;

        /// <summary>A click on a part: selects it, or queues it when it is selected already. Returns true when a call was queued.</summary>
        public bool Click(string? part)
        {
            if (CatsCore.PartName(part) is not { } p) return false;
            if (Selected != p) { Selected = p; return false; }
            if (_calls.Count >= MaxPlan) return false;
            _calls.Add(p);
            return true;
        }

        /// <summary>Selects a part without queueing it (the pad's D-pad); false for an unknown part.</summary>
        public bool Select(string? part)
        {
            var known = CatsCore.PartName(part);
            if (known is null) return false;
            Selected = known;
            return true;
        }

        /// <summary>Queues the selected part (the pad's A); false when none is selected or the plan is full.</summary>
        public bool QueueSelected() => Selected is { } p && _calls.Count < MaxPlan && Add(p);

        bool Add(string p) { _calls.Add(p); return true; }

        /// <summary>Takes the last call back; false when there was none.</summary>
        public bool Undo()
        {
            if (_calls.Count == 0) return false;
            _calls.RemoveAt(_calls.Count - 1);
            return true;
        }

        /// <summary>The calls to play: the queue, or the selected part alone when nothing is queued (one swing); empty when nothing is picked.</summary>
        public IReadOnlyList<string> ToPlay() => _calls.Count > 0 ? [.. _calls] : Selected is { } p ? [p] : [];

        public void Clear() { _calls.Clear(); Selected = null; }
    }

    /// <summary>The index of the point nearest <paramref name="pointer"/> within <paramref name="radius"/> pixels, or -1.</summary>
    public static int Nearest(Vector2 pointer, IReadOnlyList<Vector2?> points, float radius)
    {
        if (!float.IsFinite(pointer.X) || !float.IsFinite(pointer.Y) || !(radius > 0)) return -1;
        int best = -1;
        float bestD = radius * radius;
        for (int i = 0; i < points.Count; i++)
        {
            if (points[i] is not { } p || !float.IsFinite(p.X) || !float.IsFinite(p.Y)) continue;
            float d = Vector2.DistanceSquared(p, pointer);
            if (d <= bestD) { bestD = d; best = i; }
        }
        return best;
    }

    /// <summary>Does one more call of cost <paramref name="next"/> fit a plan that already costs <paramref name="spent"/>, with
    /// <paramref name="focus"/> Focus now? Broken numbers never fit (except a free call).</summary>
    public static bool Fits(float spent, float next, float focus)
    {
        if (float.IsNaN(next) || float.IsInfinity(next)) return false;
        if (next <= 0) return true;
        if (!float.IsFinite(spent) || !float.IsFinite(focus) || spent < 0) return false;
        return spent + next <= focus + 1e-3f;
    }

    /// <summary>The pad's D-pad between plaques (the user, 2026-11-21: "need joypad to be able to select the body parts too"): from the plaque
    /// of <paramref name="current"/>, the nearest plaque whose centre lies in direction (<paramref name="dx"/>, <paramref name="dy"/>) on screen
    /// (y down), within 60 degrees of it, nearer along the direction counting more than across it. Null current: Chest if shown, else the first
    /// plaque. Returns the current part when nothing lies that way; null when there are no plaques. Never throws.</summary>
    public static string? StepPart(IReadOnlyList<(string Part, Box Box)> plaques, string? current, int dx, int dy)
    {
        if (plaques.Count == 0) return null;
        int at = -1;
        for (int i = 0; i < plaques.Count; i++) if (plaques[i].Part == current) at = i;
        if (at < 0)
        {
            foreach (var p in plaques) if (p.Part == "Chest") return "Chest";
            return plaques[0].Part;
        }
        if (dx == 0 && dy == 0) return current;
        var dir = Vector2.Normalize(new Vector2(Math.Sign(dx), Math.Sign(dy)));
        var from = Centre(plaques[at].Box);
        string? best = null;
        float bestScore = float.PositiveInfinity;
        for (int i = 0; i < plaques.Count; i++)
        {
            if (i == at) continue;
            var d = Centre(plaques[i].Box) - from;
            if (!float.IsFinite(d.X) || !float.IsFinite(d.Y)) continue;
            float along = Vector2.Dot(d, dir);
            if (!(along > 0)) continue;
            float across = MathF.Abs(d.X * dir.Y - d.Y * dir.X);
            if (across > along * 1.7320508f) continue;   // more than 60 degrees off the direction
            float score = along + 2 * across;
            if (score < bestScore) { bestScore = score; best = plaques[i].Part; }
        }
        return best ?? current;
    }

    static Vector2 Centre(Box b) => new(b.X + b.W / 2, b.Y + b.H / 2);

    /// <summary>The plaque's short name: Head, Chest, Stomach, L arm, R arm, L leg, R leg (the part itself when unknown).</summary>
    public static string ShortName(string part) => part switch
    {
        "Left Arm" => "L arm",
        "Right Arm" => "R arm",
        "Left Leg" => "L leg",
        "Right Leg" => "R leg",
        _ => part,
    };

    /// <summary>A label's text: the part and its chance on a landed blow (whole percent), with the call count when it is queued.</summary>
    public static string LabelText(string part, float partChance, int queued)
    {
        int pct = float.IsFinite(partChance) ? (int)MathF.Round(Math.Clamp(partChance, 0, 1) * 100) : 0;
        return queued > 0 ? $"{part} {pct}%  x{queued}" : $"{part} {pct}%";
    }
}
