// PZA's CATS for Meitou. Author: PZA. Licence: GPLv3 or later.
// Step 3, the odds (pure, no game types): what the targeting window will show, and what the game code logs next to the counted outcome.
//   LandFloor     the chance a swing lands at least once against a ready defender: 1 - its block (armed) or dodge (unarmed) chance, from
//                 Meitou's own formula (DefenceFormulas, base-game constants). A floor, not exact: a defender that is busy, hit from behind
//                 or not fighting does not defend at all, so the real rate is higher (research doc section 2).
//   Precision     CATS's own rule, shown as such: q = clamp(0.30 + 0.006 x attack skill - 0.003 x the target's defence, 0.10, 0.90) x the
//                 part's factor (head 0.6, arm 0.8, leg 0.9, chest / stomach 1). Rolled once per swing: with q the swing's landed blows go
//                 on the called part, otherwise the game rolls them as usual.
//   PartChance    a landed blow of a called swing ends on the called part with q + (1 - q) x the part's share of the game's own roll
//                 (hit weight x hit-focus multiplier over all parts the blow can reach).
//   Wilson        a 95% interval for a counted rate, for the log's verdict.
namespace PZA.Cats.Meitou;

public static class Odds
{
    public const float QMin = 0.10f, QMax = 0.90f;

    /// <summary>The part factor of the precision rule (1 for an unknown name).</summary>
    public static float PartFactor(string part) => part switch
    {
        "Head" => 0.6f,
        "Left Arm" or "Right Arm" => 0.8f,
        "Left Leg" or "Right Leg" => 0.9f,
        _ => 1f,
    };

    /// <summary>The precision q for a call on <paramref name="part"/>: within [QMin x factor, QMax x factor]; NaN or infinite inputs count as 0.</summary>
    public static float Precision(float attackSkill, float targetDefence, string part)
    {
        float s = float.IsFinite(attackSkill) ? attackSkill : 0, d = float.IsFinite(targetDefence) ? targetDefence : 0;
        float q = Math.Clamp(0.30f + 0.006f * s - 0.003f * d, QMin, QMax);
        return q * PartFactor(part);
    }

    /// <summary>The floor of the chance to land from a block or dodge chance in per cent (clamped to 0..100).</summary>
    public static float LandFloor(float defendPercent) =>
        1f - Math.Clamp(float.IsFinite(defendPercent) ? defendPercent : 0, 0, 100) / 100f;

    /// <summary>The part's share of the game's roll: its weight over the sum (0 when the sum is not positive or the part's weight is not).</summary>
    public static float Share(ReadOnlySpan<float> weights, int part)
    {
        if (part < 0 || part >= weights.Length) return 0;
        float sum = 0;
        foreach (float w in weights) if (float.IsFinite(w) && w > 0) sum += w;
        float own = weights[part];
        return sum > 0 && float.IsFinite(own) && own > 0 ? own / sum : 0;
    }

    /// <summary>The chance a landed blow of a called swing ends on the called part.</summary>
    public static float PartChance(float q, float share)
    {
        q = Math.Clamp(float.IsFinite(q) ? q : 0, 0, 1);
        share = Math.Clamp(float.IsFinite(share) ? share : 0, 0, 1);
        return q + (1 - q) * share;
    }

    /// <summary>Whether a swing's precision roll takes: <paramref name="roll"/> in [0, 1).</summary>
    public static bool Takes(float roll, float q) => roll < q;

    /// <summary>The 95% Wilson interval of <paramref name="k"/> successes in <paramref name="n"/> tries ((0, 1) for n = 0).</summary>
    public static (double Low, double High) Wilson(long k, long n)
    {
        if (n <= 0) return (0, 1);
        k = Math.Clamp(k, 0, n);
        const double z = 1.959964;
        double p = (double)k / n, z2 = z * z, den = 1 + z2 / n;
        double centre = (p + z2 / (2 * n)) / den;
        double half = z * Math.Sqrt(p * (1 - p) / n + z2 / (4.0 * n * n)) / den;
        return (Math.Max(0, centre - half), Math.Min(1, centre + half));
    }
}
