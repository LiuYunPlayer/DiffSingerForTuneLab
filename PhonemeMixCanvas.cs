using System;
using System.Collections.Generic;
using System.Linq;
using TuneLab.Foundation;
using TuneLab.SDK;

namespace DiffSingerForTuneLab;

// 音素混合一槽的画布：一块画布同时编辑目标音素、目标语言与音素内比例包络（值形状见 PhonemeMixLayers）。
//
// 布局（上下对应曲线的含义：越往上越接近目标音素、越往下越接近原音素）：
//   · 顶部条：右对齐 = 语言下拉框（按文字实际宽度，单击弹出菜单；单语言声库不显示），其左的整段 = 目标音素框
//     （文字左对齐，悬停高亮整框，单击弹出文本框改；空时显示占位提示）。
//   · 曲线区：包络曲线（单调 Hermite，与合成采样同一个函数）。没加点时淡淡画出 part 级「音素混合 k」曲线在本音素内的值——
//     那正是此时生效的比例。没有目标音素时曲线改用灰色（混合不生效）——不压暗：参数面板里压暗是宿主表示「作背景」的方式，
//     两者不能混。波形由宿主画在参数面板底下，画布不再画。
//   · 底部条：原音素。
// 画布 lane（CanvasLaneConfig，只在钢琴窗下方的参数面板里，每个音素一块；侧栏里宿主只显示摘要 + 编辑按钮）：
//   整块就是音素的显示时间段，x ↔ 秒经宿主换算、逐列采样，速度变化处与合成一致。按尺寸排版——矮了先去底部条、再去顶部条，
//   窄到目标音素与语言两框并排放不下时，顶部条收成一个按钮，单击弹菜单改目标音素 / 选语言。
// 曲线编辑照宿主 pitch 锚点工具（PianoScrollViewOperation 的 Anchor 分支）：
//   · 有选中锚点、指针不在锚点上时，悬浮显示"在指针处插一个点"后的预览曲线（白色细线）；单击落下该点（只选中它）并直接拖动。
//   · 没有选中时：左键在空白处拖 = 框选（Ctrl 追加）；双击空白处 = 插入锚点、选中并直接拖动。
//   · 按住锚点拖：带抓取偏移，选中的锚点一起移，可越过相邻点（按 t 重排，落在别的点同一 t 上就替换它），整组在边界一起停住。
//     单击锚点 = 只选它；Ctrl+单击 = 加选 / 减选。
//   · 右键：先取消全部选中，命中锚点就删掉；不松手横向拖动则擦除扫过的锚点。Delete / Backspace 删除选中的锚点。
//     Esc 取消进行中的操作。
//   · 点可以加在任意位置，首点之前延续首点的值、末点之后延续末点的值。没有点 = 跟随 part 曲线（此时只画那条曲线）；
//     点删光（右键 / 擦除 / Delete）即回到跟随曲线，目标音素与语言保留（宿主的「重置为默认」会连它们一起清掉）。
// 宿主约定：值在声明时给（不读回），草稿自己记；值一变宿主作废实例、按新声明重建——选中状态因此放在插件级（按 Key 记）。
public static class PhonemeMixCanvas
{
    // 声明时按值捕获的上下文（视图是调用级的、不得留存）。任一项缺省就不画那一项。
    //   Symbol = 原音素；Curve = part 曲线取样（未设包络时作背景），按全局秒、画的时候逐列按秒取；
    //   Languages = 可选语言 (id, 显示名)，null = 单语言、不显示语言框；Key = 画布身份（记锚点选中状态），null = 不记（多选）。
    public sealed record Decor(string? Symbol, SampledCurve? Curve,
        IReadOnlyList<(string Id, string Display)>? Languages, string? Key)
    {
        public static readonly Decor None = new(null, null, null, null);
    }

    // 每次声明现建（工厂很便宜）。values = 各选中音素这一槽的生效值（null = 未设；没存新值的音素已按 1.0 平铺键兜底，
    //   见 PhonemeMixLayers.Effective——画布没有默认值，未设的兜底由插件在读值时做）。摘要（侧栏那一行）在这里按值算好；
    //   画布本身只在参数面板里、永远只对应一个音素，所以只有侧栏多选时才会有多个值。
    public static CanvasLaneConfig CreateConfig(Decor decor, IReadOnlyList<MixLayer?> values)
    {
        var common = Common(values, out bool mixed);
        return CanvasLaneConfig.Create(host => new Canvas(host, decor, common))
            .WithSummary(Summary(decor.Symbol, common, mixed));
    }

