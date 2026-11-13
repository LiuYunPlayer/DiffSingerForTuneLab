using DiffSingerForTuneLab;
using Xunit;

namespace DiffSinger.Tests;

// 混合叠层：共享时间列、线性插值、拖线先挤后推、加删音色不动其它线。
public class MixStackTests
{
    static MixStack<string> Two() => new(["A", "B"],
    [
        new MixColumn(0, [0.2, 0.3]),
        new MixColumn(100, [0.4, 0.1]),
    ]);

    [Fact]
    public void NoColumnsMeansAllOriginal()
    {
        var stack = new MixStack<string>(["A", "B"], []);
        Assert.Equal([0.0, 0.0], stack.WeightsAt(50));
    }

    [Fact]
    public void WeightsInterpolateLinearlyAndHoldAtEnds()
    {
        var stack = Two();
        Assert.Equal([0.2, 0.3], stack.WeightsAt(-50));
        Assert.Equal(0.3, stack.WeightsAt(50)[0], 9);
        Assert.Equal(0.2, stack.WeightsAt(50)[1], 9);
        Assert.Equal([0.4, 0.1], stack.WeightsAt(500));
    }

    [Fact]
    public void BoundariesStayOrderedBetweenColumns()
    {
        var stack = Two();
        for (double t = 0; t <= 100; t += 5)
        {
            var b = MixStack.Boundaries(stack.WeightsAt(t));
            Assert.True(b[0] <= b[1] + 1e-12);
            Assert.True(b[1] <= 1 + 1e-12);
        }
    }

    [Fact]
    public void DragSqueezesThenPushesAndRestoresWhenDraggedBack()
    {
        double[] start = [0.2, 0.5, 0.7];
        Assert.Equal([0.2, 0.6, 0.7], MixStack.DragBoundary(start, 1, 0.6));      // 只挤上面那层
        Assert.Equal([0.2, 0.9, 0.9], MixStack.DragBoundary(start, 1, 0.9));      // 碰到上面的线就推着走
        Assert.Equal([0.1, 0.1, 0.7], MixStack.DragBoundary(start, 1, 0.1));      // 往下同理
        Assert.Equal([0.2, 0.5, 0.7], MixStack.DragBoundary(start, 1, 0.5));      // 拖回原处，被推的线也回去
        Assert.Equal([0.2, 1.0, 1.0], MixStack.DragBoundary(start, 1, 3));        // 夹在 [0, 1]
    }

    [Fact]
    public void WeightsRoundTripThroughBoundaries()
    {
        double[] w = [0.1, 0.25, 0.3];
        var back = MixStack.WeightsFromBoundaries(MixStack.Boundaries(w));
        for (int i = 0; i < w.Length; i++)
            Assert.Equal(w[i], back[i], 9);
    }

    [Fact]
    public void NormalizeClampsNegativesAndScalesOverflow()
    {
        Assert.Equal([0.0, 0.5], MixStack.Normalize([-1, 0.5]));
        var w = MixStack.Normalize([1, 1, double.NaN]);
        Assert.Equal([0.5, 0.5, 0.0], w);
    }

    [Fact]
    public void InsertColumnKeepsShape()
    {
        var stack = Two().InsertColumn(50, out int index);
        Assert.Equal(1, index);
        Assert.Equal(0.3, stack.Columns[1].Weights[0], 9);
        Assert.Equal(Two().WeightsAt(25)[0], stack.WeightsAt(25)[0], 9);   // 插点前后同一时刻的值不变
    }

    [Fact]
    public void AddingAtBottomKeepsOtherLines()
    {
        var before = Two();
        var after = before.AddLayerAtBottom("C");
        Assert.Equal(["C", "A", "B"], after.Layers);
        var b0 = MixStack.Boundaries(before.WeightsAt(30));
        var b1 = MixStack.Boundaries(after.WeightsAt(30));
        Assert.Equal(0, b1[0]);
        Assert.Equal(b0[0], b1[1], 9);
        Assert.Equal(b0[1], b1[2], 9);
    }

    [Fact]
    public void RemovingALayerGivesItsShareBackToOriginal()
    {
        var after = Two().RemoveLayer(0);
        Assert.Equal(["B"], after.Layers);
        Assert.Equal([0.3], after.Columns[0].Weights);
    }

    [Fact]
    public void ReplacingALayerKeepsItsThickness()
    {
        var after = Two().ReplaceLayer(1, "C");
        Assert.Equal(["A", "C"], after.Layers);
        Assert.Equal(Two().Columns, after.Columns);
    }

    [Fact]
    public void StaticWeightsAtMatchesTheStack()
    {
        var stack = Two();
        Assert.Equal(stack.WeightsAt(37), MixStack.WeightsAt(stack.Columns, 2, 37));
        Assert.Equal([0.2, 0.3, 0.0], MixStack.WeightsAt(stack.Columns, 3, -5));   // 多出来的层按 0
    }

    [Fact]
    public void AffectedSpanIsBetweenNeighboursOrWholeAtTheEnds()
    {
        var columns = Two().InsertColumn(50, out _).Columns;
        Assert.Equal((0.0, 100.0), MixStack.AffectedSpan(columns, 1));
        Assert.Null(MixStack.AffectedSpan(columns, 0));
        Assert.Null(MixStack.AffectedSpan(columns, 2));
    }

    // —— 由逐帧采样换算（旧数据转换）——

    [Fact]
    public void ConstantSamplesCollapseToOneColumn()
    {
        var ticks = Enumerable.Range(0, 50).Select(k => k * 10.0).ToArray();
        var samples = ticks.Select(_ => (IReadOnlyList<double>)[0.2, 0.0]).ToArray();
        var stack = MixStack.FromSamples(["A", "B"], ticks, samples, 0.005);
        Assert.Single(stack.Columns);
        Assert.Equal([0.2, 0.0], stack.Columns[0].Weights);
    }

    [Fact]
    public void LinearRampKeepsOnlyEndpoints()
    {
        var ticks = Enumerable.Range(0, 101).Select(k => (double)k).ToArray();
        var samples = ticks.Select(t => (IReadOnlyList<double>)[t / 100 * 0.5]).ToArray();
        var stack = MixStack.FromSamples(["A"], ticks, samples, 0.005);
        Assert.Equal([0.0, 100.0], stack.Columns.Select(c => c.Pos));
    }

    [Fact]
    public void SimplifiedStackStaysWithinToleranceOfEverySample()
    {
        var ticks = Enumerable.Range(0, 400).Select(k => k * 7.5).ToArray();
        var samples = ticks.Select(t => (IReadOnlyList<double>)
            [0.3 + 0.3 * Math.Sin(t / 300), 0.2 + 0.2 * Math.Cos(t / 170), t > 1500 ? 0.4 : 0.0]).ToArray();
        var stack = MixStack.FromSamples(["A", "B", "C"], ticks, samples, 0.005);
        Assert.True(stack.Columns.Count < ticks.Length / 4);
        for (int k = 0; k < ticks.Length; k++)
        {
            var expected = MixStack.Normalize(samples[k]);
            var actual = stack.WeightsAt(ticks[k]);
            for (int i = 0; i < expected.Length; i++)
                Assert.True(Math.Abs(expected[i] - actual[i]) <= 0.005 + 1e-12, $"t={ticks[k]} layer={i}");
        }
    }

    [Fact]
    public void SamplesAreNormalizedBeforeSimplifying()
    {
        var stack = MixStack.FromSamples(["A", "B"], [0.0], [[0.8, 0.8]], 0.005);
        Assert.Equal([0.5, 0.5], stack.Columns[0].Weights);
    }
}
