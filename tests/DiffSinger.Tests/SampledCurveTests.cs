using DiffSingerForTuneLab;
using Xunit;

namespace DiffSinger.Tests;

// 按时间取样的曲线：按秒线性插值、两端外延持平。
public class SampledCurveTests
{
    [Fact]
    public void SampledCurveInterpolatesByTimeAndHoldsAtEnds()
    {
        var curve = new SampledCurve(10, 0.5, [0f, 1f, 0.5f]);
        Assert.Equal(0, curve.ValueAt(9));
        Assert.Equal(0.5, curve.ValueAt(10.25), 6);
        Assert.Equal(0.75, curve.ValueAt(10.75), 6);
        Assert.Equal(0.5, curve.ValueAt(20));
    }
}