    static string Summary(string? symbol, MixLayer? layer, bool mixed)
    {
        if (mixed)
            return L.Tr("(Multiple)");
        if (layer is not { Target.Length: > 0 })
            return L.Tr("No target");
        string pair = symbol is { Length: > 0 } ? $"{symbol} → {layer.Target}" : layer.Target;
        return layer.Points is { } p ? $"{pair} · " + string.Format(L.Tr("{0} points"), p.Length) : $"{pair} · " + L.Tr("Follow curve");
    }

    // 各对象的值是否一致：一致返回那个值（可为 null = 都未设），不一致 mixed = true。
    static MixLayer? Common(IReadOnlyList<MixLayer?> values, out bool mixed)
    {
        mixed = false;
        if (values.Count == 0)
            return null;
        var first = values[0];
        foreach (var v in values)
        {
            if (!Equals(first, v))
            {
                mixed = true;
                return null;
            }
        }
        return first;
    }

    static readonly Dictionary<string, HashSet<EnvelopePoint>> sSelection = [];

    sealed class Canvas : ICanvasControl
    {
        const double TextPad = 4;           // 文字的左边距
        const double StripH = 24;           // 顶部条（目标音素 + 语言）
        const double BottomStripH = 20;     // 底部条（原音素）
        const double TopMinHeight = 48;     // 矮于此不画顶部条（只剩曲线）
        const double BottomMinHeight = 96;  // 矮于此不画底部条
        const double DotRadius = 2.5;       // 同宿主锚点：实心点
        const double RingRadius = 5.5;      // 选中 / 悬停的外环
        const double HitRadius = 6;         // 同宿主锚点命中半径
        const double BoxGap = 6;            // 顶部条两框之间至少留的空
        const double EditMinWidth = 80;     // 改目标音素的弹出文本框至少这么宽（可以超出画布）

        // 样式都是不可变对象，建一次复用。
        static readonly Color Purple = Color.FromArgb(255, 186, 104, 200);     // 同 MixColors 的紫：与「音素混合」曲线一家
        static readonly Color White = Color.FromRgb(255, 255, 255);
        static readonly CanvasPen GridPen = CanvasPen.Create(White.WithAlpha(28));
        static readonly Color Grey = Color.FromRgb(150, 150, 150);              // 没有目标音素（混合不生效）时的曲线色
        static readonly CanvasPen HoverRingPen = CanvasPen.Create(White);
        static readonly CanvasPen PreviewPen = CanvasPen.Create(White);
        static readonly CanvasPen SelectionPen = CanvasPen.Create(Color.FromRgb(115, 194, 229));
        static readonly CanvasBrush TextBrush = CanvasBrush.Solid(White.WithAlpha(230));
        static readonly CanvasBrush HintBrush = CanvasBrush.Solid(White.WithAlpha(120));
        static readonly CanvasBrush PlaceholderBrush = CanvasBrush.Solid(White.WithAlpha(170));   // 「目标」占位字：比提示亮，招人去点
        static readonly CanvasBrush BoxBrush = CanvasBrush.Solid(White.WithAlpha(38));
        static readonly CanvasBrush BoxHoverBrush = CanvasBrush.Solid(White.WithAlpha(60));
        static readonly CanvasBrush SelectionBrush = CanvasBrush.Solid(Color.FromArgb(64, 115, 194, 229));
        static readonly CanvasTextStyle TargetStyle = CanvasTextStyle.Create().WithFontSize(14).WithAlignment(CanvasAlignment.LeftCenter);
        static readonly CanvasTextStyle LabelStyle = CanvasTextStyle.Create().WithAlignment(CanvasAlignment.LeftCenter);   // 字号随宿主
        static readonly CanvasTextStyle SmallStyle = CanvasTextStyle.Create().WithFontSize(11).WithAlignment(CanvasAlignment.LeftCenter);
        static readonly CanvasTextStyle ValueStyle = CanvasTextStyle.Create().WithFontSize(11).WithAlignment(CanvasAlignment.RightTop);

        // 曲线一族的颜色：有目标音素用紫（与「全局音素混合」曲线一家），没有用灰。
        sealed record Ink(CanvasPen Line, CanvasPen Ring, CanvasPen Ghost, CanvasBrush Dot, CanvasBrush Area)
        {
            public static Ink Of(Color color) => new(CanvasPen.Create(color, 2), CanvasPen.Create(color),
                CanvasPen.Create(color.WithAlpha(110), 1.5), CanvasBrush.Solid(color), CanvasBrush.Solid(color.WithAlpha(56)));
        }

        static readonly Ink Active = Ink.Of(Purple);
        static readonly Ink Inactive = Ink.Of(Grey);

        public Canvas(ICanvasLaneHost host, Decor decor, MixLayer? value)
        {
            mHost = host;
            mDecor = decor;
            mValue = value;
            if (decor.Key != null && sSelection.TryGetValue(decor.Key, out var remembered))
            {
                var points = Points;
                for (int i = 0; i < points.Length; i++)
                    if (remembered.Contains(points[i]))
                        mSelected.Add(i);
            }
        }

