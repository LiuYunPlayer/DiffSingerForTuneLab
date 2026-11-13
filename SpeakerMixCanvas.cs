using System;
using System.Collections.Generic;
using System.Linq;
using TuneLab.Foundation;
using TuneLab.SDK;

using Range = TuneLab.Foundation.Range;

namespace DiffSingerForTuneLab;

// 说话人混合叠层画布（part 级时间轴画布 TimelineCanvasConfig，铺满参数面板；值模型见 SpeakerMixStack）。
//
// 看法：每个混入的音色一层、自下而上叠放，某一时刻一层的厚度 = 它的权重；最上面剩下的空间是原音色。
//   线 i = 第 i 层的顶边。所有线共用一组时间列（同一个 x 上一起有点），两列之间按同一比例线性插值，所以线永不交叉。
// 操作：
//   · 左上角图例：原音色 + 各层（自上而下，与画面同序），层上的 × 删掉这一层（份额还给原音色）；「+」从候选里加一个音色，
//     放在最下面、厚度 0（上面的线都不动）。
//   · 双击空白处 = 在该时刻插一列（取现有值、曲线不变），并抓住离指针最近的那条线直接拖。
//   · 拖点：竖着拖只动这一条线——先挤占上面那层，碰到相邻的线就推着它走（往回拖会复原）；横着拖整列一起平移（不越过相邻列）。
//     几条线叠在同一点上时，按第一下往哪拖决定抓哪条：往上抓最上面那条、往下抓最下面那条——抓外侧的才不会把其余的一起推走。
//   · 右键点中点 = 删掉这一列。Esc 取消拖动。
//   · 按下的归属（宿主契约）：图例按钮、点、双击加点归画布；单击空白、中键、Shift + 左键空白（宿主拉选区）、
//     空白处右键与 Shift + 右键（宿主范围菜单）都不接。
// 没设过（Null）时 = 1.0 的数据当默认值：层 = 1.0 part 属性 speaker_mix 所选，曲线 = 1.0 的 mix:<suffix> 曲线换算来的列
//   （旧曲线是 Hermite 插值、各自的点，只能按帧采样、规整后简化成共享列，偏差 ≤ LegacyTolerance）。合成此时仍按旧曲线（精确）；
//   第一次编辑就把这份换算结果连同这次改动整条写进画布，从此只认画布。
public static class SpeakerMixCanvas
{
    public const string Id = "speaker_mix_stack";

    const string KeySpeakers = "speakers";
    const string KeyColumns = "columns";
    const double LegacyTolerance = 0.005;

    // 声明时按值捕获的上下文。Candidates = 可混入的音色（不含原音色）；Legacy = 没设过时 1.0 旧曲线的取样（同一组时刻，全局秒）。
    public sealed record Decor(
        SpeakerMixStack? Stored,
        IReadOnlyList<string> InitialSpeakers,
        IReadOnlyList<(string Suffix, string Display, string Color)> Candidates,
        string OriginalName,
        IReadOnlyList<(string Suffix, SampledCurve Curve)> Legacy);

    public static TimelineCanvasConfig CreateConfig(Decor decor)
        => TimelineCanvasConfig.Create(host => new Canvas(host, decor));

    // —— 值 ——
    //   {"speakers": ["A", "B"], "columns": [[tick, wA, wB], ...]}：speakers 自下而上；每列 = 局部 tick + 各层厚度。
    //   读值一律校验：非字符串的音色、形状不对的列跳过，厚度规整（≥0、和 ≤1），列按 tick 排序。形状整个不对 = null（当没设过）。

    public static SpeakerMixStack? Read(PropertyValue value)
    {
        if (!value.ToObject(out var obj) || !obj.Map.TryGetValue(KeySpeakers, out var speakersValue) || !speakersValue.ToArray(out var speakersArray))
            return null;
        var speakers = new List<string>();
        foreach (var s in speakersArray)
            if (s.ToString(out var suffix) && suffix.Length > 0 && !speakers.Contains(suffix))
                speakers.Add(suffix);
        var columns = new List<SpeakerMixColumn>();
        if (obj.Map.TryGetValue(KeyColumns, out var columnsValue) && columnsValue.ToArray(out var columnsArray))
        {
            foreach (var item in columnsArray)
            {
                if (!item.ToArray(out var row) || row.Count == 0 || !row[0].ToDouble(out var tick) || !double.IsFinite(tick))
                    continue;
                var weights = new double[speakers.Count];
                for (int i = 0; i < weights.Length && i + 1 < row.Count; i++)
                    weights[i] = row[i + 1].ToDouble(out var w) ? w : 0;
                columns.Add(new SpeakerMixColumn(tick, SpeakerMixStack.Normalize(weights)));
            }
        }
        columns.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        return new SpeakerMixStack(speakers, columns);
    }

