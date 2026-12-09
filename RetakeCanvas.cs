using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using TuneLab.Foundation;
using TuneLab.SDK;

using Range = TuneLab.Foundation.Range;

namespace DiffSingerForTuneLab;

// 重摇的三类：音高 / 参数（variance）/ 音色（acoustic）。下标即存储与画布里的行序。
public enum RetakeRow { Pitch = 0, Variance = 1, Acoustic = 2 }

// 三条 seed 的当前值（局部 tick）。Rows[(int)RetakeRow.X] = 那一条的段（见 RetakeSpans）。
//   LegacyCleared[r] = 第 r 条的 1.0 旧种子曲线已清除（不再当底子，底子回到全 0；旧曲线的数据还在工程里，只是不声明、不参与合成）。
public sealed record RetakeValue(IReadOnlyList<RetakeSpan>[] Rows, bool[]? LegacyCleared = null)
{
    public bool IsLegacyCleared(int row) => LegacyCleared is { } c && row < c.Length && c[row];
}

// 重录画布（part 级时间轴 lane 画布 TimelineLaneCanvasConfig，铺满参数面板）：一块画布、最上面一条音素块，下面三行（声库声明了哪类 retake 就有哪行）。
//   值 = 每行一组 [起, 止, seed, 历史…] 段（局部 tick），段外 0 = 原 take。合成按帧取 seed：seed 相同结果就相同，换了 seed 的那段重摇，
//   交界只影响交界处几帧——所以"整条换 5、中间换 7"= 中间相对 5 重摇、其余仍是 5 的结果。
// 选区 = 一组时间区间（各行共用）× 选中的行：
//   · 框选：在行里拖出一块（拖过阈值才认领，单击空白照常交给宿主），框到哪几行就选哪几行；靠近音素边界几像素内吸附，按住 Alt 不吸。
//     悬停时会被吸附到的边界在当前行画一条短竖线（Alt 按下 / 抬起即时刷新）。按下就清掉旧选区。
//   · 指针停在某一行、横向落在选区的时间范围里时，那一行的选区正中出按钮：没选中的行出"+"，点了这一行也选上同样的区间
//     （框了第一行，在第三行的同一段上点"+"，第三行就选上）；选中两行以上时选中的行出"−"，点了这一行移出选区
//     （误点"+"能减回去；点音素选中三行后快速去掉一行）。按钮实心。
//   · 音素块（还没合成出音素时是音符块）：单击 = 选中这一块（三行全选）；在这条上拖 = 按整块框选三行。
//     已有的段：单击 = 选中这一段（只这一行）。
//   · 单击只选不录（重录太容易误触）：重录 = 右键菜单，或双击块 / 段（选中并直接重录）。选中的几行共用一个新 seed。
//   · 右键选区 / 段 / 块 = 菜单（重摇、分类重摇、恢复原 take）。Delete = 选区恢复原 take，Esc = 取消拖动 / 清选区。
//   · take 历史：每段记着摇过的 take（见 RetakeSpan.History）。编号两侧的 ‹ › 在摇过的 take 之间切换（原 take 在最前；
//     哪一侧还有 take 就常驻那一侧的尖角，悬停在箭头上才出底块；摇过不止一个 take 的段编号下常驻"第几个 / 共几个"），
//     不摇新的；在一段里再摇，新 take 接着它的历史往后记。"恢复原 take" = 连历史一起去掉；用 ‹ 切回原 take 则留着历史。
//   · 选区是界面状态，按 part 记在插件里（每次提交宿主都换实例，记在实例上就丢了）。
// 颜色：seed → 色相（RetakeSpans.Hue），同一个 seed 在哪都同色；挑新 seed 时与左右邻居拉开色相，相邻两段一定分得清。
// 音素块的位置要合成后才知道：会话合成完把音素时间线登记到 Timelines（按 part），再让宿主重新声明（InvalidatePart）。
// 叠放（宿主：参数区几块画布可同时开）：不是激活的那块只画段、不接任何操作——段是 seed，误点一下就换了 take。
// 1.0 的三条种子曲线是底子：合成时先按旧曲线（只传值的空壳轨，见 DiffSingerDeclarations），画布的段盖在上面、段外照旧。
//   画布把旧曲线的非零区域画成灰色的"旧 take"块（不换算成段——旧曲线逐帧在变，换算会碎成一堆小段）；在上面重摇就盖一段新的，
//   "恢复原 take"在有旧曲线的地方放一段显式的原 take（seed 0）把它盖住。
public static class RetakeCanvas
{
    public const string Id = "retake";

    static readonly string[] RowKeys = ["pitch", "variance", "acoustic"];
    static readonly string[] RowNames = ["Pitch", "Variance", "Timbre"];

    // 底下那条的一块（全局秒）：音素（合成过）或音符（还没合成，止点已按人声"后盖前"截到下一个音符起点）。
    public sealed record Block(double Start, double End, string Label);
    public sealed record LegacySeeds(double Start, double Step, uint[] Seeds);

    // 声明时按值捕获的上下文。Rows[i] = 第 i 类有没有（manifest retake）；Phonemes = 会话登记的音素时间线（空 = 还没合成）；
    //   Notes = 音符；Legacy[i] = 没设过时 1.0 第 i 条种子曲线的逐点 seed（全局秒等距），null = 没有。
    public sealed record Decor(string PartId, RetakeValue? Stored, bool[] Rows,
        IReadOnlyList<Block> Phonemes, IReadOnlyList<Block> Notes, LegacySeeds?[] Legacy);

    // 会话合成出的音素时间线（全局秒，按 part）：会话写、声明读。
    public static readonly ConcurrentDictionary<string, IReadOnlyList<Block>> Timelines = new();

    // 标签栏颜色：红（0°，录音的 REC 红点）。
    public static TimelineLaneCanvasConfig CreateConfig(Decor decor)
        => TimelineLaneCanvasConfig.Create(host => new Canvas(host, decor)).WithColor("#EF5350");

    // —— 值 ——
    //   {"pitch": [[start, end, seed, 历史...], ...], "variance": [...], "acoustic": [...]}：局部 tick；seed 非负整数（0 = 原 take：
    //   切回原 take 时留着历史，或盖住底下的 1.0 旧曲线）；历史 = 这一段摇过的 take（旧 → 新，见 RetakeSpan.History）。
    //   读值一律校验：形状不对的段跳过、重叠的按先后顺序后者覆盖。不是对象 = null（当没设过）。