        // —— 当前值（草稿优先，其次声明给的值）——

        MixLayer Layer => mDraft ?? mValue ?? MixLayer.Empty;
        bool IsSet => Layer.Points != null;
        bool HasTarget => Layer.Target.Length > 0;

        // 编辑视角的点：设了就是包络，否则为空（跟随 part 曲线）。
        EnvelopePoint[] Points => Layer.Points?.ToArray() ?? [];

        // 写草稿：宿主收下才记（不读回）。值没变时宿主不写，草稿保持原样。
        void SetDraft(MixLayer layer)
        {
            if (mHost.SetValue(PhonemeMixLayers.Write(layer)))
                mDraft = layer;
        }

        void SetPoints(IEnumerable<EnvelopePoint> points) => SetDraft(Layer with { Points = points.ToArray() });

        // 删点后的写回：还有点就写点列；删光了就整条去掉、回到跟随 part 曲线（保留目标音素与语言——宿主的「重置为默认」
        //   会连它们一起清掉）。
        void SetPointsOrClear(IEnumerable<EnvelopePoint> points)
        {
            var rest = points.ToArray();
            if (rest.Length > 0)
                SetDraft(Layer with { Points = rest });
            else
                SetDraft(Layer with { Points = null });
        }

        void DiscardDraft()
        {
            mHost.DiscardValue();
            mDraft = null;
        }

        // —— 几何 ——

        // 横轴：整块就是音素的显示时间段（XToSecond(0)..XToSecond(Width)），x ↔ 秒一律经宿主换算（速度变化处不均匀）。
        //   点的 t 是音素内的相对位置 0..1 = 秒在这段里的比例——与合成按帧比例取包络同一口径。
        ICanvasTimeAxis Axis => mHost.TimeAxis;
        double SpanStart => Axis.XToSecond(0);
        double SpanEnd => Axis.XToSecond(mHost.Width);

        bool ShowTop => mHost.Height >= TopMinHeight;
        bool ShowBottom => mHost.Height >= BottomMinHeight;
        double TopH => ShowTop ? StripH : 4;
        double BottomH => ShowBottom ? BottomStripH : 4;
        double CurveTop => TopH;
        double CurveBottom => Math.Max(CurveTop + 1, mHost.Height - BottomH);

        double X(double t) => Axis.SecondToX(SpanStart + (SpanEnd - SpanStart) * t);

        double TAt(double x)
        {
            double start = SpanStart, length = SpanEnd - start;
            return length > 0 ? (Axis.XToSecond(x) - start) / length : 0;
        }

        double Y(double v) => CurveTop + (CurveBottom - CurveTop) * (1 - v);
        double VAt(double y) => 1 - (y - CurveTop) / Math.Max(1, CurveBottom - CurveTop);

        // 要画的横向范围：宿主露出的部分（放大后画布可能上万像素宽，只算露出来的列）。
        (double From, double To) Columns()
        {
            var visible = mHost.VisibleBounds;
            double from = 0, to = mHost.Width;
            if (visible.Width > 0)
            {
                from = Math.Max(from, Math.Floor(visible.Left));
                to = Math.Min(to, Math.Ceiling(visible.Right));
            }
            return (from, Math.Max(from, to));
        }
        bool InCurveArea(Point p) => p.Y >= CurveTop - HitRadius && p.Y <= CurveBottom + HitRadius;

        // 顶部条里的两个可点区域（每次 Render 按当前尺寸与文字宽度算出，事件里复用）。
        //   mTargetText 是目标音素文字的排版矩形；mTargetEdit 是弹出文本框的矩形：同一个左上角 + 同一个样式，框正好盖在字上，
        //   宽度给到可用的空间（框不随输入变宽）。
        Rect mTargetRect;
        Rect mTargetText;
        Rect mTargetEdit;
        Rect mLanguageRect;

        static bool Contains(Rect r, Point p) => r.Width > 0 && r.Contains(p);

        int HitTest(Point p)
        {
            var points = Points;
            for (int i = points.Length - 1; i >= 0; i--)   // 后画的在上：重叠时先命中上面那个
            {
                double dx = p.X - X(points[i].T), dy = p.Y - Y(points[i].V);
                if (dx * dx + dy * dy <= HitRadius * HitRadius)
                    return i;
            }
            return -1;
        }

        // —— 绘制 ——

