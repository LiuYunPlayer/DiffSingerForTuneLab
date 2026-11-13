using System;
using System.Collections.Generic;
using System.Linq;

namespace DiffSingerForTuneLab;

// 重摇的一段：[Start, End) 用 Seed 这个 take（位置的单位由使用方定：画布与存储是局部 tick）。
//   History = 这一段摇过的 take（旧 → 新，不含原 take 0；当前 Seed 非 0 时必在其中），用来在摇过的 take 之间来回切；null = 没有记录。
//   Seed 0 = 原 take：没有历史的不成段（段外本来就是 0）；有历史的照样成段——切回原 take 也记得摇过什么。
public readonly record struct RetakeSpan(double Start, double End, uint Seed, IReadOnlyList<uint>? History = null)
{
    // 可切换的 take：原 take（0）在最前，后面是摇过的。
    public IReadOnlyList<uint> Takes => [0, .. History ?? (Seed != 0 ? [Seed] : [])];

    public bool Equals(RetakeSpan other)
        => Start == other.Start && End == other.End && Seed == other.Seed && RetakeSpans.SameHistory(History, other.History);

    public override int GetHashCode() => HashCode.Combine(Start, End, Seed);
}

// 一条 seed（音高 / 参数 / 音色之一）= 一组互不重叠、按起点排好的段，盖在底子上：段外 = 底子（1.0 的旧种子曲线，没有就是 0 = 原 take）。
//   零 SDK 依赖，有单测。
//   落值规则只有一条：新段先从已有段里挖掉自己那部分（必要时把一段切成两段，两截各带原来的历史），再放进去——整条重摇就是一段盖满全轨。
public static class RetakeSpans
{
    public const int MaxHistory = 20;

    public static bool SameHistory(IReadOnlyList<uint>? a, IReadOnlyList<uint>? b)
        => (a == null || a.Count == 0) ? (b == null || b.Count == 0) : b != null && a.SequenceEqual(b);

    // 把 [start, end) 落成 seed，带上 history（见 RetakeSpan）。seed 0 且没有历史 = 恢复原 take：默认只挖不放（露出底子）；
    //   explicitZero = 放一段显式的 0（盖住底子——底子是 1.0 的旧种子曲线时，恢复原 take 要盖住它）。相邻同值同历史的段并成一段。
    public static List<RetakeSpan> Assign(IReadOnlyList<RetakeSpan> spans, double start, double end, uint seed,
        IReadOnlyList<uint>? history = null, bool explicitZero = false)
    {
        if (!(end > start))
            return spans.ToList();
        var result = new List<RetakeSpan>(spans.Count + 2);
        foreach (var s in spans)
        {
            if (s.End <= start || s.Start >= end)
            {
                result.Add(s);
                continue;
            }
            if (s.Start < start)
                result.Add(s with { End = start });
            if (s.End > end)
                result.Add(s with { Start = end });
        }
        if (seed != 0 || history is { Count: > 0 } || explicitZero)
            result.Add(new RetakeSpan(start, end, seed, history is { Count: > 0 } ? history : null));
        result.Sort((a, b) => a.Start.CompareTo(b.Start));
        return Merge(result);
    }

    // 在 [start, end) 摇一个新 take 时它的历史：落在某一段里面（或正好重合）就接着那一段的历史往后记，否则从头记。至多 MaxHistory 个。
    public static List<uint> HistoryForNewTake(IReadOnlyList<RetakeSpan> spans, double start, double end, uint seed)
    {
        var history = new List<uint>();
        foreach (var s in spans)
            if (s.Start <= start && s.End >= end)
            {
                history.AddRange(s.History ?? (s.Seed != 0 ? [s.Seed] : []));
                break;
            }
        history.Remove(seed);
        history.Add(seed);
        if (history.Count > MaxHistory)
            history.RemoveRange(0, history.Count - MaxHistory);
        return history;
    }

    // 在这一段摇过的 take 之间切换（dir = -1 往前 / +1 往后，原 take 在最前），停在两头。返回切换后的段；已到头 = null。
    public static RetakeSpan? Step(RetakeSpan span, int dir)
    {
        var takes = span.Takes;
        int i = Math.Max(0, IndexOf(takes, span.Seed));
        int j = Math.Clamp(i + dir, 0, takes.Count - 1);
        if (j == i)
            return null;
        return span with { Seed = takes[j], History = span.History ?? (span.Seed != 0 ? [span.Seed] : null) };
    }

    static int IndexOf(IReadOnlyList<uint> list, uint value)
    {
        for (int i = 0; i < list.Count; i++)
            if (list[i] == value)
                return i;
        return -1;
    }

