using System;
using System.Collections.Generic;
using System.Linq;

namespace DiffSingerForTuneLab;

// 混合叠层（零 SDK 依赖，有单测）：说话人混合（part 级，层 = 音色 suffix、位置 = 局部 tick）与音素混合（音素级，层 = 目标音素、
//   位置 = 音素内相对位置 0..1）共用的值模型，画布与合成同用。
//   Layers = 混入的成分，自下而上叠放；原成分（原音色 / 原音素）不在表里，它的权重 = 每一时刻 1 − 各层之和（叠层最上面剩下的空间）。
//   Columns = 共享的列（位置升序）：每列给每层一个厚度（权重），所以每条线在同一组位置上有点、两列之间按同一个比例线性插值，
//   线与线永不交叉（层厚度非负 ⇔ 线有序）。首列之前、末列之后持平；没有列 = 各层恒为 0（全是原成分）。
//   每列的厚度已规整：各自 ≥ 0、和 ≤ 1，所以合成时总和不会超出、不用再归一。
public sealed record MixStack<T>(IReadOnlyList<T> Layers, IReadOnlyList<MixColumn> Columns)
{
    // 某一位置各层的权重（与 Layers 同序）。
    public double[] WeightsAt(double pos) => MixStack.WeightsAt(Columns, Layers.Count, pos);

    // 插一列：取该位置现有的值，曲线形状不变。返回新列的下标。
    public MixStack<T> InsertColumn(double pos, out int index)
    {
        var columns = Columns.ToList();
        index = columns.FindIndex(c => c.Pos > pos);
        if (index < 0)
            index = columns.Count;
        columns.Insert(index, new MixColumn(pos, WeightsAt(pos)));
        return this with { Columns = columns };
    }

    public MixStack<T> ReplaceColumn(int index, MixColumn column)
    {
        var columns = Columns.ToList();
        columns[index] = column;
        return this with { Columns = columns };
    }

    public MixStack<T> RemoveColumn(int index)
    {
        var columns = Columns.ToList();
        columns.RemoveAt(index);
        return this with { Columns = columns };
    }

    // 加一层：放在最下面、厚度 0——上面各条线的位置都不变。
    public MixStack<T> AddLayerAtBottom(T layer)
        => new([layer, .. Layers], Columns.Select(c => new MixColumn(c.Pos, [0, .. MixStack.Pad(c.Weights, Layers.Count)])).ToList());

    // 删一层：抽掉这一层，上面的线落下来，它的份额还给原成分。
    public MixStack<T> RemoveLayer(int index)
        => new(Layers.Where((_, i) => i != index).ToList(),
            Columns.Select(c => new MixColumn(c.Pos, MixStack.Pad(c.Weights, Layers.Count).Where((_, i) => i != index).ToArray())).ToList());

    // 换掉一层的身份（如改目标音素），厚度不动。
    public MixStack<T> ReplaceLayer(int index, T layer)
        => this with { Layers = Layers.Select((l, i) => i == index ? layer : l).ToList() };

    public bool Equals(MixStack<T>? other)
        => other is not null && Layers.SequenceEqual(other.Layers) && Columns.SequenceEqual(other.Columns);

    public override int GetHashCode() => HashCode.Combine(Layers.Count, Columns.Count);
}

// 一列：位置 + 每层厚度（与 Layers 同序；缺的层按 0）。
public sealed record MixColumn(double Pos, IReadOnlyList<double> Weights)
{
    public double WeightAt(int i) => i < Weights.Count ? Weights[i] : 0;

    public bool Equals(MixColumn? other)
        => other is not null && Pos.Equals(other.Pos) && Weights.SequenceEqual(other.Weights);

    public override int GetHashCode() => HashCode.Combine(Pos, Weights.Count);
}

public static class MixStack
{
    // 列间线性插值、两端持平；count = 层数。合成侧拿到的只是列（不带层身份）时直接用它。
    public static double[] WeightsAt(IReadOnlyList<MixColumn> columns, int count, double pos)
    {
        var result = new double[count];
        if (columns.Count == 0)
            return result;
        int right = 0;
        while (right < columns.Count && columns[right].Pos <= pos)
            right++;
        if (right == 0)
            return Copy(columns[0], result);
        if (right == columns.Count)
            return Copy(columns[^1], result);
        var a = columns[right - 1];
        var b = columns[right];
        double s = b.Pos > a.Pos ? (pos - a.Pos) / (b.Pos - a.Pos) : 0;
        for (int i = 0; i < result.Length; i++)
            result[i] = a.WeightAt(i) + (b.WeightAt(i) - a.WeightAt(i)) * s;
        return result;
    }

    static double[] Copy(MixColumn column, double[] result)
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

    internal static double[] Pad(IReadOnlyList<double> weights, int count)
    {
        var w = new double[count];
        for (int i = 0; i < count && i < weights.Count; i++)
            w[i] = weights[i];
        return w;
    }

    // 由逐帧采样建叠层（换算旧数据用：旧曲线是各自的 Hermite 插值，只能按帧采样再转）。positions 升序，samples[k] = 第 k 帧各层的
    //   权重（先规整）。按折线简化（Douglas–Peucker）只留关键帧作列：任一帧、任一层，相对留下的列线性插值的偏差都不超过 tolerance。
    //   整段都一样（含全 0）时只留一列。
    public static MixStack<T> FromSamples<T>(IReadOnlyList<T> layers, IReadOnlyList<double> positions,
        IReadOnlyList<IReadOnlyList<double>> samples, double tolerance)
    {
        int n = Math.Min(positions.Count, samples.Count);
        if (n == 0)
            return new(layers, []);
        var w = Enumerable.Range(0, n).Select(k => Normalize(Pad(samples[k], layers.Count))).ToArray();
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
                double s = positions[b] > positions[a] ? (positions[k] - positions[a]) / (positions[b] - positions[a]) : 0;
                for (int i = 0; i < layers.Count; i++)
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
        var columns = Enumerable.Range(0, n).Where(k => keep[k]).Select(k => new MixColumn(positions[k], w[k])).ToList();
        if (columns.Count == 2 && columns[0].Weights.SequenceEqual(columns[1].Weights))
            columns.RemoveAt(1);
        return new(layers, columns);
    }

    // 某一列改动后，曲线上会变的范围 = 它左右相邻两列之间（两列之间线性插值）。首列 / 末列的外延持平到无穷，返回 null = 整条。
    public static (double Start, double End)? AffectedSpan(IReadOnlyList<MixColumn> columns, int index)
    {
        if (index <= 0 || index >= columns.Count - 1)
            return null;
        return (columns[index - 1].Pos, columns[index + 1].Pos);
    }
}