        public void Render(ICanvasDrawing d)
        {
            double w = mHost.Width, h = mHost.Height;
            var (from, to) = Columns();
            d.DrawLine(new Point(0.5, 0), new Point(0.5, h), GridPen);   // 相邻音素的画布首尾相接：左缘画一条分隔
            if (ShowTop)
            {
                LayoutTopStrip(d);
                DrawTopStrip(d);
            }
            else
            {
                mTargetRect = mTargetText = mTargetEdit = mLanguageRect = default;
            }

            // 底部条：原音素。
            if (ShowBottom && mDecor.Symbol is { Length: > 0 } symbol)
            {
                using (d.PushClip(new Rect(0, h - BottomH, w, BottomH)))
                    d.DrawText(symbol, new Rect(TextPad, h - BottomH, Math.Max(0, w - 2 * TextPad), BottomH), TextBrush, LabelStyle);
            }

            using (d.PushClip(Rect.FromLTRB(0, CurveTop - RingRadius, w, CurveBottom + RingRadius)))
            {
                var ink = HasTarget ? Active : Inactive;
                d.DrawLine(new Point(from, Y(0.5)), new Point(to, Y(0.5)), GridPen);
                d.DrawLine(new Point(from, Y(1)), new Point(to, Y(1)), GridPen);

                if (!IsSet && mDecor.Curve is { } curve)
                {
                    var ghost = new List<Point>();
                    for (double x = from; ; x = Math.Min(to, x + 2))
                    {
                        ghost.Add(new Point(x, Y(Math.Clamp(curve.ValueAt(Axis.XToSecond(x)), 0, 1))));
                        if (x >= to)
                            break;
                    }
                    if (ghost.Count >= 2)
                        d.DrawPolyline(ghost, ink.Ghost);
                }

                var points = Points;
                if (points.Length > 0)
                {
                    var line = SampleLine(points, from, to);
                    d.FillPolygon([new Point(from, Y(0)), .. line, new Point(to, Y(0))], ink.Area);
                    d.DrawPolyline(line, ink.Line);
                    for (int i = 0; i < points.Length; i++)
                    {
                        var center = new Point(X(points[i].T), Y(points[i].V));
                        d.FillEllipse(center, DotRadius, DotRadius, ink.Dot);
                        if (mSelected.Contains(i))
                            d.StrokeEllipse(center, RingRadius, RingRadius, ink.Ring);
                        else if (i == mHover)
                            d.StrokeEllipse(center, RingRadius, RingRadius, HoverRingPen);
                    }
                }

                if (mPreview is { } preview)
                    d.DrawPolyline(SampleLine(preview, from, to), PreviewPen);
            }

            if (mBox is { } box)
                d.DrawRectangle(BoxRect(box), SelectionBrush, SelectionPen);

            int shown = mMove != null ? mDisplayAnchor : mHover;
            if (shown >= 0 && shown < Points.Length && IsSet)
                d.DrawText(string.Format("{0:0}%", Points[shown].V * 100), new Rect(TextPad, CurveTop + 2, Math.Max(0, w - 2 * TextPad), 14), HintBrush, ValueStyle);
        }

        // 按合成采样用的同一个插值函数逐列取值（每列先换回音素内的相对位置）：所见即喂给模型的；首点前、末点后的外延也画到两缘。
        List<Point> SampleLine(EnvelopePoint[] points, double from, double to)
        {
            var line = new List<Point>();
            for (double x = from; ; x = Math.Min(to, x + 2))
            {
                line.Add(new Point(x, Y(PhonemeMixEnvelopeCurve.Sample(points, Math.Clamp(TAt(x), 0, 1)))));
                if (x >= to)
                    break;
            }
            return line;
        }

        // 按当前尺寸与文字宽度排版顶部条：语言框右对齐、按文字实际宽度占位，其左的整段都是目标音素框（文字左对齐）。
        //   目标音素的文字与语言框并排放不下（音素常常很窄）才收成紧凑版：整条顶部条是一个按钮，单击弹菜单（改目标音素 / 选语言），
        //   条里只画目标音素（裁到画布宽）。
        void LayoutTopStrip(ICanvasDrawing d)
        {
            double w = mHost.Width;
            double width = HasTarget ? d.MeasureText(Layer.Target, TargetStyle).Width : d.MeasureText(TargetPlaceholder, LabelStyle).Width;
            mTargetRect = new Rect(TextPad - 4, 2, width + 8, StripH - 4);
            mTargetText = mTargetRect.Inflate(-4, 0);
            mLanguageRect = default;
            if (mDecor.Languages is { } languages)
            {
                double lw = d.MeasureText(LanguageText(languages) + "  ▾", SmallStyle).Width + 16;
                mLanguageRect = new Rect(w - 2 - lw, 4, lw, StripH - 8);
            }
            double room = (mLanguageRect.Width > 0 ? mLanguageRect.Left - BoxGap : w - 2) - mTargetText.Left;
            mCompactTop = mTargetText.Width > room;
            if (mCompactTop)
            {
                mTargetRect = new Rect(0, 0, w, StripH);
                mTargetText = new Rect(TextPad, 2, Math.Max(0, w - 2 * TextPad), StripH - 4);
                mLanguageRect = default;
                room = mTargetText.Width;
            }
            else
            {
                mTargetRect = new Rect(TextPad - 4, 2, room + 8, StripH - 4);   // 可点 / 悬停范围 = 语言框左边的整段
                mTargetText = mTargetRect.Inflate(-4, 0);
            }
            mTargetEdit = new Rect(mTargetText.Left, mTargetText.Top, Math.Max(room, EditMinWidth), mTargetText.Height);
        }

