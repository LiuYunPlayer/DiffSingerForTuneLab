using System;
using System.Collections.Generic;
using System.Linq;

namespace DiffSingerForTuneLab;

// 说话人混合叠层（零 SDK 依赖，有单测）：part 级时间轴画布的值模型，画布与合成共用。
//   Speakers = 混入的音色（suffix），自下而上叠放；原音色不在表里，它的权重 = 每一时刻 1 − 各层之和（叠层最上面剩下的空间）。
//   Columns = 共享的时间列（局部 tick 升序）：每列给每层一个厚度（权重），所以每条线在同一组 x 上有点、两列之间按同一个比例线性插值，
//   线与线永不交叉（层厚度非负 ⇔ 线有序）。首列之前、末列之后持平；没有列 = 各层恒为 0（全是原音色）。
//   每列的厚度已规整：各自 ≥ 0、和 ≤ 1，所以合成时总和不会超出、不用再归一。
public sealed record SpeakerMixStack(IReadOnlyList<string> Speakers, IReadOnlyList<SpeakerMixColumn> Columns)
{
    public static readonly SpeakerMixStack Empty = new([], []);

    // 某一时刻（局部 tick）各层的权重（与 Speakers 同序）。
    public double[] WeightsAt(double tick)
    {
        var result = new double[Speakers.Count];
        if (Columns.Count == 0)
            return result;
        int right = 0;
        while (right < Columns.Count && Columns[right].Tick <= tick)
            right++;
        if (right == 0)
            return Copy(Columns[0], result);
        if (right == Columns.Count)
            return Copy(Columns[^1], result);
        var a = Columns[right - 1];
        var b = Columns[right];
        double s = b.Tick > a.Tick ? (tick - a.Tick) / (b.Tick - a.Tick) : 0;
        for (int i = 0; i < result.Length; i++)
            result[i] = a.WeightAt(i) + (b.WeightAt(i) - a.WeightAt(i)) * s;
        return result;
    }

    static double[] Copy(SpeakerMixColumn column, double[] result)
    {
        for (int i = 0; i < result.Length; i++)
            result[i] = column.WeightAt(i);
        return result;
    }

    // 一列里第 i 条线（第 i 层的顶边）的高度 = 自下而上的累积和；Boundaries(w)[n-1] 即混入的总量。
    public static double[] Boundaries(IReadOnlyList<double> weights)
    {
        var b = new double[weights.Count];
        double sum = 0;
        for (int i = 0; i < b.Length; i++)
            b[i] = sum += weights[i];
        return b;
    }

    public static double[] WeightsFromBoundaries(IReadOnlyList<double> boundaries)
    {
        var w = new double[boundaries.Count];
        double below = 0;
        for (int i = 0; i < w.Length; i++)
        {
            w[i] = Math.Max(0, boundaries[i] - below);
            below = Math.Max(below, boundaries[i]);
        }
        return w;
    }

    // 拖第 i 条线到 v：先挤占上面那层（只动这一条线），碰到相邻的线就推着它一起走——每次都从按下时的线位置 start 算起，
    //   所以往回拖时被推开的线会回到原处。结果夹在 [0, 1] 内、保持有序。
    public static double[] DragBoundary(IReadOnlyList<double> start, int index, double v)
    {
        var b = start.ToArray();
        v = Math.Clamp(v, 0, 1);
        b[index] = v;
        for (int j = index + 1; j < b.Length; j++)
            b[j] = Math.Max(b[j], v);
        for (int j = index - 1; j >= 0; j--)
            b[j] = Math.Min(b[j], v);
        return b;
    }

    // 规整一列的厚度：非有限 / 负数当 0，和超过 1 时按比例缩回 1。
    public static double[] Normalize(IReadOnlyList<double> weights)
    {
        var w = weights.Select(x => double.IsFinite(x) ? Math.Max(0, x) : 0).ToArray();
        double sum = w.Sum();
        if (sum > 1)
            for (int i = 0; i < w.Length; i++)
                w[i] /= sum;
        return w;
    }

    // 插一列：取该时刻现有的值，曲线形状不变。返回新列的下标。
    public SpeakerMixStack InsertColumn(double tick, out int index)
    {
        var columns = Columns.ToList();
        index = columns.FindIndex(c => c.Tick > tick);
        if (index < 0)
            index = columns.Count;
        columns.Insert(index, new SpeakerMixColumn(tick, WeightsAt(tick)));
        return this with { Columns = columns };
    }

