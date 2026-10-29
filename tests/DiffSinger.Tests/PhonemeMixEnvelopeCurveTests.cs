using System;
using System.Linq;
using DiffSingerForTuneLab;
using Xunit;

namespace DiffSinger.Tests;

// 音素内混合包络插值：单调三次 Hermite（加权调和平均斜率），两端外延取端点值；Normalize 钳值并按 T 稳定排序。
public class PhonemeMixEnvelopeCurveTests
{
    static EnvelopePoint P(double t, double v) => new(t, v);

    static double[] Grid(int n = 401) => Enumerable.Range(0, n).Select(i => i / (double)(n - 1)).ToArray();

    [Fact]
    public void PassesThroughEveryPoint()
    {
        var points = new[] { P(0, 0.1), P(0.15, 0.9), P(0.5, 0.3), P(0.55, 0.35), P(1, 0.8) };
        foreach (var p in points)
            Assert.Equal((float)p.V, PhonemeMixEnvelopeCurve.Sample(points, p.T), precision: 5);
    }

    [Fact]
    public void HoldsEndValuesOutside()
    {
        var points = new[] { P(0.2, 0.4), P(0.6, 0.9) };
        Assert.Equal(0.4f, PhonemeMixEnvelopeCurve.Sample(points, 0.0), precision: 5);
        Assert.Equal(0.9f, PhonemeMixEnvelopeCurve.Sample(points, 1.0), precision: 5);
    }

    // 不过冲：每段的值都落在该段两端点值之间（单调插值的核心性质，折线变曲线后最容易破的就是它）。
    [Fact]
    public void NeverOvershootsWithinASegment()
    {
        var points = new[] { P(0, 0), P(0.05, 1), P(0.9, 0.95), P(0.95, 0), P(1, 0.5) };
        foreach (var t in Grid())
        {
            int i = Array.FindIndex(points, p => p.T >= t);
            if (i <= 0)
                continue;
            double lo = Math.Min(points[i - 1].V, points[i].V), hi = Math.Max(points[i - 1].V, points[i].V);
            float v = PhonemeMixEnvelopeCurve.Sample(points, t);
            Assert.InRange(v, lo - 1e-6, hi + 1e-6);
        }
    }

    // 控制点单调递增 ⇒ 曲线处处单调递增（点距很不均也一样）。
    [Fact]
    public void MonotoneDataGivesMonotoneCurve()
    {
        var points = new[] { P(0, 0), P(0.02, 0.5), P(0.7, 0.6), P(0.72, 1) };
        float last = -1;
        foreach (var t in Grid())
        {
            float v = PhonemeMixEnvelopeCurve.Sample(points, t);
            Assert.True(v >= last - 1e-6, $"not monotone at t={t}: {v} < {last}");
            last = v;
        }
    }

    // 内点处切线连续（三次 Hermite 的 C1）：在内点两侧极近处取差商，左右应相等——点距不均时也成立。
    [Fact]
    public void TangentIsContinuousAtInteriorPoints()
    {
        var points = new[] { P(0, 0), P(0.1, 0.4), P(0.9, 0.9), P(1, 1) };
        const double e = 1e-5;
        foreach (var p in points.Skip(1).Take(2))
        {
            double left = (PhonemeMixEnvelopeCurve.Sample(points, p.T) - PhonemeMixEnvelopeCurve.Sample(points, p.T - e)) / e;
            double right = (PhonemeMixEnvelopeCurve.Sample(points, p.T + e) - PhonemeMixEnvelopeCurve.Sample(points, p.T)) / e;
            Assert.Equal(left, right, 1);
        }
    }

    [Fact]
    public void ConstantSegmentIsExact()
    {
        var points = new[] { P(0, 0.3), P(0.5, 0.3), P(1, 0.3) };
        foreach (var t in Grid(37))
            Assert.Equal(0.3f, PhonemeMixEnvelopeCurve.Sample(points, t));
    }

    [Fact]
    public void SinglePointIsConstant()
    {
        var points = new[] { P(0.5, 0.3) };
        Assert.Equal(0.3f, PhonemeMixEnvelopeCurve.Sample(points, 0), precision: 5);
        Assert.Equal(0.3f, PhonemeMixEnvelopeCurve.Sample(points, 1), precision: 5);
    }

    [Fact]
    public void CoincidentPointsMakeAStep()
    {
        var points = new[] { P(0, 0), P(0.5, 0), P(0.5, 1), P(1, 1) };
        Assert.Equal(0f, PhonemeMixEnvelopeCurve.Sample(points, 0.49), precision: 5);
        Assert.Equal(1f, PhonemeMixEnvelopeCurve.Sample(points, 0.51), precision: 5);
    }

    [Fact]
    public void NormalizeClampsAndSortsStably()
    {
        var points = PhonemeMixEnvelopeCurve.Normalize(new[] { P(0.8, 2), P(-1, 0.5), P(0.8, 0.1) });
        Assert.Equal(new[] { P(0, 0.5), P(0.8, 1), P(0.8, 0.1) }, points);
    }
}