        string TargetPlaceholder => L.Tr("Target");

        void DrawTopStrip(ICanvasDrawing d)
        {
            if (mHoverTarget)
                d.FillRectangle(mCompactTop ? mTargetRect.Inflate(-1, -2) : mTargetRect, BoxBrush, 3);
            using (d.PushClip(new Rect(0, 0, mHost.Width, StripH)))
            {
                if (HasTarget)
                    d.DrawText(Layer.Target, mTargetText, TextBrush, TargetStyle);
                else
                    d.DrawText(mCompactTop ? "…" : TargetPlaceholder, mTargetText, PlaceholderBrush, LabelStyle);
            }

            if (mLanguageRect.Width > 0 && mDecor.Languages is { } languages)
            {
                d.FillRectangle(mLanguageRect, mHoverLanguage ? BoxHoverBrush : BoxBrush, 3);   // 下拉框样式：圆角底 + ▾
                d.DrawText(LanguageText(languages) + "  ▾", mLanguageRect.Inflate(-8, 0), TextBrush, SmallStyle);
            }
        }

        string LanguageText(IReadOnlyList<(string Id, string Display)> languages)
        {
            string id = Layer.Language;
            if (id.Length == 0)
                return L.Tr("(follow phoneme)");
            foreach (var (lid, display) in languages)
                if (lid == id)
                    return display;
            return id;
        }

        // —— 顶部条：目标音素与语言（都是单击）——

        async void EditTarget()
        {
            var text = await mHost.PopupTextBox(Layer.Target, mTargetEdit, TargetStyle);
            if (text == null)
                return;   // Esc / 实例已作废
            SetDraft(Layer with { Target = text.Trim() });
            mHost.CommitValue();
            mHost.Invalidate();
        }

        async void PickLanguage()
        {
            if (mDecor.Languages is not { } languages)
                return;
            var picked = await mHost.PopupMenu(mLanguageRect, LanguageItems(languages, ""));
            if (picked is not { } value || !value.ToString(out var id))
                return;
            SetDraft(Layer with { Language = id });
            mHost.CommitValue();
            mHost.Invalidate();
        }

        // 语言选项：值 = 前缀 + 语言 id（空 id = 跟随音素）。当前语言标在项尾（标在前面会让这一项文字错位）。
        List<ComboBoxItem> LanguageItems(IReadOnlyList<(string Id, string Display)> languages, string prefix)
        {
            string current = Layer.Language;
            string Mark(string id, string text) => id == current ? text + "  ✓" : text;
            var items = new List<ComboBoxItem> { new(PropertyValue.Create(prefix), Mark("", L.Tr("(follow phoneme)"))) };
            items.AddRange(languages.Select(l => new ComboBoxItem(PropertyValue.Create(prefix + l.Id), Mark(l.Id, l.Display))));
            return items;
        }

        // 紧凑顶部条（画布太窄放不下目标音素框 + 语言框）：单击弹菜单，改目标音素或选语言。
        const string LanguageCommand = "lang:";
        const string TargetCommand = "target";

        async void ShowStripMenu()
        {
            var items = new List<ComboBoxItem> { new(PropertyValue.Create(TargetCommand), L.Tr("Set target phoneme…")) };
            if (mDecor.Languages is { } languages)
            {
                items.Add(ComboBoxItem.Separator());
                items.AddRange(LanguageItems(languages, LanguageCommand));
            }
            var picked = await mHost.PopupMenu(mTargetRect, items);
            if (picked is not { } value || !value.ToString(out var command))
                return;
            if (command == TargetCommand)
            {
                EditTarget();
                return;
            }
            if (!command.StartsWith(LanguageCommand, StringComparison.Ordinal))
                return;
            SetDraft(Layer with { Language = command[LanguageCommand.Length..] });
            mHost.CommitValue();
            mHost.Invalidate();
        }

        // —— 鼠标 ——