    public static RetakeValue? Read(PropertyValue value)
    {
        if (!value.ToObject(out var obj))
            return null;
        var rows = new IReadOnlyList<RetakeSpan>[3];
        for (int r = 0; r < 3; r++)
        {
            var spans = new List<RetakeSpan>();
            if (obj.Map.TryGetValue(RowKeys[r], out var rowValue) && rowValue.ToArray(out var items))
            {
                foreach (var item in items)
                {
                    if (!item.ToArray(out var a) || a.Count < 3 || !a[0].ToDouble(out var s) || !a[1].ToDouble(out var e) || !a[2].ToDouble(out var seed))
                        continue;
                    if (!double.IsFinite(s) || !double.IsFinite(e) || !(e > s) || !IsSeed(seed))
                        continue;
                    uint current = (uint)Math.Round(seed);
                    var history = new List<uint>();
                    for (int i = 3; i < a.Count; i++)
                        if (a[i].ToDouble(out var h) && IsSeed(h) && Math.Round(h) != 0 && !history.Contains((uint)Math.Round(h)))
                            history.Add((uint)Math.Round(h));
                    if (current != 0 && !history.Contains(current))
                        history.Add(current);
                    if (history.Count > RetakeSpans.MaxHistory)
                        history.RemoveRange(0, history.Count - RetakeSpans.MaxHistory);
                    spans = RetakeSpans.Assign(spans, s, e, current, history, explicitZero: current == 0);
                }
            }
            rows[r] = spans;
        }
        var cleared = new bool[3];
        if (obj.Map.TryGetValue(KeyLegacyCleared, out var clearedValue) && clearedValue.ToArray(out var clearedItems))
            foreach (var item in clearedItems)
                if (item.ToString(out var key) && Array.IndexOf(RowKeys, key) is var r and >= 0)
                    cleared[r] = true;
        return new RetakeValue(rows, cleared);
    }

    const string KeyLegacyCleared = "legacy_cleared";   // ["pitch", ...]：旧种子曲线已清除的那几条

    static bool IsSeed(double v) => v >= 0 && v <= uint.MaxValue;

    public static PropertyValue Write(RetakeValue value)
    {
        var map = new Map<string, PropertyValue>();
        for (int r = 0; r < 3; r++)
            map[RowKeys[r]] = PropertyValue.Create(new PropertyArray(value.Rows[r].Select(s => PropertyValue.Create(new PropertyArray(
                new[] { s.Start, s.End, s.Seed }.Concat((s.History ?? []).Select(h => (double)h)).Select(PropertyValue.Create).ToList()))).ToList()));
        var cleared = Enumerable.Range(0, 3).Where(value.IsLegacyCleared).Select(r => PropertyValue.Create(RowKeys[r])).ToList();
        if (cleared.Count > 0)
            map[KeyLegacyCleared] = PropertyValue.Create(new PropertyArray(cleared));
        return PropertyValue.Create(new PropertyObject(map));
    }

    // 选区（界面状态，按 part 记）：一组时间区间（局部 tick，各行共用）× 选中的行（RetakeRow 下标）。
    sealed class Selection
    {
        public List<(double Start, double End)> Intervals = [];
        public bool[] Rows = new bool[3];
        public bool FromStrip;   // 从音素条选出来的（单击 / 拖 / 双击 / 右键音素块）：音素条上也画选框
        public bool IsEmpty => Intervals.Count == 0 || !Rows.Any(r => r);

        public void Clear()
        {
            Intervals = [];
            Rows = new bool[3];
            FromStrip = false;
        }
    }

    static readonly Dictionary<string, Selection> sSelections = [];
    static readonly Random sRandom = new();

    sealed class Canvas : ICanvasControl
    {
        const double Pad = 4;
        const double StripH = 24;
        const double StripGap = 2;   // 与行间距 RowGap 一样，音素条与三行对齐成一列
        const double StripSelectionLift = 3;   // 音素条选框的上边往上扩多少（Pad 留得出这点空间）
        const double RowGap = 2;
        const double SnapRadius = 8;
        const double DragThreshold = 3;
        const double ArrowW = 18;
        const double PlusSize = 20;
        const double ButtonInset = 7;
        const double BandH = 16;   // 段顶部那一条（编号 + 箭头）的高度
        const double ArrowGap = 2;

        static readonly Color White = Color.FromRgb(255, 255, 255);
        static readonly CanvasBrush RowBrush = CanvasBrush.Solid(White.WithAlpha(8));
        static readonly CanvasBrush BlockBrush = CanvasBrush.Solid(White.WithAlpha(32));
        static readonly CanvasBrush StaleBlockBrush = CanvasBrush.Solid(White.WithAlpha(12));
        static readonly CanvasBrush BlockHoverBrush = CanvasBrush.Solid(White.WithAlpha(50));
        static readonly CanvasPen SelectionPen = CanvasPen.Create(White, 2);
        static readonly CanvasPen SelectionInnerPen = CanvasPen.Create(Color.FromArgb(200, 0, 0, 0), 1);
        static readonly CanvasPen SnapPen = CanvasPen.Create(White.WithAlpha(220), 1.5);
        static readonly CanvasBrush ChipBrush = CanvasBrush.Solid(Color.FromArgb(220, 40, 40, 44));
        static readonly CanvasBrush ChipHoverBrush = CanvasBrush.Solid(Color.FromArgb(235, 76, 76, 84));
        static readonly CanvasBrush TextBrush = CanvasBrush.Solid(White.WithAlpha(220));
        static readonly CanvasBrush LabelBrush = CanvasBrush.Solid(White.WithAlpha(150));
        static readonly CanvasBrush HintBrush = CanvasBrush.Solid(White.WithAlpha(110));
        static readonly CanvasTextStyle SmallCenter = CanvasTextStyle.Create().WithFontSize(10).WithAlignment(CanvasAlignment.Center);
        static readonly CanvasTextStyle LabelStyle = CanvasTextStyle.Create().WithFontSize(10).WithAlignment(CanvasAlignment.LeftTop);
        static readonly CanvasTextStyle HintStyle = CanvasTextStyle.Create().WithAlignment(CanvasAlignment.Center);
        static readonly CanvasPen ArrowPen = CanvasPen.Create(White.WithAlpha(240), 1.5);
        static readonly CanvasBrush ArrowHoverBrush = CanvasBrush.Solid(White.WithAlpha(85));
        static readonly CanvasBrush PlusBrush = CanvasBrush.Solid(Color.FromRgb(46, 46, 52));
        static readonly CanvasBrush PlusHoverBrush = CanvasBrush.Solid(Color.FromRgb(78, 78, 88));
        static readonly CanvasPen PlusPen = CanvasPen.Create(White.WithAlpha(150));
        static readonly CanvasPen PlusGlyphPen = CanvasPen.Create(White.WithAlpha(240), 1.5);
        static readonly CanvasTextStyle IndexStyle = CanvasTextStyle.Create().WithFontSize(10).WithAlignment(CanvasAlignment.Center);
        static readonly CanvasBrush IndexBrush = CanvasBrush.Solid(White.WithAlpha(200));
        static readonly CanvasTextStyle BlockStyle = CanvasTextStyle.Create().WithFontSize(11).WithAlignment(CanvasAlignment.Center);
        static readonly CanvasPen OriginalPen = CanvasPen.Create(White.WithAlpha(110));
        static readonly CanvasBrush OriginalBrush = CanvasBrush.Solid(Color.FromArgb(255, 36, 36, 40));
        static readonly CanvasBrush LegacyBrush = CanvasBrush.Solid(White.WithAlpha(34));

        public Canvas(ITimelineLaneCanvasHost host, Decor decor)
        {
            mHost = host;
            mDecor = decor;
            mRows = Enumerable.Range(0, 3).Where(r => decor.Rows[r]).ToArray();
            if (!sSelections.TryGetValue(decor.PartId, out var selection))
                sSelections[decor.PartId] = selection = new Selection();
            mSelection = selection;
        }

        ICanvasTimeAxis Axis => mHost.TimeAxis;
        RetakeValue Current => mCommitted ?? mDecor.Stored ?? EmptyValue;
        static readonly RetakeValue EmptyValue = new([[], [], []]);
        bool ShowsPhonemes => mDecor.Phonemes.Count > 0;