    public static PropertyValue Write(SpeakerMixStack stack)
    {
        var map = new Map<string, PropertyValue>
        {
            [KeySpeakers] = PropertyValue.Create(new PropertyArray(stack.Speakers.Select(PropertyValue.Create).ToList())),
            [KeyColumns] = PropertyValue.Create(new PropertyArray(stack.Columns.Select(c => PropertyValue.Create(new PropertyArray(
                new[] { PropertyValue.Create(c.Tick) }.Concat(Enumerable.Range(0, stack.Speakers.Count).Select(i => PropertyValue.Create(c.WeightAt(i)))).ToList()))).ToList())),
        };
        return PropertyValue.Create(new PropertyObject(map));
    }

    sealed class Canvas : ICanvasControl
    {
        const double Pad = 8;
        const double LegendH = 20;
        const double LegendMinHeight = 72;   // 矮于此不画图例（只剩曲线）
        const double DotRadius = 2.5;
        const double RingRadius = 5.5;
        const double HitRadius = 6;

        static readonly Color White = Color.FromRgb(255, 255, 255);
        static readonly Color Fallback = Color.FromRgb(150, 150, 150);
        static readonly CanvasPen GridPen = CanvasPen.Create(White.WithAlpha(28));
        static readonly CanvasPen HoverRingPen = CanvasPen.Create(White);
        static readonly CanvasPen GuidePen = CanvasPen.Create(White.WithAlpha(60));
        static readonly CanvasBrush OriginalBrush = CanvasBrush.Solid(White.WithAlpha(14));
        static readonly CanvasBrush OriginalSwatch = CanvasBrush.Solid(White.WithAlpha(90));
        static readonly CanvasBrush ChipBrush = CanvasBrush.Solid(Color.FromArgb(200, 40, 40, 44));
        static readonly CanvasBrush ChipHoverBrush = CanvasBrush.Solid(Color.FromArgb(220, 70, 70, 76));
        static readonly CanvasBrush TextBrush = CanvasBrush.Solid(White.WithAlpha(230));
        static readonly CanvasBrush HintBrush = CanvasBrush.Solid(White.WithAlpha(120));
        static readonly CanvasTextStyle ChipStyle = CanvasTextStyle.Create().WithFontSize(12).WithAlignment(CanvasAlignment.LeftCenter);
        static readonly CanvasTextStyle CenterStyle = CanvasTextStyle.Create().WithAlignment(CanvasAlignment.Center);
        static readonly CanvasTextStyle ReadoutStyle = CanvasTextStyle.Create().WithFontSize(11).WithAlignment(CanvasAlignment.RightCenter);

        public Canvas(ITimelineCanvasHost host, Decor decor)
        {
            mHost = host;
            mDecor = decor;
            foreach (var (suffix, display, color) in decor.Candidates)
            {
                mNames[suffix] = display;
                mColors[suffix] = ParseColor(color);
            }
        }

        static Color ParseColor(string hex)
        {
            try { return Color.FromHex(hex); }
            catch (Exception) { return Fallback; }
        }

        // —— 当前值（草稿优先，其次声明给的值；没设过 = 1.0 数据换算的默认值）——

        SpeakerMixStack Stack => mDraft ?? mDecor.Stored ?? Converted();
        bool WasSet => mDecor.Stored != null;

        // 1.0 旧曲线 → 叠层：取样时刻换成局部 tick（速度表一变换算器就换一份，按引用重算），各层逐帧规整后简化成列。
        SpeakerMixStack Converted()
        {
            var converter = Axis.TimeConverter;
            if (mConverted == null || !ReferenceEquals(converter, mConvertedBy))
            {
                mConverted = ConvertLegacy(converter);
                mConvertedBy = converter;
            }
            return mConverted;
        }