        // 按下的归属（宿主契约：置 Handled = 这次操作归画布，不置 = 冒泡给参数面板）：顶部两个框、曲线区里的左键 / 右键归画布；
        //   中键、曲线区外、Shift + 左键按在空白处（宿主拉范围选区）、Shift + 右键（宿主弹范围菜单）都不接。
        public void OnMouseDown(CanvasMouseButtonEvent e)
        {
            if (mMove != null || mSweep != null || mBox != null)
            {
                e.Handled = true;   // 已有操作在进行（如左键拖动中又按右键）：吞掉，别让外层在拖动中途起手势
                return;
            }
            var p = e.Position;
            if (e.Button == CanvasMouseButton.Primary && Contains(mLanguageRect, p))
            {
                e.Handled = true;
                PickLanguage();
                return;
            }
            if (e.Button == CanvasMouseButton.Primary && Contains(mTargetRect, p))
            {
                e.Handled = true;
                if (mCompactTop)
                    ShowStripMenu();
                else
                    EditTarget();
                return;
            }
            if (!InCurveArea(p))
                return;
            bool ctrl = e.Modifiers.HasFlag(CanvasModifierKeys.Ctrl);
            int hit = HitTest(p);
            bool shift = e.Modifiers.HasFlag(CanvasModifierKeys.Shift);
            if (shift && (e.Button == CanvasMouseButton.Secondary || hit < 0))
                return;
            if (e.Button is CanvasMouseButton.Primary or CanvasMouseButton.Secondary)
                e.Handled = true;
            if (e.Button == CanvasMouseButton.Primary)
            {
                if (mPreview != null && hit < 0)
                    InsertAndMove(p);                 // pitch 锚点工具：有选中时单击落下预览点
                else if (hit >= 0)
                    BeginMove(p, hit, ctrl, keepWithoutMove: false);
                else if (e.IsDoubleClick)
                    InsertAndMove(p);
                else
                    BeginBox(p, ctrl);
            }
            else if (e.Button == CanvasMouseButton.Secondary)
            {
                BeginSweep(p, hit);
            }
            mPreview = null;
        }

        public void OnMouseMove(CanvasMouseEvent e)
        {
            var p = e.Position;
            if (mMove != null)
                Move(p);
            else if (mSweep != null)
                Sweep(p);
            else if (mBox != null)
                Box(p);
            else
                UpdateHover(p);
        }

        public void OnMouseUp(CanvasMouseButtonEvent e)
        {
            if (mMove != null && e.Button == CanvasMouseButton.Primary)
                EndMove();
            else if (mSweep != null && e.Button == CanvasMouseButton.Secondary)
                EndSweep();
            else if (mBox != null && e.Button == CanvasMouseButton.Primary)
                EndBox();
        }

        // 悬停只在 OnMouseMove 里算：宿主保证每个 Enter（含换实例时补发的）之后紧跟一个同位置的 Move。

        public void OnMouseLeave(CanvasMouseEvent e)
        {
            mHover = -1;
            mPreview = null;
            mHoverTarget = mHoverLanguage = false;
            mHost.Invalidate();
        }

        // 悬停：锚点高亮；顶部两个可点区域的悬停底色；有选中锚点、指针在曲线区且不在锚点上时，算出插点预览（同 pitch 锚点工具）。
        void UpdateHover(Point p)
        {
            mHover = InCurveArea(p) ? HitTest(p) : -1;
            mHoverTarget = Contains(mTargetRect, p);
            mHoverLanguage = Contains(mLanguageRect, p);
            mPreview = mSelected.Count > 0 && mHover < 0 && InCurveArea(p) && p.Y <= CurveBottom && p.Y >= CurveTop
                ? Place(Points.ToList(), new EnvelopePoint(Math.Clamp(TAt(p.X), 0, 1), Math.Clamp(VAt(p.Y), 0, 1))).Points.ToArray()
                : null;
            mHost.Invalidate();
        }

        public void OnKeyDown(CanvasKeyEvent e)
        {
            if (e.Key is CanvasKey.Delete or CanvasKey.Backspace)
            {
                DeleteSelected(e);
                return;
            }
            if (e.Key != CanvasKey.Escape)
                return;
            if (mMove != null)
            {
                mSelected.Clear();
                mSelected.UnionWith(mMove.SelectionBefore);
                mMove = null;
                DiscardDraft();
            }
            else if (mSweep != null)
            {
                mSweep = null;
                DiscardDraft();
            }
            else if (mBox != null)
            {
                mSelected.Clear();
                mSelected.UnionWith(mBox.SelectionBefore);
                mBox = null;
            }
            else
            {
                return;
            }
            e.Handled = true;
            EndEdit();
            mHost.Invalidate();
        }

        // Delete / Backspace：删掉选中的锚点；删光即回到跟随曲线。
        //   只在真删了东西时吞键，其余照常冒泡给宿主快捷键。
        void DeleteSelected(CanvasKeyEvent e)
        {
            if (mMove != null || mSweep != null || mBox != null || !IsSet || mSelected.Count == 0)
                return;
            e.Handled = true;
            var points = Points;
            SetPointsOrClear(points.Where((_, i) => !mSelected.Contains(i)));
            mHost.CommitValue();
            mSelected.Clear();
            mHover = -1;
            EndEdit();
            mHost.Invalidate();
        }