    public SpeakerMixStack ReplaceColumn(int index, SpeakerMixColumn column)
    {
        var columns = Columns.ToList();
        columns[index] = column;
        return this with { Columns = columns };
    }

    public SpeakerMixStack RemoveColumn(int index)
    {
        var columns = Columns.ToList();
        columns.RemoveAt(index);
        return this with { Columns = columns };
    }

    // 加一个音色：放在最下面、厚度 0——上面各条线的位置都不变。
    public SpeakerMixStack AddSpeakerAtBottom(string suffix)
        => new([suffix, .. Speakers], Columns.Select(c => new SpeakerMixColumn(c.Tick, [0, .. Pad(c.Weights, Speakers.Count)])).ToList());

    // 删一个音色：抽掉这一层，上面的线落下来，它的份额还给原音色。
    public SpeakerMixStack RemoveSpeaker(int index)
        => new(Speakers.Where((_, i) => i != index).ToList(),
            Columns.Select(c => new SpeakerMixColumn(c.Tick, Pad(c.Weights, Speakers.Count).Where((_, i) => i != index).ToArray())).ToList());

    static double[] Pad(IReadOnlyList<double> weights, int count)
    {
        var w = new double[count];
        for (int i = 0; i < count && i < weights.Count; i++)
            w[i] = weights[i];
        return w;
    }

    // 由逐帧采样建叠层（换算旧数据用：旧曲线是各自的 Hermite 插值，只能按帧采样再转）。ticks 升序，samples[k] = 第 k 帧各层的权重
    //   （先规整）。按折线简化（Douglas–Peucker）只留关键帧作列：任一帧、任一层，相对留下的列线性插值的偏差都不超过 tolerance。
    //   整段都一样（含全 0）时只留一列。
    public static SpeakerMixStack FromSamples(IReadOnlyList<string> speakers, IReadOnlyList<double> ticks,
        IReadOnlyList<IReadOnlyList<double>> samples, double tolerance)
    {
        int n = Math.Min(ticks.Count, samples.Count);
        if (n == 0)
            return new(speakers, []);
        var w = Enumerable.Range(0, n).Select(k => Normalize(Pad(samples[k], speakers.Count))).ToArray();
        var keep = new bool[n];
        keep[0] = keep[n - 1] = true;
        var pending = new Stack<(int A, int B)>();
        pending.Push((0, n - 1));
        while (pending.Count > 0)
        {
            var (a, b) = pending.Pop();
            int worst = -1;
            double worstDev = tolerance;
            for (int k = a + 1; k < b; k++)
            {
                double s = ticks[b] > ticks[a] ? (ticks[k] - ticks[a]) / (ticks[b] - ticks[a]) : 0;
                for (int i = 0; i < speakers.Count; i++)
                {
                    double dev = Math.Abs(w[k][i] - (w[a][i] + (w[b][i] - w[a][i]) * s));
                    if (dev > worstDev)
                    {
                        worst = k;
                        worstDev = dev;
                    }
                }
            }
            if (worst < 0)
                continue;
            keep[worst] = true;
            pending.Push((a, worst));
            pending.Push((worst, b));
        }
        var columns = Enumerable.Range(0, n).Where(k => keep[k]).Select(k => new SpeakerMixColumn(ticks[k], w[k])).ToList();
        if (columns.Count == 2 && columns[0].Weights.SequenceEqual(columns[1].Weights))
            columns.RemoveAt(1);
        return new(speakers, columns);
    }

    // 某一列改动后，曲线上会变的 tick 范围 = 它左右相邻两列之间（两列之间线性插值）。首列 / 末列的外延持平到无穷，返回 null = 整条。
    public static (double Start, double End)? AffectedSpan(IReadOnlyList<SpeakerMixColumn> columns, int index)
    {
        if (index <= 0 || index >= columns.Count - 1)
            return null;
        return (columns[index - 1].Tick, columns[index + 1].Tick);
    }
}

// 一列：局部 tick + 每层厚度（与 Speakers 同序；缺的层按 0）。
public sealed record SpeakerMixColumn(double Tick, IReadOnlyList<double> Weights)
{
    public double WeightAt(int i) => i < Weights.Count ? Weights[i] : 0;

    public bool Equals(SpeakerMixColumn? other)
        => other is not null && Tick.Equals(other.Tick) && Weights.SequenceEqual(other.Weights);

    public override int GetHashCode() => HashCode.Combine(Tick, Weights.Count);
}