        // —— 几何 ——

        // 音素条在最上面（紧贴宿主的波形栏 / 音符区，往上一看就对得上），三行在它下面。
        double StripTop => Pad;
        double RowsTop => StripTop + StripH + StripGap;
        double RowsBottom => Math.Max(RowsTop + mRows.Length, mHost.Height - Pad);
        double RowH => Math.Max(1, (RowsBottom - RowsTop - RowGap * (mRows.Length - 1)) / mRows.Length);
        double RowTop(int k) => RowsTop + k * (RowH + RowGap);

        // 第几行（mRows 里的序号）；y 在行区之外 = -1。
        int RowIndexAt(double y)
        {
            if (y < RowsTop || y > RowsBottom)
                return -1;
            return Math.Clamp((int)((y - RowsTop) / (RowH + RowGap)), 0, mRows.Length - 1);
        }

        int ClampedRowIndex(double y) => y < RowsTop ? 0 : y > RowsBottom ? mRows.Length - 1 : RowIndexAt(y);

        (double From, double To) Visible()
        {
            var visible = mHost.VisibleBounds;
            return visible.Width > 0 ? (visible.Left, visible.Right) : (0, mHost.Width);
        }

        // 底下那条的块（局部 tick）：音素，没有就音符。速度表一变换算器就换一份，按引用重算。
        IReadOnlyList<(double Start, double End, string Label)> Blocks()
        {
            var converter = Axis.TimeConverter;
            if (mBlocks == null || !ReferenceEquals(converter, mBlocksBy))
            {
                var source = ShowsPhonemes ? mDecor.Phonemes : mDecor.Notes;
                var seconds = source.SelectMany(b => new[] { b.Start, b.End }).ToArray();
                var ticks = seconds.Length > 0 ? converter.ToTicks(seconds) : [];
                mBlocks = source.Select((b, i) => (ticks[2 * i], ticks[2 * i + 1], b.Label)).ToList();
                mBlocksBy = converter;
            }
            return mBlocks;
        }

        int BlockAt(Point p)
        {
            if (p.Y < StripTop || p.Y > StripTop + StripH)
                return -1;
            double tick = Axis.XToTick(p.X);
            var blocks = Blocks();
            for (int i = 0; i < blocks.Count; i++)
                if (tick >= blocks[i].Start && tick < blocks[i].End)
                    return i;
            return -1;
        }

        // 吸附：离块的边界（音素 / 音符）SnapRadius 像素以内就落到边界上。
        double SnapTick(double x, bool free) => (free ? null : SnapTarget(x)) ?? Axis.XToTick(x);

        // x 附近会被吸附到的边界（局部 tick）；SnapRadius 像素内没有 = null。
        double? SnapTarget(double x)
        {
            double? best = null;
            double bestDx = SnapRadius;
            foreach (var (s, e, _) in Blocks())
                foreach (var b in new[] { s, e })
                {
                    double dx = Math.Abs(Axis.TickToX(b) - x);
                    if (dx <= bestDx)
                    {
                        best = b;
                        bestDx = dx;
                    }
                }
            return best;
        }

        RetakeSpan? SpanAt(int row, double tick)
        {
            foreach (var s in Current.Rows[row])
                if (tick >= s.Start && tick < s.End)
                    return s;
            return null;
        }

        bool HasSelection => !mSelection.IsEmpty;

        bool InSelection(int row, double tick) => mSelection.Rows[row] && mSelection.Intervals.Any(i => tick >= i.Start && tick < i.End);

        // —— 绘制 ——