        // —— 拖动锚点（含插入后的拖动）——

        // Base / Moving / Anchor 都按"按下时"的快照下标：拖动全程以快照为基准算（不在上一帧结果上累加），
        //   重排后的新下标只用于显示（mDisplayAnchor）与选中集。
        sealed class MoveState(EnvelopePoint[] baseline, int[] moving, int anchor, double grabDx, double grabDy,
            bool ctrl, bool wasSelected, bool keepWithoutMove, HashSet<int> selectionBefore)
        {
            public EnvelopePoint[] Base { get; } = baseline;
            public int[] Moving { get; } = moving;
            public int Anchor { get; } = anchor;
            public double GrabDx { get; } = grabDx;
            public double GrabDy { get; } = grabDy;
            public bool Ctrl { get; } = ctrl;
            public bool WasSelected { get; } = wasSelected;
            public bool KeepWithoutMove { get; } = keepWithoutMove;
            public HashSet<int> SelectionBefore { get; } = selectionBefore;
            public bool Moved { get; set; }
        }

        // 同宿主 AnchorMoveOperation.Down：未选中且没按 Ctrl → 先只选它；按下记抓取偏移。
        void BeginMove(Point position, int anchor, bool ctrl, bool keepWithoutMove)
        {
            var before = mSelected.ToHashSet();
            bool wasSelected = mSelected.Contains(anchor);
            if (!ctrl && !wasSelected)
                mSelected.Clear();
            mSelected.Add(anchor);
            var points = Points;
            mMove = new MoveState(points, mSelected.Order().ToArray(), anchor,
                position.X - X(points[anchor].T), position.Y - Y(points[anchor].V),
                ctrl, wasSelected, keepWithoutMove, before);
            mDisplayAnchor = anchor;
            mEdit ??= mHost.EditScope();
            mHost.Invalidate();
        }

        // 插入锚点（成为唯一选中）写成草稿，直接进入拖动——不松手就能移；松手时即使没动也提交（同宿主 keepChangeWithoutMove）。
        void InsertAndMove(Point position)
        {
            mEdit ??= mHost.EditScope();
            var inserted = new EnvelopePoint(Math.Clamp(TAt(position.X), 0, 1), Math.Clamp(VAt(position.Y), 0, 1));
            var (points, index) = Place(Points.ToList(), inserted);
            SetPoints(points);
            mSelected.Clear();
            BeginMove(position, index, ctrl: false, keepWithoutMove: true);
        }

        void Move(Point position)
        {
            var m = mMove!;
            var anchor = m.Base[m.Anchor];
            double dt = Math.Clamp(TAt(position.X - m.GrabDx), 0, 1) - anchor.T;
            double dv = Math.Clamp(VAt(position.Y - m.GrabDy), 0, 1) - anchor.V;
            // 整组一起停在边界：偏移量按组内最靠边的点夹住，形状不被压扁。
            var moving = m.Moving.Select(i => m.Base[i]).ToList();
            dt = Math.Clamp(dt, -moving.Min(p => p.T), 1 - moving.Max(p => p.T));
            dv = Math.Clamp(dv, -moving.Min(p => p.V), 1 - moving.Max(p => p.V));

            var movingSet = m.Moving.ToHashSet();
            var moved = m.Moving.Select(i => new EnvelopePoint(m.Base[i].T + dt, m.Base[i].V + dv)).ToList();
            // 不动的点：与移动后的点同 t 的被替换掉（同宿主 AddPoints 同位覆盖）。
            var movedTs = moved.Select(p => p.T).ToHashSet();
            var still = m.Base.Where((p, i) => !movingSet.Contains(i) && !movedTs.Contains(p.T)).ToList();
            // 合并后按 t 稳定排序，并跟踪移动点的新下标（选中集与显示用的拖动锚点随之更新）。
            var merged = still.Select(p => (P: p, Src: -1))
                .Concat(moved.Select((p, k) => (P: p, Src: m.Moving[k])))
                .OrderBy(x => x.P.T)
                .ToList();
            mSelected.Clear();
            for (int i = 0; i < merged.Count; i++)
            {
                if (merged[i].Src < 0)
                    continue;
                mSelected.Add(i);
                if (merged[i].Src == m.Anchor)
                    mDisplayAnchor = i;
            }
            m.Moved = true;
            SetPoints(merged.Select(x => x.P));
        }