        SpeakerMixStack ConvertLegacy(ITimeConverter converter)
        {
            var speakers = mDecor.InitialSpeakers;
            if (mDecor.Legacy.Count == 0)
                return new SpeakerMixStack(speakers, []);
            var grid = mDecor.Legacy[0].Curve;
            var seconds = Enumerable.Range(0, grid.Values.Length).Select(k => grid.Start + grid.Step * k).ToArray();
            var samples = new double[seconds.Length][];
            for (int k = 0; k < seconds.Length; k++)
            {
                var w = new double[speakers.Count];
                foreach (var (suffix, curve) in mDecor.Legacy)
                {
                    int i = IndexOf(speakers, suffix);
                    if (i >= 0)
                        w[i] = curve.ValueAt(seconds[k]);
                }
                samples[k] = w;
            }
            return SpeakerMixStack.FromSamples(speakers, converter.ToTicks(seconds), samples, LegacyTolerance);
        }

        static int IndexOf(IReadOnlyList<string> list, string item)
        {
            for (int i = 0; i < list.Count; i++)
                if (list[i] == item)
                    return i;
            return -1;
        }

        void SetDraft(SpeakerMixStack stack)
        {
            if (mHost.SetValue(Write(stack)))
                mDraft = stack;
        }

        void DiscardDraft()
        {
            mHost.DiscardValue();
            mDraft = null;
        }

        string NameOf(string suffix) => mNames.TryGetValue(suffix, out var name) ? name : suffix;
        Color ColorOf(string suffix) => mColors.TryGetValue(suffix, out var color) ? color : Fallback;

        // —— 几何 ——

        ICanvasTimeAxis Axis => mHost.TimeAxis;
        bool ShowLegend => mHost.Height >= LegendMinHeight && !mHost.IsBackground;
        double CurveTop => mHost.Height >= LegendMinHeight ? Pad + LegendH + 6 : 4;
        double CurveBottom => Math.Max(CurveTop + 1, mHost.Height - Pad);
        double Y(double v) => CurveTop + (CurveBottom - CurveTop) * (1 - v);
        double VAt(double y) => 1 - (y - CurveTop) / Math.Max(1, CurveBottom - CurveTop);

        (double From, double To) Visible()
        {
            var visible = mHost.VisibleBounds;
            return visible.Width > 0 ? (visible.Left, visible.Right) : (0, mHost.Width);
        }

        // —— 绘制 ——