        public void Render(ICanvasDrawing d)
        {
            if (mRows.Length == 0)
                return;
            var (from, to) = Visible();
            bool front = !mHost.IsBackground;
            var value = Current;
            mArrowRects.Clear();

            if (front)
                for (int k = 0; k < mRows.Length; k++)
                    d.FillRectangle(new Rect(from, RowTop(k), to - from, RowH), RowBrush, 3);

            for (int k = 0; k < mRows.Length; k++)
            {
                int row = mRows[k];
                double top = RowTop(k), h = RowH;
                // 底子：1.0 旧曲线的非零区域，灰块"旧版"。被段盖住的部分合成用的是段，旧版在那里不起作用——只画露出来的部分
                //   （段半透明，不减掉的话灰块会从底下透上来，重叠处看着像第三种状态）。
                IEnumerable<(double Start, double End)> exposed = LegacyRegions(row);
                foreach (var cover in value.Rows[row])
                    exposed = RetakeSpans.Subtract(exposed, cover.Start, cover.End);
                foreach (var (ls, le) in exposed.ToList())
                {
                    double x0 = Math.Max(from, Axis.TickToX(ls)), x1 = Math.Min(to, Axis.TickToX(le));
                    if (x1 <= x0)
                        continue;
                    var rect = new Rect(x0, top, x1 - x0, h);
                    d.FillRectangle(rect, LegacyBrush, 2);
                    string legacyLabel = L.Tr("Legacy take");
                    if (front && h >= 12 && d.MeasureText(legacyLabel, SmallCenter).Width <= rect.Width - 6)
                        d.DrawText(legacyLabel, rect, HintBrush, SmallCenter);
                }
                foreach (var s in value.Rows[row])
                {
                    if (SpanRect(k, s, from, to) is not { } rect)
                        continue;
                    // 原 take 段（seed 0：切回了原 take、留着历史，或盖住旧曲线）：深底 + 描边——声音就是原 take。
                    if (s.Seed == 0)
                    {
                        d.FillRectangle(rect, OriginalBrush, 2);
                        d.StrokeRectangle(rect, OriginalPen, 2);
                    }
                    else
                        d.FillRectangle(rect, CanvasBrush.Solid(SeedColor(s.Seed).WithAlpha(150)), 2);   // 背景态由宿主统一压暗，这里不再自己调淡
                    if (!front || h < 12)
                        continue;
                    // 编号居中；‹ › 挨在编号两侧。
                    //   编号槽定宽（按可能最宽的编号量），箭头位置不随编号宽窄变。"第几个 / 共几个"放编号下面一行（放得下才画）。
                    string label = TakeName(s);
                    double labelW = d.MeasureText(label, SmallCenter).Width;
                    double slotW = SlotWidth(d);
                    // 编号（与"第几个 / 共几个"）上下居中；箭头按方向常驻：往前 / 往后还有 take 的那一侧才画，平时只画尖角，
                    //   悬停在箭头上才出底块。
                    double aw = ArrowW, ah = BandH;
                    double total = slotW + 2 * (aw + ArrowGap);
                    if (h >= BandH + 4 && total + 8 <= rect.Width)
                    {
                        // 到头的一侧不画（位置照留，另一侧不挪）。
                        double cx = rect.Left + rect.Width / 2, y = rect.Top + (h - ah) / 2;
                        int at = IndexOfTake(s), last = s.Takes.Count - 1;
                        Rect? left = at > 0 ? new Rect(cx - total / 2, y, aw, ah) : null;
                        Rect? right = at < last ? new Rect(cx + total / 2 - aw, y, aw, ah) : null;
                        if (left is { } l)
                            DrawArrow(d, l, "‹", mHoverArrow == (k, s.Start, -1));
                        if (right is { } r)
                            DrawArrow(d, r, "›", mHoverArrow == (k, s.Start, +1));
                        mArrowRects[(k, s.Start)] = (left, right);
                    }
                    if (labelW > rect.Width - 6)
                        continue;
                    // 编号固定在正中；"第几个 / 共几个"画在它下面一行（不把编号往上挤），行高放得下才画。
                    d.DrawText(label, rect, TextBrush, SmallCenter);
                    double mid = rect.Top + h / 2;
                    if (HasHistory(s) && mid + 20 <= rect.Bottom)
                        d.DrawText($"{IndexOfTake(s)}/{s.Takes.Count - 1}", new Rect(rect.Left, mid + 7, rect.Width, 13), IndexBrush, IndexStyle);
                }
                if (front)
                {
                    if (mSelection.Rows[row])
                        foreach (var (s, e) in mSelection.Intervals)
                            DrawSelection(d, s, e, top, h, from, to);
                    if (h >= 12)
                        d.DrawText(L.Tr(RowNames[row]), new Rect(Math.Max(0, from) + 4, top + 1, 80, 14), LabelBrush, LabelStyle);
                }
            }
            if (!front)
                return;

            // 底下那条：音素块（还没合成出音素时是音符块，淡一些）。
            var blocks = Blocks();
            for (int i = 0; i < blocks.Count; i++)
            {
                double x0 = Math.Max(from, Axis.TickToX(blocks[i].Start)), x1 = Math.Min(to, Axis.TickToX(blocks[i].End));
                if (x1 - x0 < 1)
                    continue;
                var rect = new Rect(x0 + 1, StripTop, Math.Max(0, x1 - x0 - 2), StripH);   // 块间留 2 像素缝作分界
                bool lit = mPress == null && i == mHoverBlock;   // 悬停高亮只在没按着时出
                d.FillRectangle(rect, lit ? BlockHoverBrush : ShowsPhonemes ? BlockBrush : StaleBlockBrush, 3);
                string label = blocks[i].Label;
                if (label.Length > 0 && d.MeasureText(label, BlockStyle).Width <= rect.Width - 4)
                    d.DrawText(label, rect, TextBrush, BlockStyle);
            }

            // 音素条上的选区：只在从音素条选时画（按住音素条拖时跟着框实时变；选完按选区的时间范围），与行里同一种框、整段一个。
            if (mBox is { } framing)
            {
                if (mPress is { Kind: PressKind.Block })
                    DrawStripSelection(d, framing.Start, framing.End, from, to);
            }
            else if (HasSelection && mSelection.FromStrip)
            {
                foreach (var (s, e) in mSelection.Intervals)
                    DrawStripSelection(d, s, e, from, to);
            }

            // 行的"+ / −"：这一行加进 / 移出选区（区间不变）。
            for (int k = 0; k < mRows.Length; k++)
                if (RowButton(k) is { } button)
                    DrawRowButton(d, button.Rect, button.Plus, mHoverPlus == mRows[k]);

            // 悬停时会被吸附到的边界：只在指针所在这一行画一条短竖线。
            if (mPress == null && mSnapHint is { } snap)
            {
                double x = Math.Round(Axis.TickToX(snap.Tick)) + 0.5;
                double top = RowTop(snap.K);
                d.DrawLine(new Point(x, top + 2), new Point(x, top + RowH - 2), SnapPen);
            }

            // 拖动中的框。
            if (mBox is { } box)
                for (int k = box.First; k <= box.Last; k++)
                    DrawSelection(d, box.Start, box.End, RowTop(k), RowH, from, to);


            // 提示：什么都没有时一句话说明怎么用，放不下就不画。
            if (!HasSelection && mBox == null && mRows.All(r => value.Rows[r].Count == 0 && LegacyRegions(r).Count == 0))
            {
                string hint = L.Tr("Drag to select, then right-click to retake");
                double left = Math.Max(0, from), right = Math.Min(mHost.Width, to);
                if (d.MeasureText(hint, HintStyle).Width <= right - left - 2 * Pad && RowsBottom - RowsTop >= 16)
                    d.DrawText(hint, Rect.FromLTRB(left, RowsTop, right, RowsBottom), HintBrush, HintStyle);
            }
        }

        // 一段在第 k 行里露出来的矩形（按视野裁；左右各内缩 1 像素，相邻两段之间留 2 像素缝作分界——同 seed 不同历史的段也分得开）；
        //   完全看不见 = null。
        Rect? SpanRect(int k, RetakeSpan s, double from, double to)
        {
            double x0 = Math.Max(from, Axis.TickToX(s.Start) + 1), x1 = Math.Min(to, Axis.TickToX(s.End) - 1);
            return x1 > x0 ? new Rect(x0, RowTop(k), x1 - x0, RowH) : null;
        }

        // 摇过不止一个 take：常驻显示"第几个 / 共几个"（只摇过一个时不显示——不管当前是它还是原 take）。
        static bool HasHistory(RetakeSpan s) => s.Takes.Count >= 3;

        // 某段的 ‹ ›（上一次绘制时排好的位置，事件里复用；没画出来 / 到头了 = null）。
        (Rect? Left, Rect? Right)? ArrowsOf(int k, RetakeSpan s)
            => mArrowRects.TryGetValue((k, s.Start), out var a) ? a : null;

        // 箭头用两段线画（不用字形：字形带基线、行距，在按钮里总是偏下），按按钮几何中心对称。
        //   平时只画尖角；悬停在箭头上才出半透明白底（透出段自己的颜色）。
        static void DrawArrow(ICanvasDrawing d, Rect r, string glyph, bool hot)
        {
            if (hot)
                d.FillRectangle(r, ArrowHoverBrush, 4);
            double cx = r.Left + r.Width / 2, cy = r.Top + r.Height / 2;
            double w = Math.Min(r.Width, r.Height) * 0.14, hgt = Math.Min(r.Width, r.Height) * 0.24;
            double dir = glyph == "‹" ? -1 : 1;
            d.DrawPolyline([new Point(cx - dir * w, cy - hgt), new Point(cx + dir * w, cy), new Point(cx - dir * w, cy + hgt)], ArrowPen);
        }

        static int IndexOfTake(RetakeSpan s)
        {
            var takes = s.Takes;
            for (int i = 0; i < takes.Count; i++)
                if (takes[i] == s.Seed)
                    return i;
            return 0;
        }

        // 编号槽的宽度：最宽的可能编号（8 位十六进制 seed / "原 take"），量一次记住。
        double SlotWidth(ICanvasDrawing d)
        {
            if (mSlotWidth <= 0)
                mSlotWidth = Math.Max(d.MeasureText("#DDDDDDDD", SmallCenter).Width, d.MeasureText(L.Tr("Original take"), SmallCenter).Width);
            return mSlotWidth;
        }

        // 段上的编号："#3FA2C07B"（完整 seed，8 位十六进制）或"原 take"。"第几个 / 共几个"另起一行画（原 take 算第 0 个）。
        static string TakeName(RetakeSpan s) => s.Seed == 0 ? L.Tr("Original take") : $"#{s.Seed:X8}";

