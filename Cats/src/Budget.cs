// PZA's CATS for Meitou. Author: PZA. Licence: GPLv3 or later.
// The Focus budget, the solved precision and the lucky strike (pure, no game types). Solved 2026-11-20 by tools/balance/budget_solver.py
// (exact fight model, nine goals, 3,246 of 34,560 formulas pass; solution-2026-11-20.txt), then tuned with the user: no hard cap, heads by
// choice, gear counts, a lucky strike at every skill, the same rules on limbs (tools/balance/limbs.py).
//   Focus      pool 65 + 50 x (s/100)^0.8; refill 6 + 10 x s/100 a game second while fighting, full after 20 game s out of a fight
//              (s = the average of Perception, Dexterity, Melee Attack and the weapon's own skill)
//   Cost       base by weapon (20 light / fists, 25 hackers / blunt, 30 heavy / polearms, -1 per 10 Strength above 50 for the heavy ones)
//              x part (head 1.5, arms 1.2, else 1) x (1 + Guard k x stacks), k = 0.20 - 0.10 x weapon skill / 100
//   Guard      each call on the same target's same part adds a stack; stacks keep 90% a game second
//   Overdraw   a call beyond the pool still goes in: 15 precision points per 10 Focus short, at most 30 (Focus never below 0;
//              the first headless follow-up ran Focus to -115 and every call to the precision floor, 2026-11-20)
//   Precision  0.25 + 0.50 / (1 + e^(-(attack - defence) / 25)) x the part factor (head 0.75 -> 0.90, arms 0.85 -> 0.95, legs 0.92 -> 0.98
//              with skill 0 -> 100, torso 1); never below 0.02
//   Luck       a landed blow of a called swing on the called head / arm / leg takes it off: (0.008 + 0.04 x (s/100)^1.5) x weapon cut
//              factor x (1 - the armour's cut reduction on that part) x part luck (head 1, arms 1.5, legs 1.25)
namespace PZA.Cats.Meitou;

public static class Budget
{
    public enum Weapon { Light, Medium, Heavy }

    static float Finite(float v, float fallback = 0) => float.IsFinite(v) ? v : fallback;
    static float Skill(float s) => Math.Clamp(Finite(s), 0, 150);

    public static float FocusMax(float s) => 65 + 50 * MathF.Pow(Skill(s) / 100, 0.8f);

    public static float Refill(float s) => 6 + 10 * Skill(s) / 100;

    /// <summary>Multiplier for the Focus refill speed setting: Slow (0.35x), Standard (0.60x), Fast (1.00x).</summary>
    public static float RefillMultiplier(string? setting) => setting?.Trim() switch
    {
        "Slow" => 0.35f,
        "Fast" => 1.00f,
        _ => 0.60f,
    };

    public const float OutOfFightSeconds = 20, GuardKeep = 0.90f, OverdrawPerTen = 0.15f, OverdrawMax = 0.30f, PrecisionFloor = 0.02f;

    public static bool IsHead(string part) => part == "Head";
    public static bool IsArm(string part) => part is "Left Arm" or "Right Arm";
    public static bool IsLeg(string part) => part is "Left Leg" or "Right Leg";

    public static float BaseCost(Weapon w, float strength) => w switch
    {
        Weapon.Light => 20,
        Weapon.Medium => 25,
        _ => Math.Max(20, 30 - Math.Max(0, Finite(strength) - 50) / 10),
    };

    public static float PartCost(string part) => IsHead(part) ? 1.5f : IsArm(part) ? 1.2f : 1f;

    public static float GuardK(float weaponSkill) => 0.20f - 0.10f * Skill(weaponSkill) / 100;

    public static float Cost(Weapon w, float strength, string part, float weaponSkill, float stacks) =>
        BaseCost(w, strength) * PartCost(part) * (1 + GuardK(weaponSkill) * Math.Max(0, Finite(stacks)));

    public static float PartFactor(string part, float skill)
    {
        float t = Math.Min(Skill(skill), 100) / 100;   // stops at the master level: a part is never easier than the body (found by core.budget)
        if (IsHead(part)) return 0.75f + 0.15f * t;
        if (IsArm(part)) return 0.85f + 0.10f * t;
        if (IsLeg(part)) return 0.92f + 0.06f * t;
        return 1;
    }

    public static float BodyPrecision(float attack, float defence)
    {
        float gap = Finite(attack) - Finite(defence);
        return 0.25f + 0.50f / (1 + MathF.Exp(-Math.Clamp(gap, -500, 500) / 25));
    }