        public void Render(ICanvasDrawing d)
        {
            var (from, to) = Visible();
            var stack = Stack;
            int n = stack.Speakers.Count;

            d.DrawLine(new Point(from, Y(1)), new Point(to, Y(1)), GridPen);
            d.DrawLine(new Point(from, Y(0)), new Point(to, Y(0)), GridPen);

            // 顶点 = 视野两缘 + 视野里的各列（两列之间线性，tick ↔ x 也是线性，所以只用这些点就是精确的折线）。
            double fromTick = Axis.XToTick(from), toTick = Axis.XToTick(to);
            var ticks = new List<double> { fromTick };
            ticks.AddRange(stack.Columns.Select(c => c.Tick).Where(t => t > fromTick && t < toTick));
            ticks.Add(toTick);
            var xs = ticks.Select(Axis.TickToX).ToArray();
            var bounds = ticks.Select(t => SpeakerMixStack.Boundaries(stack.WeightsAt(t))).ToArray();
            double Top(int k, int i) => i < 0 ? 0 : bounds[k][i];

            // 原音色 = 最上面一条线到顶。
            var original = new List<Point>();
            for (int k = 0; k < xs.Length; k++)
                original.Add(new Point(xs[k], Y(n > 0 ? Top(k, n - 1) : 0)));
            original.Add(new Point(to, Y(1)));
            original.Add(new Point(from, Y(1)));
            d.FillPolygon(original, OriginalBrush);

            for (int i = 0; i < n; i++)
            {
                var color = ColorOf(stack.Speakers[i]);
                var upper = new List<Point>();
                var band = new List<Point>();
                for (int k = 0; k < xs.Length; k++)
                    upper.Add(new Point(xs[k], Y(Top(k, i))));
                band.AddRange(upper);
                for (int k = xs.Length - 1; k >= 0; k--)
                    band.Add(new Point(xs[k], Y(Top(k, i - 1))));
                d.FillPolygon(band, CanvasBrush.Solid(color.WithAlpha(mHost.IsBackground ? (byte)40 : (byte)72)));
                d.DrawPolyline(upper, CanvasPen.Create(color, 2));
            }

            if (!mHost.IsBackground)
            {
                for (int c = 0; c < stack.Columns.Count; c++)
                {
                    double x = Axis.TickToX(stack.Columns[c].Tick);
                    if (x < from - RingRadius || x > to + RingRadius)
                        continue;
                    var b = SpeakerMixStack.Boundaries(stack.Columns[c].Weights.Take(n).ToArray());
                    for (int i = 0; i < n && i < b.Length; i++)
                    {
                        var center = new Point(x, Y(b[i]));
                        d.FillEllipse(center, DotRadius, DotRadius, CanvasBrush.Solid(ColorOf(stack.Speakers[i])));
                        if (mHot is { } hot && hot.Column == c && i >= hot.Lo && i <= hot.Hi)
                            d.StrokeEllipse(center, RingRadius, RingRadius, HoverRingPen);
                    }
                }
            }

            if (ShowLegend)
            {
                LayoutLegend(d, stack, from);
                DrawLegend(d, stack);
                DrawReadout(d, stack, from, to);
            }
            else
            {
                mChips.Clear();
            }

            if (!mHost.IsBackground && mHost.Height >= LegendMinHeight)
            {
                string? hint = n == 0 ? L.Tr("Click + to mix in another voice")
                    : stack.Columns.Count == 0 ? L.Tr("Double-click to add points") : null;
                if (hint != null)
                    d.DrawText(hint, Rect.FromLTRB(from, CurveTop, to, CurveBottom), HintBrush, CenterStyle);
            }
        }

        // 图例：原音色、各层（自上而下）、「+」。每次 Render 按文字宽度排好，事件里复用。
        enum ChipKind { Original, Layer, Remove, Add }
        readonly List<(Rect Rect, ChipKind Kind, int Layer)> mChips = [];

        void LayoutLegend(ICanvasDrawing d, SpeakerMixStack stack, double from)
        {
            mChips.Clear();
            double x = Math.Max(0, from) + Pad, y = Pad;
            void Add(string text, ChipKind kind, int layer, bool removable)
            {
                double w = 10 + 6 + d.MeasureText(text, ChipStyle).Width + 10 + (removable ? 14 : 0);
                var rect = new Rect(x, y, w, LegendH);
                mChips.Add((rect, kind, layer));
                if (removable)
                    mChips.Add((new Rect(rect.Right - 18, y, 18, LegendH), ChipKind.Remove, layer));
                x = rect.Right + 6;
            }
            Add(mDecor.OriginalName, ChipKind.Original, -1, false);
            for (int i = stack.Speakers.Count - 1; i >= 0; i--)
                Add(NameOf(stack.Speakers[i]), ChipKind.Layer, i, true);
            if (Candidates(stack).Any())
            {
                mChips.Add((new Rect(x, y, LegendH + 4, LegendH), ChipKind.Add, -1));
            }
        }

        void DrawLegend(ICanvasDrawing d, SpeakerMixStack stack)
        {
            foreach (var (rect, kind, layer) in mChips)
            {
                bool hot = mHotChip is { } h && h.Kind == kind && h.Layer == layer;
                switch (kind)
                {
                    case ChipKind.Original:
                    case ChipKind.Layer:
                        d.FillRectangle(rect, ChipBrush, 4);
                        var swatch = new Rect(rect.Left + 7, rect.Top + 5, 10, 10);
                        if (kind == ChipKind.Original)
                            d.FillRectangle(swatch, OriginalSwatch, 2);
                        else
                            d.FillRectangle(swatch, CanvasBrush.Solid(ColorOf(stack.Speakers[layer])), 2);
                        string text = kind == ChipKind.Original ? mDecor.OriginalName : NameOf(stack.Speakers[layer]);
                        d.DrawText(text, new Rect(swatch.Right + 6, rect.Top, rect.Width, rect.Height), TextBrush, ChipStyle);
                        break;
                    case ChipKind.Remove:
                        if (hot)
                            d.FillRectangle(rect.Inflate(-2, -2), ChipHoverBrush, 3);
                        d.DrawText("×", rect, hot ? TextBrush : HintBrush, CenterStyle);
                        break;
                    case ChipKind.Add:
                        d.FillRectangle(rect, hot ? ChipHoverBrush : ChipBrush, 4);
                        d.DrawText("+", rect, TextBrush, CenterStyle);
                        break;
                }
            }
        }