        // 音素条上的选框：与行里同一种框（左右与下面的行对齐），只把上边往上扩 StripSelectionLift 像素，
        //   给块上方留出空间，块本身不显得被框压窄。
        void DrawStripSelection(ICanvasDrawing d, double start, double end, double from, double to)
            => DrawSelection(d, start, end, StripTop - StripSelectionLift, StripH + StripSelectionLift, from, to);

        void DrawSelection(ICanvasDrawing d, double start, double end, double top, double h, double from, double to)
        {
            double x0 = Math.Max(from - 1, Axis.TickToX(start)), x1 = Math.Min(to + 1, Axis.TickToX(end));
            if (x1 <= x0)
                return;
            // 双层描边（外白粗、内深细），不铺底：落在什么颜色的段上都看得清。
            var rect = new Rect(x0 + 1, top + 1, Math.Max(0, x1 - x0 - 2), Math.Max(0, h - 2));
            d.StrokeRectangle(rect, SelectionPen, 3);
            d.StrokeRectangle(new Rect(rect.Left + 2, rect.Top + 2, Math.Max(0, rect.Width - 4), Math.Max(0, rect.Height - 4)), SelectionInnerPen, 2);
        }

        static Color SeedColor(uint seed) => FromHsv(RetakeSpans.Hue(seed), 0.55, 0.85);

        static Color FromHsv(double h, double s, double v)
        {
            double c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c;
            var (r, g, b) = (h / 60) switch
            {
                < 1 => (c, x, 0.0),
                < 2 => (x, c, 0.0),
                < 3 => (0.0, c, x),
                < 4 => (0.0, x, c),
                < 5 => (x, 0.0, c),
                _ => (c, 0.0, x),
            };
            static byte B(double u) => (byte)Math.Round(Math.Clamp(u, 0, 1) * 255);
            return Color.FromRgb(B(r + m), B(g + m), B(b + m));
        }

        // —— 鼠标 ——

        enum PressKind { Block, Span, Empty }

        sealed class Press
        {
            public required PressKind Kind;
            public required Point Start;        // 只用来判断拖没拖过阈值（屏幕距离）
            public required double StartTick;   // 按下处的局部 tick：框的起点按它算——拖动中视图会滚动，记像素就漂了
            public int RowIndex = -1;          // mRows 里的序号（Span / Empty）
            public int Block = -1;
            public RetakeSpan Span;
            public bool Dragging;
        }

        // 一块选区：mRows 里第 First..Last 行 × [Start, End)（局部 tick）。
        readonly record struct Box(int First, int Last, double Start, double End);

        public void OnMouseDown(CanvasMouseButtonEvent e)
        {
            if (mPress != null)
            {
                e.Handled = true;   // 拖动中又按别的键：吞掉
                return;
            }
            if (mHost.IsBackground || mRows.Length == 0 || e.Modifiers.HasFlag(CanvasModifierKeys.Shift))
                return;   // 叠在下面不接；Shift 归宿主（拉范围选区 / 范围菜单）
            var p = e.Position;
            if (e.Button == CanvasMouseButton.Secondary)
            {
                if (ContextTarget(p) is { } blockMenu)
                {
                    e.Handled = true;
                    ShowMenu(blockMenu, p);
                }
                return;
            }
            if (e.Button != CanvasMouseButton.Primary)
                return;
            // 行的"+ / −"：这一行加进 / 移出选区（区间不变）。
            if (PlusAt(p) is var plusRow and >= 0)
            {
                e.Handled = true;
                mSelection.Rows[plusRow] = !mSelection.Rows[plusRow];
                mHoverPlus = -1;
                mHost.Invalidate();
                return;
            }
            bool retakeNow = e.IsDoubleClick;   // 双击块 / 段 = 选中并直接重摇
            if (BlockAt(p) is var block and >= 0)
            {
                e.Handled = true;
                if (retakeNow)
                {
                    Select(BlockBox(block, block), add: false, fromStrip: true);
                    Apply(restore: false);
                    return;
                }
                BeginPress(new Press { Kind = PressKind.Block, Start = p, StartTick = Axis.XToTick(p.X), Block = block });
                return;
            }
            int k = RowIndexAt(p.Y);
            if (k < 0)
                return;
            if (SpanAt(mRows[k], Axis.XToTick(p.X)) is { } span)
            {
                e.Handled = true;
                // 编号两侧的 ‹ ›：在摇过的 take 之间切换。
                if (ArrowsOf(k, span) is { } arrows)
                {
                    if (arrows.Left is { } l && l.Contains(p))
                    {
                        StepTake(mRows[k], span, -1);
                        return;
                    }
                    if (arrows.Right is { } r && r.Contains(p))
                    {
                        StepTake(mRows[k], span, +1);
                        return;
                    }
                }
                if (retakeNow)
                {
                    Select(new Box(k, k, span.Start, span.End), add: false);
                    Apply(restore: false);
                    return;
                }
                BeginPress(new Press { Kind = PressKind.Span, Start = p, StartTick = Axis.XToTick(p.X), RowIndex = k, Span = span });
                return;
            }
            // 露出来的旧版块：同段一样——单击选中这一块（这一行）、双击选中并重录、拖动框选。
            if (ExposedLegacyAt(mRows[k], Axis.XToTick(p.X)) is { } legacy)
            {
                e.Handled = true;
                if (retakeNow)
                {
                    Select(new Box(k, k, legacy.Start, legacy.End), add: false);
                    Apply(restore: false);
                    return;
                }
                BeginPress(new Press { Kind = PressKind.Span, Start = p, StartTick = Axis.XToTick(p.X), RowIndex = k,
                    Span = new RetakeSpan(legacy.Start, legacy.End, 0) });
                return;
            }
            // 空白：先不接（单击交给宿主），拖过阈值再在移动里认领。
            BeginPress(new Press { Kind = PressKind.Empty, Start = p, StartTick = Axis.XToTick(p.X), RowIndex = k });
        }

        // 按下就开始一次新的选择：旧选区当场清掉（不等松手）。
        void BeginPress(Press press)
        {
            mPress = press;
            // 按下音素块：当场就显示这一块的选区（不等拖动 / 松手）。
            if (press.Kind == PressKind.Block)
            {
                mBox = BlockBox(press.Block, press.Block);
                mHost.Invalidate();
            }
            if (HasSelection)
            {
                mSelection.Clear();
                mHost.Invalidate();
            }
        }

        public void OnMouseMove(CanvasMouseEvent e)
        {
            var p = e.Position;
            if (mPress is { } press)
            {
                if (!press.Dragging && Distance(p, press.Start) >= DragThreshold)
                    press.Dragging = true;
                if (press.Dragging)
                {
                    // 拖着框选时锁住画布：合成完一块会让宿主重新声明（音素条更新），不锁就会换实例、把这次拖动丢掉。
                    mEdit ??= mHost.EditScope();
                    e.Handled = true;   // 认领这次拖动（空白处按下时还没认领）
                    mBox = BoxFrom(press, p, e.Modifiers.HasFlag(CanvasModifierKeys.Alt));
                    mHost.Invalidate();
                }
                return;
            }
            mPointer = p;
            mAlt = e.Modifiers.HasFlag(CanvasModifierKeys.Alt);
            UpdateHover(p, mAlt);
        }