        // 同宿主 AnchorMoveOperation.Up：动过（或刚插入）就提交；只是点了一下 → 丢弃草稿，按 Ctrl 规则改选择。
        void EndMove()
        {
            var m = mMove!;
            mMove = null;
            if (m.Moved || m.KeepWithoutMove)
            {
                mHost.CommitValue();
            }
            else
            {
                DiscardDraft();
                if (m.Ctrl)
                {
                    if (m.WasSelected)
                        mSelected.Remove(m.Anchor);
                }
                else
                {
                    mSelected.Clear();
                    mSelected.Add(m.Anchor);
                }
            }
            EndEdit();
            mHost.Invalidate();
        }

        // —— 右键（同宿主：先取消选中，命中即删，横拖擦除扫过的区间）——

        sealed record SweepState(EnvelopePoint[] Base, double From, double To);

        void BeginSweep(Point position, int hit)
        {
            mSelected.Clear();
            if (!IsSet)
            {
                mHost.Invalidate();
                return;   // 未设时没有点可删
            }
            mEdit ??= mHost.EditScope();
            var points = Points.ToList();
            if (hit >= 0)
                points.RemoveAt(hit);
            double t = TAt(position.X);
            mSweep = new SweepState([.. points], t, t);
            ApplySweep();
        }

        void Sweep(Point position)
        {
            double t = TAt(position.X);
            mSweep = mSweep! with { From = Math.Min(mSweep.From, t), To = Math.Max(mSweep.To, t) };
            ApplySweep();
        }

        void ApplySweep()
        {
            var s = mSweep!;
            SetPointsOrClear(s.Base.Where(p => p.T < s.From || p.T > s.To));   // 值没变时宿主不写草稿，松手提交也就什么都不做
            mHover = -1;
        }

        void EndSweep()
        {
            mSweep = null;
            mHost.CommitValue();
            EndEdit();
            mHost.Invalidate();
        }

        // —— 框选（同宿主 AnchorSelectOperation：Ctrl 在原选择上追加）——

        sealed record BoxState(Point From, Point To, bool Ctrl, HashSet<int> SelectionBefore);

        void BeginBox(Point position, bool ctrl)
        {
            mEdit ??= mHost.EditScope();   // 框选期间也别让面板刷新换掉实例，否则框到一半就丢了
            mBox = new BoxState(position, position, ctrl, mSelected.ToHashSet());
            Box(position);
        }

        void Box(Point position)
        {
            var b = mBox! with { To = position };
            mBox = b;
            var rect = BoxRect(b);
            mSelected.Clear();
            if (b.Ctrl)
                mSelected.UnionWith(b.SelectionBefore);
            var points = Points;
            for (int i = 0; i < points.Length; i++)
                if (rect.Contains(new Point(X(points[i].T), Y(points[i].V))))
                    mSelected.Add(i);
            mHost.Invalidate();
        }

        void EndBox()
        {
            mBox = null;
            EndEdit();
            mHost.Invalidate();
        }

        static Rect BoxRect(BoxState b)
            => Rect.FromLTRB(Math.Min(b.From.X, b.To.X), Math.Min(b.From.Y, b.To.Y), Math.Max(b.From.X, b.To.X), Math.Max(b.From.Y, b.To.Y));

        // —— 收尾 ——

        // 每个操作结束都经这里：结束编辑（忘了的话所在窗口的属性面板会一直不刷新），并把选中状态记到插件级。
        void EndEdit()
        {
            mEdit?.Dispose();
            mEdit = null;
            if (mDecor.Key is not { } key)
                return;
            var points = Points;
            var selected = mSelected.Where(i => i < points.Length).Select(i => points[i]).ToHashSet();
            if (selected.Count == 0)
                sSelection.Remove(key);
            else
                sSelection[key] = selected;
        }

        // 把一个点放进有序点列：同 t 的已有点被替换（同宿主 AddPoints），返回新点列与它的下标。
        static (List<EnvelopePoint> Points, int Index) Place(List<EnvelopePoint> points, EnvelopePoint point)
        {
            points.RemoveAll(p => p.T == point.T);
            int index = points.FindIndex(p => p.T > point.T);
            if (index < 0)
                index = points.Count;
            points.Insert(index, point);
            return (points, index);
        }

        readonly ICanvasLaneHost mHost;
        readonly Decor mDecor;
        bool mCompactTop;                   // 顶部条收成了紧凑版（见 LayoutTopStrip）
        readonly MixLayer? mValue;          // 声明给的值（null = 未设）
        MixLayer? mDraft;                   // 自己记的草稿（宿主不读回）
        readonly HashSet<int> mSelected = [];
        MoveState? mMove;
        SweepState? mSweep;
        BoxState? mBox;
        EnvelopePoint[]? mPreview;          // 有选中锚点时的插点预览（pitch 锚点工具）
        IDisposable? mEdit;
        int mHover = -1;
        int mDisplayAnchor = -1;
        bool mHoverTarget;
        bool mHoverLanguage;
    }
}