        // 指针所在时刻各音色的占比（自上而下：原音色、各层），显示在视野右上角，并画一条竖向参考线。
        void DrawReadout(ICanvasDrawing d, SpeakerMixStack stack, double from, double to)
        {
            if (mPointerX is not { } px || stack.Speakers.Count == 0)
                return;
            var w = stack.WeightsAt(Axis.XToTick(px));
            var parts = new List<string> { $"{mDecor.OriginalName} {Percent(1 - w.Sum())}" };
            for (int i = w.Length - 1; i >= 0; i--)
                parts.Add($"{NameOf(stack.Speakers[i])} {Percent(w[i])}");
            d.DrawLine(new Point(px, CurveTop), new Point(px, CurveBottom), GuidePen);
            d.DrawText(string.Join("  ·  ", parts), new Rect(from, Pad, Math.Max(0, to - from - Pad), LegendH), HintBrush, ReadoutStyle);
        }

        static string Percent(double v) => string.Format("{0:0}%", Math.Clamp(v, 0, 1) * 100);

        IEnumerable<(string Suffix, string Display, string Color)> Candidates(SpeakerMixStack stack)
            => mDecor.Candidates.Where(c => !stack.Speakers.Contains(c.Suffix));

        (Rect Rect, ChipKind Kind, int Layer)? ChipAt(Point p)
        {
            // Remove 叠在 Layer 上面：后加的先命中。
            for (int i = mChips.Count - 1; i >= 0; i--)
                if (mChips[i].Rect.Contains(p))
                    return mChips[i];
            return null;
        }

        // 点命中：x 落在某列附近，再找 y 最近的线；与它重合（叠在同一点）的线一并返回 [Lo, Hi]。
        (int Column, int Lo, int Hi)? HitPoint(Point p)
        {
            var stack = Stack;
            int n = stack.Speakers.Count;
            if (n == 0)
                return null;
            for (int c = stack.Columns.Count - 1; c >= 0; c--)
            {
                if (Math.Abs(p.X - Axis.TickToX(stack.Columns[c].Tick)) > HitRadius)
                    continue;
                var group = NearestGroup(SpeakerMixStack.Boundaries(stack.Columns[c].Weights.Take(n).ToArray()), p.Y);
                if (group is { } g)
                    return (c, g.Lo, g.Hi);
            }
            return null;
        }

        (int Lo, int Hi)? NearestGroup(double[] boundaries, double y, double radius = HitRadius)
        {
            int best = -1;
            double bestDy = double.MaxValue;
            for (int i = 0; i < boundaries.Length; i++)
            {
                double dy = Math.Abs(Y(boundaries[i]) - y);
                if (dy <= radius && dy < bestDy)
                {
                    best = i;
                    bestDy = dy;
                }
            }
            if (best < 0)
                return null;
            int lo = best, hi = best;
            while (lo > 0 && Math.Abs(boundaries[lo - 1] - boundaries[best]) < 1e-9)
                lo--;
            while (hi < boundaries.Length - 1 && Math.Abs(boundaries[hi + 1] - boundaries[best]) < 1e-9)
                hi++;
            return (lo, hi);
        }

        // —— 鼠标 ——