        // 悬停状态按指针位置重算（移动时；松手后也要按松手的位置重算，否则还停在按下前悬停的那一块上）。
        void UpdateHover(Point p, bool free = false)
        {
            int hoverBlock = mHost.IsBackground ? -1 : BlockAt(p);
            int hoverPlus = mHost.IsBackground ? -1 : PlusAt(p);
            (int, double)? hoverSpan = null;
            (int, double, int)? hoverArrow = null;
            (int, double)? snapHint = null;
            // 指针停在某一行、横向落在选区的时间范围里：那一行出"+"（没选中）或"−"（选中了）。
            int hoverSelRow = -1;
            if (!mHost.IsBackground && mPress == null && HasSelection && RowIndexAt(p.Y) is var sk and >= 0
                && Axis.XToTick(p.X) is var tick && mSelection.Intervals.Any(i => tick >= i.Start && tick < i.End))
                hoverSelRow = mRows[sk];
            if (!mHost.IsBackground && hoverPlus < 0 && RowIndexAt(p.Y) is var k and >= 0)
            {
                if (SpanAt(mRows[k], Axis.XToTick(p.X)) is { } span)
                {
                    hoverSpan = (k, span.Start);
                    if (ArrowsOf(k, span) is { } a)
                        hoverArrow = a.Left is { } l && l.Contains(p) ? (k, span.Start, -1) : a.Right is { } r && r.Contains(p) ? (k, span.Start, +1) : null;
                }
                // 会被吸附到某条音素边界：在这一行里那条边界上画一条短竖线（按着 Alt 不吸附，也就不画；指着箭头时不画）。
                if (!free && hoverArrow == null && SnapTarget(p.X) is { } target)
                    snapHint = (k, target);
            }
            if (hoverBlock != mHoverBlock || hoverSpan != mHoverSpan || hoverArrow != mHoverArrow || snapHint != mSnapHint
                || hoverPlus != mHoverPlus || hoverSelRow != mHoverSelRow)
            {
                mHoverBlock = hoverBlock;
                mHoverPlus = hoverPlus;
                mHoverSelRow = hoverSelRow;
                mHoverSpan = hoverSpan;
                mHoverArrow = hoverArrow;
                mSnapHint = snapHint;
                mHost.Invalidate();
            }
        }

        public void OnMouseUp(CanvasMouseButtonEvent e)
        {
            if (e.Button != CanvasMouseButton.Primary || mPress is not { } press)
                return;
            mPress = null;
            EndEditScope();
            if (press.Dragging)
            {
                if (mBox is { } box)
                    Select(box, add: false, fromStrip: press.Kind == PressKind.Block);
                mBox = null;
                UpdateHover(e.Position);
                mHost.Invalidate();
                return;
            }
            mBox = null;
            UpdateHover(e.Position);
            // 单击只选中（重摇太容易误触）；重摇 = 右键菜单 / 双击。
            switch (press.Kind)
            {
                case PressKind.Block:
                    Select(BlockBox(press.Block, press.Block), add: false, fromStrip: true);
                    break;
                case PressKind.Span:
                    var s = press.Span;
                    Select(new Box(press.RowIndex, press.RowIndex, s.Start, s.End), add: false);
                    break;
                case PressKind.Empty when e.IsClick:   // 别人认领走时补发的抬起 IsClick = false，不算点击
                    mSelection.Clear();
                    break;
            }
            mHost.Invalidate();
        }

        public void OnMouseLeave(CanvasMouseEvent e)
        {
            mPointer = null;
            if (mHoverBlock >= 0 || mHoverSpan != null || mHoverArrow != null || mSnapHint != null || mHoverPlus >= 0 || mHoverSelRow >= 0)
            {
                mHoverBlock = -1;
                mHoverPlus = -1;
                mHoverSelRow = -1;
                mSnapHint = null;
                mHoverSpan = null;
                mHoverArrow = null;
                mHost.Invalidate();
            }
        }

        void EndEditScope()
        {
            mEdit?.Dispose();
            mEdit = null;
        }