    /// <summary>The called part's precision, after the overdraw penalty (<paramref name="shortBy"/> = Focus missing for this call).</summary>
    public static float Precision(float attack, float defence, string part, float weaponSkill, float shortBy) =>
        Math.Max(PrecisionFloor, BodyPrecision(attack, defence) * PartFactor(part, weaponSkill) - Math.Min(OverdrawMax, OverdrawPerTen * Math.Max(0, Finite(shortBy)) / 10));

    /// <summary>Ranged distance falloff multiplier on precision: 1.0 up to 50% of <paramref name="maxRange"/>, tapering linearly to 0.50 at max range and 0.25 at 150%+ range.</summary>
    public static float RangeFactor(float distance, float maxRange)
    {
        if (!float.IsFinite(distance) || !float.IsFinite(maxRange) || maxRange <= 0) return 1f;
        float ratio = Math.Max(0f, distance) / maxRange;
        if (ratio <= 0.5f) return 1f;
        if (ratio <= 1.0f) return 1f - (ratio - 0.5f);           // 1.0 -> 0.50
        return Math.Max(0.25f, 0.50f - (ratio - 1.0f) * 0.50f);  // 0.50 -> 0.25
    }

    public static float PartLuck(string part) => IsHead(part) ? 1f : IsArm(part) ? 1.5f : IsLeg(part) ? 1.25f : 0f;

    /// <summary>The weapon's luck factor from its cut multiplier (Meitou's WeaponStats.CutMultiplier, 1.32 = a Mk III-like reference);
    /// fists 0.25 (a crushing blow rarely takes a part off).</summary>
    public static float CutFactor(float? cutMultiplier) => cutMultiplier is { } c && float.IsFinite(c) ? Math.Clamp(c / 1.32f, 0.2f, 2.5f) : 0.25f;

    public static float Luck(float s, float cutFactor, float armourCut, string part)
    {
        float t = Skill(s) / 100;
        float l = (0.008f + 0.04f * MathF.Pow(t, 1.5f)) * Math.Clamp(Finite(cutFactor), 0, 2.5f) * (1 - Math.Clamp(Finite(armourCut), 0, 1)) * PartLuck(part);
        return Math.Clamp(l, 0, 1);
    }

    /// <summary>One attacker's Focus. Spend never refuses: what is missing is returned (the overdraw).</summary>
    public sealed class Pool(float max)
    {
        public float Max { get; private set; } = Math.Max(1, Finite(max, 65));
        public float Focus { get; private set; } = Math.Max(1, Finite(max, 65));
        public float IdleSeconds { get; private set; }

        public void SetMax(float max)
        {
            Max = Math.Max(1, Finite(max, Max));
            Focus = Math.Min(Focus, Max);
        }

        /// <summary>Spends <paramref name="cost"/>; returns how much was missing (0 when the pool had it). Focus stops at 0 (no debt).</summary>
        public float Spend(float cost)
        {
            cost = Math.Max(0, Finite(cost));
            float shortBy = Math.Max(0, cost - Math.Max(0, Focus));
            Focus = Math.Max(0, Focus - cost);
            return shortBy;
        }

        /// <summary><paramref name="seconds"/> of game time: refills at <paramref name="rate"/> while fighting; full after 20 s out of a fight.</summary>
        public void Pass(float seconds, bool fighting, float rate)
        {
            seconds = Math.Max(0, Finite(seconds));
            if (fighting)
            {
                IdleSeconds = 0;
                Focus = Math.Min(Max, Focus + Math.Max(0, Finite(rate)) * seconds);
            }
            else
            {
                IdleSeconds += seconds;
                if (IdleSeconds >= OutOfFightSeconds) Focus = Max;
            }
        }
    }

    /// <summary>Guard stacks per (target, part), fading 10% a game second. Capped in size.</summary>
    public sealed class GuardBook
    {
        readonly Dictionary<(ulong, string), float> _stacks = [];
        const int Cap = 1024;

        public float Stacks(ulong target, string part) => _stacks.GetValueOrDefault((target, part));

        public void Add(ulong target, string part)
        {
            if (_stacks.Count >= Cap && !_stacks.ContainsKey((target, part))) _stacks.Clear();
            _stacks[(target, part)] = Stacks(target, part) + 1;
        }

        public void Pass(float seconds)
        {
            float keep = MathF.Pow(GuardKeep, Math.Max(0, Finite(seconds)));
            foreach (var k in _stacks.Keys.ToList())
            {
                float v = _stacks[k] * keep;
                if (v < 0.01f) _stacks.Remove(k); else _stacks[k] = v;
            }
        }

        public int Count => _stacks.Count;
    }
}