        public void OnMouseDown(CanvasMouseButtonEvent e)
        {
            if (mDrag != null)
            {
                e.Handled = true;   // 拖动中又按别的键：吞掉
                return;
            }
            var p = e.Position;
            bool shift = e.Modifiers.HasFlag(CanvasModifierKeys.Shift);
            if (e.Button == CanvasMouseButton.Primary && ChipAt(p) is { } chip)
            {
                if (chip.Kind == ChipKind.Add)
                {
                    e.Handled = true;
                    PickSpeaker(chip.Rect);
                }
                else if (chip.Kind == ChipKind.Remove)
                {
                    e.Handled = true;
                    SetDraft(Stack.RemoveSpeaker(chip.Layer));
                    mHost.CommitValue();
                    mHotChip = null;
                    mHost.Invalidate();
                }
                return;
            }
            var hit = HitPoint(p);
            if (e.Button == CanvasMouseButton.Secondary)
            {
                if (shift || hit is not { } h)
                    return;   // 交给宿主（范围菜单）
                e.Handled = true;
                DeleteColumn(h.Column);
                return;
            }
            if (e.Button != CanvasMouseButton.Primary)
                return;
            if (hit is { } target)
            {
                e.Handled = true;
                BeginDrag(Stack, target.Column, target.Lo, target.Hi, p, inserted: false);
                return;
            }
            if (shift || !e.IsDoubleClick || Stack.Speakers.Count == 0 || p.Y < CurveTop - HitRadius || p.Y > CurveBottom + HitRadius)
                return;
            e.Handled = true;
            InsertAndDrag(p);
        }

        // 双击空白处：插一列（取现有值、曲线不变），抓住离指针最近的那条线。
        void InsertAndDrag(Point p)
        {
            double tick = Axis.XToTick(p.X);
            var stack = Stack.InsertColumn(tick, out int index);
            var boundaries = SpeakerMixStack.Boundaries(stack.Columns[index].Weights);
            var group = NearestGroup(boundaries, p.Y, double.MaxValue)!.Value;
            SetDraft(stack);
            BeginDrag(stack, index, group.Lo, group.Hi, new Point(p.X, Y(boundaries[group.Lo])), inserted: true);
            // 抓取点在线上而不在指针处：第一下移动就把线拉到指针（双击的位置即落点）。
            mDrag!.GrabOffsetV = 0;
            mDrag.Chosen = p.Y < Y(boundaries[group.Lo]) ? group.Hi : group.Lo;
            DragTo(p);
        }

        sealed class Drag
        {
            public required SpeakerMixStack Start;
            public required int Column;
            public required int Lo;
            public required int Hi;
            public required double[] StartBoundaries;
            public required double GrabTick;
            public required double PressY;
            public required bool Inserted;
            public required IDisposable Edit;
            public int Chosen = -1;
            public double GrabOffsetV;
        }

        void BeginDrag(SpeakerMixStack stack, int column, int lo, int hi, Point p, bool inserted)
        {
            var col = stack.Columns[column];
            var b = SpeakerMixStack.Boundaries(col.Weights.Take(stack.Speakers.Count).ToArray());
            mDrag = new Drag
            {
                Start = stack,
                Column = column,
                Lo = lo,
                Hi = hi,
                StartBoundaries = b,
                GrabTick = Axis.XToTick(p.X) - col.Tick,
                PressY = p.Y,
                Inserted = inserted,
                Edit = mHost.EditScope(),
                Chosen = lo == hi ? lo : -1,
                GrabOffsetV = VAt(p.Y) - b[lo],
            };
            mHot = (column, lo, hi);
        }

        void DragTo(Point p)
        {
            if (mDrag is not { } drag)
                return;
            var columns = drag.Start.Columns;
            double tick = Axis.XToTick(p.X) - drag.GrabTick;
            if (drag.Column > 0)
                tick = Math.Max(tick, columns[drag.Column - 1].Tick + 1);
            if (drag.Column < columns.Count - 1)
                tick = Math.Min(tick, columns[drag.Column + 1].Tick - 1);

            if (drag.Chosen < 0 && Math.Abs(p.Y - drag.PressY) >= 2)
                drag.Chosen = p.Y < drag.PressY ? drag.Hi : drag.Lo;   // 叠在一起的线：往上抓最上面那条、往下抓最下面那条，才分得开
            var boundaries = drag.Chosen >= 0
                ? SpeakerMixStack.DragBoundary(drag.StartBoundaries, drag.Chosen, VAt(p.Y) - drag.GrabOffsetV)
                : drag.StartBoundaries;
            var column = new SpeakerMixColumn(tick, SpeakerMixStack.WeightsFromBoundaries(boundaries));
            SetDraft(drag.Start.ReplaceColumn(drag.Column, column));
            int shown = drag.Chosen >= 0 ? drag.Chosen : drag.Lo;
            mHot = (drag.Column, drag.Chosen >= 0 ? shown : drag.Lo, drag.Chosen >= 0 ? shown : drag.Hi);
            mHost.Invalidate();
        }