        static double Distance(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

        Box BoxFrom(Press press, Point p, bool free)
        {
            // 起点按按下时记的 tick（换到当前视图的 x 再吸附），终点按指针当前位置。
            double startX = Axis.TickToX(press.StartTick);
            if (press.Kind == PressKind.Block)
            {
                // 在音素条上拖：按整块选，三行全选。
                double now = Axis.XToTick(p.X);
                double t0 = Math.Min(press.StartTick, now), t1 = Math.Max(press.StartTick, now);
                var blocks = Blocks();
                var hit = Enumerable.Range(0, blocks.Count).Where(i => blocks[i].End > t0 && blocks[i].Start <= t1).ToList();
                return hit.Count > 0 ? BlockBox(hit[0], hit[^1]) : BlockBox(press.Block, press.Block);
            }
            int a = press.RowIndex, b = ClampedRowIndex(p.Y);
            double s = free ? press.StartTick : SnapTick(startX, false), e = SnapTick(p.X, free);
            return new Box(Math.Min(a, b), Math.Max(a, b), Math.Min(s, e), Math.Max(s, e));
        }

        Box BlockBox(int first, int last)
        {
            var blocks = Blocks();
            return new Box(0, mRows.Length - 1, blocks[first].Start, blocks[last].End);
        }

        // 选中一块：add = false 时替换（区间 = 这一块、行 = 框到的行）；add = true 时区间并进来、行也并进来。
        //   fromStrip = 从音素条选的（音素条上也画选框）。
        void Select(Box box, bool add, bool fromStrip = false)
        {
            if (!(box.End > box.Start))
                return;
            if (!add)
                mSelection.Clear();
            mSelection.FromStrip = fromStrip;
            mSelection.Intervals = RetakeSpans.Union(mSelection.Intervals.Append((box.Start, box.End)));
            for (int k = box.First; k <= box.Last; k++)
                mSelection.Rows[mRows[k]] = true;
        }

        // 行的"+ / −"：指针停在某一行、横向落在选区的时间范围里时，那一行才出——没选中出"+"（这一行也选上同样的区间），
        //   选中了出"−"（这一行移出选区；只剩这一行时不出）。放在选区（各段区间的总范围）在视野里那部分的正中、这一行竖向正中，
        //   实心按钮直接盖在段编号上。返回 (按钮, 是不是"+")。
        (Rect Rect, bool Plus)? RowButton(int k)
        {
            if (RowH < 14)
                return null;
            // 都只在悬停时出：指针停在这一行、横向落在选区的时间范围里。
            if (!HasSelection || mPress != null || mHoverSelRow != mRows[k])
                return null;
            bool plus = !mSelection.Rows[mRows[k]];
            if (!plus && mRows.Count(r => mSelection.Rows[r]) < 2)
                return null;   // 只剩这一行：不出"−"（去掉就没选区了，清选区用单击空白 / Esc）
            double start = mSelection.Intervals[0].Start, end = mSelection.Intervals[^1].End;
            var (from, to) = Visible();
            double x0 = Math.Max(from, Axis.TickToX(start)), x1 = Math.Min(to, Axis.TickToX(end));
            // 这一行选区的正中（点了音素后指针通常在中间，往下一滑就点到）；离选框的边至少 ButtonInset。
            double size = Math.Min(PlusSize, RowH - 2 * ButtonInset);
            if (size < 10 || x1 - x0 < size + 2 * ButtonInset)
                return null;
            double cx = (x0 + x1) / 2, mid = RowTop(k) + RowH / 2;
            return (new Rect(cx - size / 2, mid - size / 2, size, size), plus);
        }

        // 指针下的"+ / −"是哪一行的（RetakeRow 下标）；没有 / 正在拖 = -1。
        int PlusAt(Point p)
        {
            if (mPress != null)
                return -1;
            for (int k = 0; k < mRows.Length; k++)
                if (RowButton(k) is { } b && b.Rect.Contains(p))
                    return mRows[k];
            return -1;
        }

        // 实心深底 + 浅色边与符号（半透明会透出底下段的分界与颜色交界，看着像被切开）。悬停时底变亮一档。
        static void DrawRowButton(ICanvasDrawing d, Rect r, bool plus, bool hot)
        {
            d.FillRectangle(r, hot ? PlusHoverBrush : PlusBrush, 4);
            d.StrokeRectangle(r, PlusPen, 4);
            double cx = r.Left + r.Width / 2, cy = r.Top + r.Height / 2, a = r.Width * 0.26;
            d.DrawLine(new Point(cx - a, cy), new Point(cx + a, cy), PlusGlyphPen);
            if (plus)
                d.DrawLine(new Point(cx, cy - a), new Point(cx, cy + a), PlusGlyphPen);
        }

        // —— 右键菜单 ——

        // 右键的对象：选区里 = 整个选区；段 = 选中这一段；块 = 选中这一块（三行）；露出来的旧版 = 选中这一块旧版（这一行）。
        //   都不是 = 不接（交给宿主）。返回 (是不是块, 指针所在这一行（RetakeRow 下标；有旧曲线时菜单给"清除此行旧版"；块 = -1）)。
        (bool Block, int LegacyRow)? ContextTarget(Point p)
        {
            if (BlockAt(p) is var block and >= 0)
            {
                // 右键的块落在现有选区里：菜单作用于整个选区（不改成只选这一块）。
                var b = Blocks()[block];
                if (!(HasSelection && mSelection.Intervals.Any(i => b.End > i.Start && b.Start < i.End)))
                    Select(BlockBox(block, block), add: false, fromStrip: true);
                return (true, -1);
            }
            int k = RowIndexAt(p.Y);
            if (k < 0)
                return null;
            int row = mRows[k];
            double tick = Axis.XToTick(p.X);
            var span = SpanAt(row, tick);
            var legacy = span == null ? ExposedLegacyAt(row, tick) : null;
            if (InSelection(row, tick))
                return (false, row);
            if (span is { } s)
            {
                Select(new Box(k, k, s.Start, s.End), add: false);
                return (false, row);
            }
            if (legacy is { } l)
            {
                Select(new Box(k, k, l.Start, l.End), add: false);
                return (false, row);
            }
            // 空白处：有旧曲线可清就接（只给清除旧版的项，选区清掉——重录 / 恢复原版要先有选区），没有可做的就交给宿主。
            if (LegacyRegions(row).Count > 0 || mRows.Count(r => LegacyRegions(r).Count > 0) >= 2)
            {
                mSelection.Clear();
                return (false, row);
            }
            return null;
        }

        // 某一行在 tick 处露出来的旧版块（没被段盖住的那部分）；没有 = null。
        (double Start, double End)? ExposedLegacyAt(int row, double tick)
        {
            IEnumerable<(double Start, double End)> exposed = LegacyRegions(row);
            foreach (var cover in Current.Rows[row])
                exposed = RetakeSpans.Subtract(exposed, cover.Start, cover.End);
            foreach (var r in exposed)
                if (tick >= r.Start && tick < r.End)
                    return r;
            return null;
        }

        const string RetakeCommand = "retake";
        const string RestoreCommand = "restore";
        const string RowCommand = "row:";
        const string ClearLegacyRowCommand = "clear-legacy:";
        const string ClearLegacyAllCommand = "clear-legacy-all";

        async void ShowMenu((bool Block, int LegacyRow) target, Point p)
        {
            mHost.Invalidate();
            var items = new List<ComboBoxItem>();
            if (HasSelection)   // 空白处右键时没有选区：只给清除旧版的项
            {
                items.Add(new ComboBoxItem(PropertyValue.Create(RetakeCommand), L.Tr("Retake")));
                if (target.Block && mRows.Length > 1)
                    foreach (int row in mRows)
                        items.Add(new ComboBoxItem(PropertyValue.Create(RowCommand + row), L.Tr("Retake " + RowNames[row].ToLowerInvariant())));
                items.Add(ComboBoxItem.Separator());
                items.Add(new ComboBoxItem(PropertyValue.Create(RestoreCommand), L.Tr("Restore original take")));
            }
            // 旧曲线（不论有没有被段盖住）：右键所在的行有就给"清除此行旧版"；有旧曲线的行加起来——行里右键时两行以上、
            //   音素条上右键时一行以上——给"清除所有旧版"。
            bool rowHasLegacy = target.LegacyRow >= 0 && LegacyRegions(target.LegacyRow).Count > 0;
            int legacyRows = mRows.Count(r => LegacyRegions(r).Count > 0);
            bool offerAll = target.Block ? legacyRows >= 1 : legacyRows >= 2;
            if ((rowHasLegacy || offerAll) && items.Count > 0)
                items.Add(ComboBoxItem.Separator());
            if (rowHasLegacy)
                items.Add(new ComboBoxItem(PropertyValue.Create(ClearLegacyRowCommand + target.LegacyRow), L.Tr("Clear legacy takes in this row")));
            if (offerAll)
                items.Add(new ComboBoxItem(PropertyValue.Create(ClearLegacyAllCommand), L.Tr("Clear all legacy takes")));
            var picked = await mHost.PopupMenu(new Rect(p.X, p.Y, 0, 0), items);
            if (picked is not { } v || !v.ToString(out var command))
                return;
            if (command == RetakeCommand)
                Apply(restore: false);
            else if (command == RestoreCommand)
                Apply(restore: true);
            else if (command.StartsWith(RowCommand, StringComparison.Ordinal) && int.TryParse(command[RowCommand.Length..], out int only))
                Apply(restore: false, only);
            else if (command.StartsWith(ClearLegacyRowCommand, StringComparison.Ordinal) && int.TryParse(command[ClearLegacyRowCommand.Length..], out int legacyRow))
                ClearLegacy([legacyRow]);
            else if (command == ClearLegacyAllCommand)
                ClearLegacy(mRows);
        }

        // 清除这几行的旧版：标记已清除（底子回到全 0），并去掉专为盖住旧版而放的原版段（seed 0、没有历史）——已经用不着了。
        //   改动范围 = 这几行旧版原来的区域（那里的声音从旧版变成原版）。
        void ClearLegacy(IEnumerable<int> rows)
        {
            var value = Current;
            var spans = value.Rows.ToArray();
            var cleared = Enumerable.Range(0, 3).Select(value.IsLegacyCleared).ToArray();
            var changed = new List<(double Start, double End)>();
            foreach (int row in rows)
            {
                var regions = LegacyRegions(row);
                if (regions.Count == 0)
                    continue;
                changed.AddRange(regions);
                cleared[row] = true;
                spans[row] = spans[row].Where(s => !(s.Seed == 0 && s.Takes.Count <= 1)).ToList();
            }
            if (changed.Count == 0)
                return;
            mSelection.Clear();
            Commit(new RetakeValue(spans, cleared), changed);
        }

        // —— 键盘 ——

        // Alt 按下 / 抬起：吸附开关变了，悬停那条"会吸附到这里"的短竖线跟着刷新（不吞这个键）。
        //   只在画布有焦点时收得到（宿主的按键只发给有焦点的画布）。
        void AltChanged(bool down)
        {
            mAlt = down;
            if (mPointer is { } p && mPress == null)
                UpdateHover(p, mAlt);
        }

        public void OnKeyUp(CanvasKeyEvent e)
        {
            if (e.Key == CanvasKey.Alt)
                AltChanged(false);
        }

        public void OnKeyDown(CanvasKeyEvent e)
        {
            if (e.Key == CanvasKey.Alt)
            {
                AltChanged(true);
                return;
            }
            if (e.Key == CanvasKey.Escape)
            {
                if (mPress != null)
                {
                    mPress = null;
                    mBox = null;
                    EndEditScope();
                    e.Handled = true;
                }
                else if (HasSelection)
                {
                    mSelection.Clear();
                    e.Handled = true;
                }
                mHost.Invalidate();
            }
            else if (e.Key == CanvasKey.Delete && HasSelection && mPress == null)
            {
                e.Handled = true;
                Apply(restore: true);
            }
        }

        // —— 改值 ——

        // 对选区落值：重录 = 选中的行共用一个新 seed（与这些行里挨着的段拉开颜色），每行的新 take 接着各自所在那一段的历史往后记；
        //   恢复原 take = 段连历史一起去掉。onlyRow ≥ 0 = 只动这一行。
        void Apply(bool restore, int onlyRow = -1)
        {
            if (!HasSelection)
                return;
            var rows = Current.Rows.ToArray();
            var intervals = mSelection.Intervals;
            var changed = new List<(double Start, double End)>();
            var targets = mRows.Where(r => mSelection.Rows[r] && (onlyRow < 0 || r == onlyRow)).ToList();
            // 一起重录的几行共用一个新 seed：同色同号，看得出是同一次重录。三个模型的噪声各带不同的盐（DiffSingerNoise 的 stage），
            //   同一个 seed 在各行产生的噪声互不相关，声音上与各用各的没有区别。颜色与所有选中行里挨着的段拉开。
            uint seed = 0;
            if (!restore)
            {
                var avoid = targets.SelectMany(r => intervals.SelectMany(i => RetakeSpans.Touching(rows[r], i.Start, i.End))).Select(s => s.Seed).ToHashSet();
                seed = RetakeSpans.PickSeed(() => (uint)sRandom.NextInt64(1, (long)uint.MaxValue + 1), avoid);
            }
            foreach (int row in targets)
            {
                foreach (var (s, e) in intervals)
                {
                    if (restore)
                    {
                        // 恢复原 take：段挖掉露出底子；底子是旧曲线（非零）的那部分再放显式的原 take 盖住它。
                        rows[row] = RetakeSpans.Assign(rows[row], s, e, 0);
                        foreach (var (ls, le) in LegacyRegions(row))
                            if (Math.Max(s, ls) < Math.Min(e, le))
                                rows[row] = RetakeSpans.Assign(rows[row], Math.Max(s, ls), Math.Min(e, le), 0, null, explicitZero: true);
                    }
                    else
                    {
                        rows[row] = RetakeSpans.Assign(rows[row], s, e, seed, RetakeSpans.HistoryForNewTake(rows[row], s, e, seed));
                    }
                    changed.Add((s, e));
                }
            }
            Commit(Current with { Rows = rows }, changed);
        }

        // 在一段摇过的 take 之间切换（不摇新的）。
        void StepTake(int row, RetakeSpan span, int dir)
        {
            if (RetakeSpans.Step(span, dir) is not { } stepped)
                return;
            var rows = Current.Rows.ToArray();
            rows[row] = RetakeSpans.Assign(rows[row], span.Start, span.End, stepped.Seed, stepped.History);
            Commit(Current with { Rows = rows }, [(span.Start, span.End)]);
        }

        void Commit(RetakeValue next, List<(double Start, double End)> changed)
        {
            if (changed.Count == 0)
                return;
            // 底子（旧曲线）不随画布变，只有改了的这几段声音会变。被拒（实例已作废 / 别处有编辑在进行）就保留原值。
            if (mHost.CommitValue(Write(next), RetakeSpans.Union(changed).Select(i => new Range(i.Start, i.End)).ToList()))
                mCommitted = next;
            mHost.Invalidate();
        }

        // —— 底子：1.0 种子曲线的非零区域（局部 tick），画成"旧 take"块；不管 seed 怎么变，连着非零的算一块 ——

        IReadOnlyList<(double Start, double End)> LegacyRegions(int row)
        {
            if (Current.IsLegacyCleared(row))
                return [];   // 这一行的旧版已清除
            var converter = Axis.TimeConverter;
            if (mLegacyRegions == null || !ReferenceEquals(converter, mLegacyBy))
            {
                mLegacyRegions = new List<(double Start, double End)>[3];
                for (int r = 0; r < 3; r++)
                {
                    if (mDecor.Legacy[r] is not { } legacy || legacy.Seeds.Length == 0 || legacy.Seeds.All(s => s == 0))
                    {
                        mLegacyRegions[r] = [];
                        continue;
                    }
                    var seconds = Enumerable.Range(0, legacy.Seeds.Length).Select(i => legacy.Start + legacy.Step * i).ToArray();
                    var nonzero = legacy.Seeds.Select(s => s == 0 ? 0u : 1u).ToArray();
                    mLegacyRegions[r] = RetakeSpans.FromSamples(converter.ToTicks(seconds), nonzero).Select(s => (s.Start, s.End)).ToList();
                }
                mLegacyBy = converter;
            }
            return mLegacyRegions[row];
        }

        readonly ITimelineLaneCanvasHost mHost;
        readonly Decor mDecor;
        readonly int[] mRows;              // 有的那几类（RetakeRow 下标），自上而下
        readonly Selection mSelection;     // 按 part 共享（见 sSelections）
        RetakeValue? mCommitted;
        List<(double Start, double End)>[]? mLegacyRegions;
        ITimeConverter? mLegacyBy;
        List<(double Start, double End, string Label)>? mBlocks;
        ITimeConverter? mBlocksBy;
        Press? mPress;
        Box? mBox;
        IDisposable? mEdit;
        int mHoverBlock = -1;
        (int K, double Start)? mHoverSpan;   // 悬停的段：第几行（mRows 序号）+ 起点
        (int K, double Start, int Dir)? mHoverArrow;
        (int K, double Tick)? mSnapHint;     // 悬停时会被吸附到的边界：第几行 + 边界（局部 tick）
        int mHoverPlus = -1;                 // 悬停的"+ / −"是哪一行的（RetakeRow 下标）
        int mHoverSelRow = -1;               // 指针停在哪个选中行的选区里（那一行出"−"）
        Point? mPointer;                     // 指针最后的位置（在画布里时），Alt 变化时据此重算悬停
        bool mAlt;
        readonly Dictionary<(int K, double Start), (Rect? Left, Rect? Right)> mArrowRects = [];   // 上一次绘制排好的 ‹ ›
        double mSlotWidth;
    }
}
