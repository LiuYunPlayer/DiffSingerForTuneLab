using System;

namespace DiffSingerForTuneLab;

// 按时间均匀取样的一条曲线（全局秒，零 SDK 依赖，有单测），取值按时间线性插值、两端外延持平。声明时取样、按值捕获进画布，画的时候逐列按秒取。
public sealed record SampledCurve(double Start, double Step, float[] Values)
{
    public double ValueAt(double time)
    {
        if (Values.Length == 0)
            return 0;
        double pos = Math.Clamp((time - Start) / Step, 0, Values.Length - 1);
        int i = Math.Min((int)pos, Values.Length - 2);
        if (i < 0)
            return Values[0];
        return Values[i] + (Values[i + 1] - Values[i]) * (pos - i);
    }
}