        void EndDrag()
        {
            if (mDrag is not { } drag)
                return;
            mDrag = null;
            var now = Stack;
            if (!drag.Inserted && now.Columns[drag.Column].Equals(drag.Start.Columns[drag.Column]))
                DiscardDraft();   // 没动：什么都不报
            else
                Commit(SpanUnion(SpeakerMixStack.AffectedSpan(drag.Start.Columns, drag.Column), SpeakerMixStack.AffectedSpan(now.Columns, drag.Column)));
            drag.Edit.Dispose();
            mHost.Invalidate();
        }

        void CancelDrag()
        {
            if (mDrag is not { } drag)
                return;
            mDrag = null;
            DiscardDraft();
            drag.Edit.Dispose();
            mHost.Invalidate();
        }

        void DeleteColumn(int column)
        {
            var stack = Stack;
            var span = SpeakerMixStack.AffectedSpan(stack.Columns, column);
            SetDraft(stack.RemoveColumn(column));
            Commit(span);
            mHot = null;
            mHost.Invalidate();
        }

        static (double Start, double End)? SpanUnion((double Start, double End)? a, (double Start, double End)? b)
            => a is { } x && b is { } y ? (Math.Min(x.Start, y.Start), Math.Max(x.End, y.End)) : null;

        // 提交：报会变的那段 tick；没设过（这次从旧曲线切到画布，整条的声音都变）或外延到无穷时报整条。
        void Commit((double Start, double End)? span)
        {
            if (WasSet && span is { } s)
                mHost.CommitValue([new Range(s.Start, s.End)]);
            else
                mHost.CommitValue();
        }

        async void PickSpeaker(Rect anchor)
        {
            var items = Candidates(Stack).Select(c => new ComboBoxItem(PropertyValue.Create(c.Suffix), c.Display)).ToList();
            if (items.Count == 0)
                return;
            var picked = await mHost.PopupMenu(anchor, items);
            if (picked is not { } value || !value.ToString(out var suffix))
                return;
            SetDraft(Stack.AddSpeakerAtBottom(suffix));
            mHost.CommitValue();
            mHost.Invalidate();
        }

        public void OnMouseMove(CanvasMouseEvent e)
        {
            mPointerX = e.Position.X;
            if (mDrag != null)
            {
                DragTo(e.Position);
                return;
            }
            mHotChip = ChipAt(e.Position) is { } chip ? (chip.Kind, chip.Layer) : null;
            mHot = mHotChip == null ? HitPoint(e.Position) : null;
            mHost.Invalidate();
        }

        public void OnMouseUp(CanvasMouseButtonEvent e)
        {
            if (e.Button == CanvasMouseButton.Primary)
                EndDrag();
        }

        public void OnMouseLeave(CanvasMouseEvent e)
        {
            if (mDrag != null)
                return;
            mPointerX = null;
            mHot = null;
            mHotChip = null;
            mHost.Invalidate();
        }

        public void OnKeyDown(CanvasKeyEvent e)
        {
            if (e.Key == CanvasKey.Escape && mDrag != null)
            {
                e.Handled = true;
                CancelDrag();
            }
        }

        readonly ITimelineCanvasHost mHost;
        readonly Decor mDecor;
        readonly Dictionary<string, string> mNames = [];
        readonly Dictionary<string, Color> mColors = [];
        SpeakerMixStack? mDraft;
        SpeakerMixStack? mConverted;
        ITimeConverter? mConvertedBy;
        Drag? mDrag;
        (int Column, int Lo, int Hi)? mHot;
        (ChipKind Kind, int Layer)? mHotChip;
        double? mPointerX;
    }
}
