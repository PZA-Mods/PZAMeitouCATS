// PZA's CATS for Meitou. Author: PZA. Licence: GPLv3 or later.
// The mod's log (ModContext.Log) and rule counters: every rule counts when it fires (a rule that never logs is a failed test).
using System.Text;

namespace PZA.Cats.Meitou;

public static class Counters
{
    static readonly Dictionary<string, long> Counts = new(StringComparer.Ordinal);
    static readonly Dictionary<string, long> Reported = new(StringComparer.Ordinal);
    static readonly object Gate = new();

    public static void Add(string rule)
    {
        lock (Gate) Counts[rule] = Counts.GetValueOrDefault(rule) + 1;
    }

    public static long Get(string rule)
    {
        lock (Gate) return Counts.GetValueOrDefault(rule);
    }

    /// <summary>"rule=total" for every rule (the admin status; reports nothing as read).</summary>
    public static string Dump()
    {
        lock (Gate) return string.Join(" ", Counts.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value));
    }

    public static void Reset()
    {
        lock (Gate) { Counts.Clear(); Reported.Clear(); }
    }

    /// <summary>"rule=total(+new)" for each rule that fired since the last call; null when none did.</summary>
    public static string? Changes()
    {
        lock (Gate)
        {
            var sb = new StringBuilder();
            foreach (var (rule, n) in Counts.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                long before = Reported.GetValueOrDefault(rule);
                if (n == before) continue;
                sb.Append(sb.Length == 0 ? "" : " ").Append(rule).Append('=').Append(n).Append("(+").Append(n - before).Append(')');
                Reported[rule] = n;
            }
            return sb.Length == 0 ? null : sb.ToString();
        }
    }
}

public static class Log
{
    public static Action<string> Sink = _ => { };

    public static void Line(string text) => Sink("PZA's CATS: " + text);
}
