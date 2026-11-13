using DiffSingerForTuneLab;
using Xunit;

namespace DiffSinger.Tests;

// 重摇段：新段挖掉旧段再放进去、整条重摇盖满、取 seed、1.0 曲线换算、选区并减、挑 seed 拉开颜色。
public class RetakeSpansTests
{
    [Fact]
    public void WholeTrackThenMiddleKeepsTheRest()
    {
        var spans = RetakeSpans.Assign([], 0, 1000, 5);
        spans = RetakeSpans.Assign(spans, 400, 600, 7);
        Assert.Equal([new(0, 400, 5), new(400, 600, 7), new(600, 1000, 5)], spans);
        Assert.Equal(5u, RetakeSpans.SeedAt(spans, 399));
        Assert.Equal(7u, RetakeSpans.SeedAt(spans, 400));
        Assert.Equal(5u, RetakeSpans.SeedAt(spans, 600));
        Assert.Equal(0u, RetakeSpans.SeedAt(spans, 1000));   // 段是左闭右开
        Assert.Equal(0u, RetakeSpans.SeedAt(spans, -1));
    }

    [Fact]
    public void NewWholeTrackClearsEverythingUnderIt()
    {
        var spans = RetakeSpans.Assign([new(0, 400, 5), new(400, 600, 7)], -100, 2000, 9);
        Assert.Equal([new RetakeSpan(-100, 2000, 9)], spans);
    }

    [Fact]
    public void SeedZeroRestoresOriginal()
    {
        var spans = RetakeSpans.Assign([new(0, 1000, 5)], 200, 300, 0);
        Assert.Equal([new(0, 200, 5), new(300, 1000, 5)], spans);
    }

    [Fact]
    public void AdjacentSameSeedMerges()
    {
        var spans = RetakeSpans.Assign([new(0, 100, 5)], 100, 200, 5);
        Assert.Equal([new RetakeSpan(0, 200, 5)], spans);
    }

    [Fact]
    public void EmptyRangeChangesNothing()
    {
        RetakeSpan[] spans = [new(0, 100, 5)];
        Assert.Equal(spans, RetakeSpans.Assign(spans, 50, 50, 9));
    }

    [Fact]
    public void SamplesBecomeRunsSplitAtMidpoints()
    {
        var spans = RetakeSpans.FromSamples([0, 10, 20, 30, 40], [0, 3, 3, 0, 8]);
        Assert.Equal([new(5, 25, 3), new(35, 45, 8)], spans);
    }

    [Fact]
    public void ConstantSamplesBecomeOneSpan()
    {
        var spans = RetakeSpans.FromSamples([0, 10, 20], [4, 4, 4]);
        Assert.Equal([new RetakeSpan(-5, 25, 4)], spans);
    }

    [Fact]
    public void UnionAndSubtract()
    {
        var u = RetakeSpans.Union([(0, 10), (5, 20), (30, 40), (20, 25)]);
        Assert.Equal([(0.0, 25.0), (30.0, 40.0)], u);
        var s = RetakeSpans.Subtract(u, 10, 35);
        Assert.Equal([(0.0, 10.0), (35.0, 40.0)], s);
    }

    [Fact]
    public void PickedSeedAvoidsNeighbourColours()
    {
        var rng = new System.Random(1);
        uint[] avoid = [123, 456789];
        for (int i = 0; i < 50; i++)
        {
            uint s = RetakeSpans.PickSeed(() => (uint)rng.NextInt64(1, uint.MaxValue), avoid);
            Assert.NotEqual(0u, s);
            Assert.DoesNotContain(s, avoid);
            foreach (var a in avoid)
                Assert.True(RetakeSpans.HueDistance(RetakeSpans.Hue(s), RetakeSpans.Hue(a)) >= 40);
        }
    }

    // —— take 历史 ——

    [Fact]
    public void RetakingInsideASpanContinuesItsHistory()
    {
        var spans = RetakeSpans.Assign([], 0, 100, 5, [5]);
        var history = RetakeSpans.HistoryForNewTake(spans, 0, 100, 7);
        Assert.Equal([5u, 7u], history);
        spans = RetakeSpans.Assign(spans, 0, 100, 7, history);
        Assert.Equal([0u, 5u, 7u], spans[0].Takes);
    }

    [Fact]
    public void RetakingAcrossSpansStartsFresh()
    {
        var spans = RetakeSpans.Assign([new(0, 50, 5, [5]), new(50, 100, 6, [6])], 0, 0, 0);
        Assert.Equal([9u], RetakeSpans.HistoryForNewTake(spans, 20, 80, 9));
    }

    [Fact]
    public void CutPiecesKeepTheirHistory()
    {
        var spans = RetakeSpans.Assign([new(0, 100, 7, [5, 7])], 40, 60, 9, [9]);
        Assert.Equal([5u, 7u], spans[0].History!);
        Assert.Equal([5u, 7u], spans[2].History!);
    }

    [Fact]
    public void StepWalksTakesAndStopsAtEnds()
    {
        var span = new RetakeSpan(0, 100, 7, [5, 7]);
        Assert.Null(RetakeSpans.Step(span, +1));
        var back = RetakeSpans.Step(span, -1)!.Value;
        Assert.Equal(5u, back.Seed);
        var original = RetakeSpans.Step(back, -1)!.Value;
        Assert.Equal(0u, original.Seed);
        Assert.Equal([5u, 7u], original.History!);   // 切回原 take 也记得摇过什么
        Assert.Null(RetakeSpans.Step(original, -1));
    }

    [Fact]
    public void OriginalTakeWithHistoryStaysASpanButSoundsOriginal()
    {
        var spans = RetakeSpans.Assign([], 0, 100, 0, [5, 7]);
        Assert.Single(spans);
        Assert.Equal(0u, RetakeSpans.SeedAt(spans, 50));
    }

    [Fact]
    public void ExplicitZeroCoversTheBase()
    {
        var spans = RetakeSpans.Assign([], 10, 20, 0, null, explicitZero: true);
        Assert.Equal(0u, RetakeSpans.CoveredSeed(spans, 15));   // 盖住底子：原 take
        Assert.Null(RetakeSpans.CoveredSeed(spans, 25));        // 段外：露出底子
        Assert.Empty(RetakeSpans.Assign([], 10, 20, 0));         // 不显式就只挖不放
    }

    [Fact]
    public void HistoryIsCapped()
    {
        var spans = new List<RetakeSpan>();
        for (uint s = 1; s <= 30; s++)
            spans = RetakeSpans.Assign(spans, 0, 10, s, RetakeSpans.HistoryForNewTake(spans, 0, 10, s));
        Assert.Equal(RetakeSpans.MaxHistory, spans[0].History!.Count);
        Assert.Equal(30u, spans[0].History![^1]);
    }

    [Fact]
    public void HueIsStable()
    {
        Assert.Equal(RetakeSpans.Hue(42), RetakeSpans.Hue(42));
        Assert.InRange(RetakeSpans.Hue(42), 0, 360);
    }
}