    static List<RetakeSpan> Merge(List<RetakeSpan> sorted)
    {
        var merged = new List<RetakeSpan>(sorted.Count);
        foreach (var s in sorted)
        {
            if (merged.Count > 0 && merged[^1].Seed == s.Seed && SameHistory(merged[^1].History, s.History) && merged[^1].End >= s.Start)
                merged[^1] = merged[^1] with { End = Math.Max(merged[^1].End, s.End) };
            else
                merged.Add(s);
        }
        return merged;
    }

    // 某位置的 seed；不在任何段里 = 0。
    public static uint SeedAt(IReadOnlyList<RetakeSpan> spans, double pos) => CoveredSeed(spans, pos) ?? 0;

    // 某位置所在段的 seed；不在任何段里 = null（合成时露出底子）。
    public static uint? CoveredSeed(IReadOnlyList<RetakeSpan> spans, double pos)
    {
        int lo = 0, hi = spans.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (pos < spans[mid].Start)
                hi = mid - 1;
            else if (pos >= spans[mid].End)
                lo = mid + 1;
            else
                return spans[mid].Seed;
        }
        return null;
    }

    // 与 [start, end) 重叠或贴边的段（挑新 seed 时要和它们拉开颜色）。
    public static IEnumerable<RetakeSpan> Touching(IReadOnlyList<RetakeSpan> spans, double start, double end)
        => spans.Where(s => s.End >= start && s.Start <= end);

    // 逐点取样的 seed → 段（1.0 的种子曲线换算用）：每个取样点管到与相邻点的中点，首尾各外延半步；相邻同值并成一段，0 不成段。
    public static List<RetakeSpan> FromSamples(IReadOnlyList<double> positions, IReadOnlyList<uint> seeds)
    {
        var result = new List<RetakeSpan>();
        int n = Math.Min(positions.Count, seeds.Count);
        if (n == 0)
            return result;
        double Edge(int i)   // 第 i 个点的左缘
        {
            if (i == 0)
                return n > 1 ? positions[0] - (positions[1] - positions[0]) / 2 : positions[0];
            if (i == n)
                return n > 1 ? positions[n - 1] + (positions[n - 1] - positions[n - 2]) / 2 : positions[n - 1];
            return (positions[i - 1] + positions[i]) / 2;
        }
        int runStart = 0;
        for (int i = 1; i <= n; i++)
        {
            if (i < n && seeds[i] == seeds[runStart])
                continue;
            if (seeds[runStart] != 0)
                result.Add(new RetakeSpan(Edge(runStart), Edge(i), seeds[runStart]));
            runStart = i;
        }
        return result;
    }

    // —— 区间（选区用）：按起点排好、重叠或贴边的并成一段 ——

    public static List<(double Start, double End)> Union(IEnumerable<(double Start, double End)> intervals)
    {
        var sorted = intervals.Where(i => i.End > i.Start).OrderBy(i => i.Start).ToList();
        var result = new List<(double Start, double End)>(sorted.Count);
        foreach (var i in sorted)
        {
            if (result.Count > 0 && result[^1].End >= i.Start)
                result[^1] = (result[^1].Start, Math.Max(result[^1].End, i.End));
            else
                result.Add(i);
        }
        return result;
    }

    public static List<(double Start, double End)> Subtract(IEnumerable<(double Start, double End)> intervals, double start, double end)
    {
        var result = new List<(double Start, double End)>();
        foreach (var i in intervals)
        {
            if (i.End <= start || i.Start >= end)
            {
                result.Add(i);
                continue;
            }
            if (i.Start < start)
                result.Add((i.Start, start));
            if (i.End > end)
                result.Add((end, i.End));
        }
        return result;
    }

    // —— 颜色：seed → 色相（同一个 seed 在哪都同色）；挑新 seed 时与邻居拉开色相 ——

    public static double Hue(uint seed)
    {
        ulong x = seed * 0x9E3779B97F4A7C15UL;
        x ^= x >> 29;
        x *= 0xBF58476D1CE4E5B9UL;
        x ^= x >> 32;
        return x % 3600 / 10.0;
    }

    public static double HueDistance(double a, double b)
    {
        double d = Math.Abs(a - b) % 360;
        return Math.Min(d, 360 - d);
    }

    // 随机挑一个非零 seed：不与 avoid 里的重复，色相与它们都至少差 minGap 度；挑不出就取试过的里面差得最多的。
    public static uint PickSeed(Func<uint> next, IReadOnlyCollection<uint> avoid, double minGap = 40)
    {
        var hues = avoid.Where(a => a != 0).Select(Hue).ToList();
        uint best = 0;
        double bestGap = -1;
        for (int attempt = 0; attempt < 64; attempt++)
        {
            uint s = next();
            if (s == 0 || avoid.Contains(s))
                continue;
            double h = Hue(s);
            double gap = hues.Count == 0 ? 360 : hues.Min(a => HueDistance(h, a));
            if (gap >= minGap)
                return s;
            if (gap > bestGap)
            {
                best = s;
                bestGap = gap;
            }
        }
        return best != 0 ? best : 1;
    }
}
