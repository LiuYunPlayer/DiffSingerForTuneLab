using System;
using System.Collections.Generic;

namespace DiffSingerForTuneLab;

// 音素内混合包络的一个控制点：T = 音素内相对位置 [0,1]，V = 混合比例 [0,1]。
public readonly record struct EnvelopePoint(double T, double V);

// 音素内混合包络的插值（零 SDK 依赖，直接编译进测试程序集）。值的读取 / 校验见 PhonemeMixLayers，编辑器见 PhonemeMixCanvas。
//   画布绘制与合成采样都走这里的 Sample，所以看到的就是喂给模型的。
//
// 单调三次 Hermite（形状同宿主参数曲线：TuneLab.Hosting.Foundation/Science/HermiteInterpolation.cs，平滑、不过冲），
//   但内点斜率改用**加权**调和平均（Fritsch–Butland，即 SciPy / MATLAB pchip 的内点公式）：
//     w1 = 2h_k + h_{k-1}，w2 = h_k + 2h_{k-1}，d_k = (w1 + w2) / (w1/δ_{k-1} + w2/δ_k)；两侧斜率异号或有一侧为 0 时取 0。
//   等间距时与宿主的不加权调和平均完全相同；点距不均时加权版让长缓段略鼓一些（点附近看起来的"拐角"任何斜率规则都去不掉，
//   不是它解决的问题）。公式已与 Moler《Numerical Computing with MATLAB》pchipslopes 及 SciPy 代码核对（SciPy 注释里配对写反了，
//   以代码为准）。不必与宿主逐点一致——宿主已定插值不进 SDK。
//   端点斜率取 0（同宿主）：首点之前、末点之后都外延为端点值，端点处平着接上外延段，没有折角。
public static class PhonemeMixEnvelopeCurve
{
    // 规整：钳到 [0,1]、按 T 稳定排序。读值与编辑共用，保证"存什么就按什么插值"。
    public static EnvelopePoint[] Normalize(IEnumerable<EnvelopePoint> points)
    {
        var list = new List<EnvelopePoint>();
        foreach (var p in points)
            list.Add(new EnvelopePoint(Math.Clamp(p.T, 0, 1), Math.Clamp(p.V, 0, 1)));
        // List.Sort 不稳定：带下标比较，同 T 的点保持原序（与宿主锚点同 T 时的先后语义一致）。
        var indexed = new List<(EnvelopePoint P, int I)>();
        for (int i = 0; i < list.Count; i++)
            indexed.Add((list[i], i));
        indexed.Sort((a, b) => a.P.T != b.P.T ? a.P.T.CompareTo(b.P.T) : a.I.CompareTo(b.I));
        return indexed.ConvertAll(x => x.P).ToArray();
    }

    // 位置 t 处的比例。points 须已 Normalize 且非空。只看 t 所在段及其左右邻点，单次 O(段查找)。
    public static float Sample(EnvelopePoint[] points, double t)
    {
        if (t <= points[0].T)
            return (float)points[0].V;
        for (int i = 1; i < points.Length; i++)
        {
            if (t > points[i].T)
                continue;
            var a = points[i - 1];
            var b = points[i];
            double h = b.T - a.T;
            if (h <= 0)
                return (float)b.V;   // 同 T 的两点 = 阶跃
            // 两端等值且切线皆 0 ⇒ 常数段，直接取值（同宿主：基函数硬算会出 ±1ulp 噪声）。
            double da = SlopeAt(points, i - 1), db = SlopeAt(points, i);
            if (a.V == b.V && da == 0 && db == 0)
                return (float)a.V;
            double s = (t - a.T) / h;
            double s2 = s * s, s3 = s2 * s;
            double v = (2 * s3 - 3 * s2 + 1) * a.V + (s3 - 2 * s2 + s) * h * da
                     + (-2 * s3 + 3 * s2) * b.V + (s3 - s2) * h * db;
            return (float)Math.Clamp(v, 0, 1);
        }
        return (float)points[^1].V;
    }

    // 点 i 处的切线斜率：端点为 0；内点按加权调和平均；邻段零宽（阶跃）或两侧斜率异号 / 有一侧为 0 时为 0（保单调）。
    static double SlopeAt(EnvelopePoint[] points, int i)
    {
        if (i <= 0 || i >= points.Length - 1)
            return 0;
        double h0 = points[i].T - points[i - 1].T;
        double h1 = points[i + 1].T - points[i].T;
        if (h0 <= 0 || h1 <= 0)
            return 0;
        double d0 = (points[i].V - points[i - 1].V) / h0;
        double d1 = (points[i + 1].V - points[i].V) / h1;
        if (d0 == 0 || d1 == 0 || Math.Sign(d0) != Math.Sign(d1))
            return 0;
        double w1 = 2 * h1 + h0, w2 = h1 + 2 * h0;
        return (w1 + w2) / (w1 / d0 + w2 / d1);
    }
}
