using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TuneLab.Foundation;
using TuneLab.SDK;

namespace DiffSingerForTuneLab;

// 混合叠层画布的共用部分（值模型见 MixStack）：说话人混合（part 级时间轴 lane 画布）与音素混合（音素级时间轴画布）各自派生，
//   只交代自己的横轴（位置 ↔ x）、层的名字与颜色、加层的方式和提交方式；画、命中、拖动、图例都在这里。
//
// 看法：每个混入的成分一层、自下而上叠放，某一时刻一层的厚度 = 它的权重；最上面剩下的空间是原成分。
//   线 i = 第 i 层的顶边。所有线共用一组列（同一个位置上一起有点），两列之间按同一比例线性插值，所以线永不交叉。
// 操作：
//   · 左上角图例：原成分 + 各层（自上而下，与画面同序），层上的 × 删掉这一层（份额还给原成分）；「+」加一层，放在最下面、
//     厚度 0（上面的线都不动）。单击层的名字弹出该层的菜单（派生类给，如改目标音素、选语言）。
//     图例放不下时收成一个按钮，单击弹出全部操作的菜单。
//   · 双击空白处 = 在该位置插一列（取现有值、曲线不变），并抓住离指针最近的那条线直接拖。
//   · 拖点：竖着拖只动这一条线——先挤占上面那层，碰到相邻的线就推着它走（往回拖会复原）；横着拖整列一起平移（不越过相邻列）。
//     几条线叠在同一点上时，按第一下往哪拖决定抓哪条：往上抓最上面那条、往下抓最下面那条——抓外侧的才不会把其余的一起推走。
//   · 右键点中点 = 删掉这一列；按住右键横着划过 = 删掉划过的所有列（走过的都删、往回划不复原，同宿主锚点的右键擦除；
//     划的途中即时显示，松手提交）。Esc 取消拖动 / 划删。
//   · 按下的归属（宿主契约）：图例、点、曲线区里的双击（有层时）归画布；单击空白、中键、Shift + 左键（宿主拉选区）、
//     空白处右键与 Shift + 右键（宿主范围菜单）都不接。唯一在移动里认领的是空白处按下右键后划过阈值（划删）。
//   · 叠放（宿主：参数区几块画布可同时开、按叠放顺序逐层问事件）：只在画了东西的地方接。不是激活的那块（IsBackground）
//     只画各层的色带与线，不画点 / 网格 / 原成分底色 / 图例 / 提示——什么都不画出可操作的东西，也就什么都不接。
public abstract class MixStackCanvas<T> : ICanvasControl where T : class
{
    const double Pad = 6;
    const double LegendH = 24;            // 与重录画布的音素条同高
    const double LegendMinHeight = 60;   // 矮于此不画图例（只剩曲线）
    const double DotRadius = 2.5;
    const double RingRadius = 5.5;
    const double HitRadius = 6;

    static readonly Color White = Color.FromRgb(255, 255, 255);
    protected static readonly Color Fallback = Color.FromRgb(150, 150, 150);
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

    protected MixStackCanvas(ICanvasHost host)
    {
        Host = host;
    }

    protected ICanvasHost Host { get; }

    // —— 派生类交代的 ——

    protected abstract ICanvasTimeAxis Axis { get; }
    // 工程里的值（没设过时 = 派生类给的默认值，如由旧数据换算来的）；WasSet = 工程里真的存了值。
    protected abstract MixStack<T> Committed { get; }
    protected abstract bool WasSet { get; }
    protected abstract PropertyValue Write(MixStack<T> stack);
    // 横轴：位置 ↔ x。AxisIsLinear = 位置与 x 成正比（只在列上取顶点就是精确的折线），否则逐几个像素取一次。
    protected abstract double X(double pos);
    protected abstract double PosAt(double x);
    protected virtual bool AxisIsLinear => false;
    protected abstract double MinGap { get; }   // 相邻两列至少隔多少（位置单位）
    protected virtual (double Min, double Max) PosRange => (double.NegativeInfinity, double.PositiveInfinity);
    protected abstract string OriginalName { get; }
    protected abstract string LayerName(T layer);
    protected abstract Color LayerColor(int index, T layer);
    protected abstract string EmptyHint { get; }   // 一层都没有时
    // 提交：span = 会变的那段（位置单位），null = 整条。
    protected abstract void Commit((double Start, double End)? span);
    // 加层：能不能加、加什么（弹菜单 / 文本框问用户，取消返回 null）。
    protected abstract bool CanAdd(MixStack<T> stack);
    protected abstract Task<T?> PickNewLayer(Rect anchor, MixStack<T> stack);
    // 层的菜单（单击层的名字 / 收起的图例里的子菜单）：值是命令名，交回 OnLayerCommand；「删除」由这里统一加上。
    protected virtual IReadOnlyList<ComboBoxItem> LayerMenu(int index, T layer) => [];
    protected virtual Task OnLayerCommand(int index, string command, Rect anchor) => Task.CompletedTask;

    // —— 当前值（草稿优先）——

    protected MixStack<T> Stack => mDraft ?? Committed;

    protected void SetDraft(MixStack<T> stack)
    {
        if (Host.SetValue(Write(stack)))
            mDraft = stack;
    }

    void DiscardDraft()
    {
        Host.DiscardValue();
        mDraft = null;
    }

    // 改了层（加 / 删 / 换身份）：整条都可能变，写进工程。
    protected void ApplyLayers(MixStack<T> stack)
    {
        SetDraft(stack);
        Commit(null);
        mHotChip = null;
        Host.Invalidate();
    }

    // —— 几何 ——

    bool ShowLegend => Host.Height >= LegendMinHeight && !Host.IsBackground;
    double CurveTop => Host.Height >= LegendMinHeight ? Pad + LegendH + 4 : 4;
    double CurveBottom => Math.Max(CurveTop + 1, Host.Height - 4);
    double Y(double v) => CurveTop + (CurveBottom - CurveTop) * (1 - v);
    double VAt(double y) => 1 - (y - CurveTop) / Math.Max(1, CurveBottom - CurveTop);

    (double From, double To) Visible()
    {
        var visible = Host.VisibleBounds;
        return visible.Width > 0 ? (visible.Left, visible.Right) : (0, Host.Width);
    }

    // —— 绘制 ——

    public void Render(ICanvasDrawing d)
    {
        var (from, to) = Visible();
        var stack = Stack;
        int n = stack.Layers.Count;

        // 叠在别的画布下面（IsBackground）时只画各层的色带与线（点不画）：网格、原成分的底色会把整块盖住。
        bool front = !Host.IsBackground;
        if (front)
        {
            d.DrawLine(new Point(from, Y(1)), new Point(to, Y(1)), GridPen);
            d.DrawLine(new Point(from, Y(0)), new Point(to, Y(0)), GridPen);
        }

        // 顶点 = 视野两缘 + 视野里的各列；横轴与位置不成正比时再每 3 像素补一个（两列之间按位置线性，在 x 上就不是直线了）。
        var xs = new List<double> { from, to };
        xs.AddRange(stack.Columns.Select(c => X(c.Pos)).Where(x => x > from && x < to));
        if (!AxisIsLinear)
            for (double x = from + 3; x < to; x += 3)
                xs.Add(x);
        xs.Sort();
        var bounds = xs.Select(x => MixStack.Boundaries(stack.WeightsAt(PosAt(x)))).ToArray();
        double Top(int k, int i) => i < 0 ? 0 : bounds[k][i];

        // 原成分 = 最上面一条线到顶。
        if (front)
        {
            var original = new List<Point>();
            for (int k = 0; k < xs.Count; k++)
                original.Add(new Point(xs[k], Y(n > 0 ? Top(k, n - 1) : 0)));
            original.Add(new Point(to, Y(1)));
            original.Add(new Point(from, Y(1)));
            d.FillPolygon(original, OriginalBrush);
        }

        for (int i = 0; i < n; i++)
        {
            var color = ColorAt(stack, i);
            var upper = new List<Point>();
            var band = new List<Point>();
            for (int k = 0; k < xs.Count; k++)
                upper.Add(new Point(xs[k], Y(Top(k, i))));
            band.AddRange(upper);
            for (int k = xs.Count - 1; k >= 0; k--)
                band.Add(new Point(xs[k], Y(Top(k, i - 1))));
            d.FillPolygon(band, CanvasBrush.Solid(color.WithAlpha(72)));   // 背景态由宿主统一压暗，这里不再自己调淡
            d.DrawPolyline(upper, CanvasPen.Create(color, 2));
        }

        // 点只在前台画：叠在下面（背景）时只留色带与线，也就不接任何操作（画了才接）。
        for (int c = 0; front && c < stack.Columns.Count; c++)
        {
            double x = X(stack.Columns[c].Pos);
            if (x < from - RingRadius || x > to + RingRadius)
                continue;
            var b = MixStack.Boundaries(MixStack.Pad(stack.Columns[c].Weights, n));
            for (int i = 0; i < n; i++)
            {
                var center = new Point(x, Y(b[i]));
                d.FillEllipse(center, DotRadius, DotRadius, CanvasBrush.Solid(ColorAt(stack, i)));
                if (mHot is { } hot && hot.Column == c && i >= hot.Lo && i <= hot.Hi)
                    d.StrokeEllipse(center, RingRadius, RingRadius, HoverRingPen);
            }
        }

        if (ShowLegend)
        {
            double right = LayoutLegend(d, stack, from, to);
            DrawLegend(d, stack);
            DrawReadout(d, stack, right, to);
        }
        else
        {
            mChips.Clear();
        }

        // 提示文字：整句放得下才画（截掉半句读不懂，像是坏了；窄画布有收起的图例按钮作信号）。
        //   图例收起时左上角没有「+」，「点 + 添加」那句不画。
        if (!Host.IsBackground && Host.Height >= LegendMinHeight)
        {
            bool compact = mChips.Any(c => c.Kind == ChipKind.Compact);
            string? hint = n == 0 ? (compact ? null : EmptyHint) : stack.Columns.Count == 0 ? L.Tr("Double-click to add points") : null;
            double left = Math.Max(0, from), right = Math.Min(Host.Width, to);
            if (hint != null && d.MeasureText(hint, CenterStyle).Width <= right - left - 2 * Pad)
                d.DrawText(hint, Rect.FromLTRB(left, CurveTop, right, CurveBottom), HintBrush, CenterStyle);
        }
    }

    Color ColorAt(MixStack<T> stack, int i) => LayerColor(i, stack.Layers[i]);

    // 图例：原成分、各层（自上而下）、「+」。每次 Render 按文字宽度排好，事件里复用；放不下就收成一个按钮（Compact）。
    //   返回图例的右缘（读数排在它右边）。
    enum ChipKind { Original, Layer, Remove, Add, Compact }
    readonly List<(Rect Rect, ChipKind Kind, int Layer)> mChips = [];

    double LayoutLegend(ICanvasDrawing d, MixStack<T> stack, double from, double to)
    {
        mChips.Clear();
        double left = Math.Max(0, from) + Pad, x = left, y = Pad;
        double Width(string text, bool removable) => 10 + 6 + d.MeasureText(text, ChipStyle).Width + 10 + (removable ? 14 : 0);
        var planned = new List<(double W, ChipKind Kind, int Layer)> { (Width(OriginalName, false), ChipKind.Original, -1) };
        for (int i = stack.Layers.Count - 1; i >= 0; i--)
            planned.Add((Width(LayerName(stack.Layers[i]), true), ChipKind.Layer, i));
        if (CanAdd(stack))
            planned.Add((LegendH + 4, ChipKind.Add, -1));
        double total = planned.Sum(p => p.W) + 6 * (planned.Count - 1);
        if (left + total > Math.Min(to, Host.Width) - Pad)
        {
            double w = Math.Max(LegendH + 4, Math.Min(Width(CompactText(stack), false), Math.Min(to, Host.Width) - Pad - left));
            mChips.Add((new Rect(x, y, w, LegendH), ChipKind.Compact, -1));
            return x + w;
        }
        foreach (var (w, kind, layer) in planned)
        {
            var rect = new Rect(x, y, w, LegendH);
            mChips.Add((rect, kind, layer));
            if (kind == ChipKind.Layer)
                mChips.Add((new Rect(rect.Right - 18, y, 18, LegendH), ChipKind.Remove, layer));
            x = rect.Right + 6;
        }
        return x;
    }

    string CompactText(MixStack<T> stack)
        => stack.Layers.Count == 0 ? $"{OriginalName}  ≡"
            : $"{OriginalName} → " + string.Join(", ", stack.Layers.Reverse().Select(LayerName)) + "  ≡";

    void DrawLegend(ICanvasDrawing d, MixStack<T> stack)
    {
        foreach (var (rect, kind, layer) in mChips)
        {
            bool hot = mHotChip is { } h && h.Kind == kind && h.Layer == layer;
            switch (kind)
            {
                case ChipKind.Original:
                case ChipKind.Layer:
                    bool clickable = kind == ChipKind.Layer && LayerMenu(layer, stack.Layers[layer]).Count > 0;
                    d.FillRectangle(rect, hot && clickable ? ChipHoverBrush : ChipBrush, 4);
                    var swatch = new Rect(rect.Left + 7, rect.Top + (rect.Height - 10) / 2, 10, 10);
                    d.FillRectangle(swatch, kind == ChipKind.Original ? OriginalSwatch : CanvasBrush.Solid(ColorAt(stack, layer)), 2);
                    string text = kind == ChipKind.Original ? OriginalName : LayerName(stack.Layers[layer]);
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
                case ChipKind.Compact:
                    d.FillRectangle(rect, hot ? ChipHoverBrush : ChipBrush, 4);
                    d.DrawText(CompactText(stack), new Rect(rect.Left + 8, rect.Top, Math.Max(0, rect.Width - 12), rect.Height), TextBrush, ChipStyle);
                    break;
            }
        }
    }

    // 指针所在位置各成分的占比（自上而下：原成分、各层），排在图例右边、视野右上角，放不下就不显示；另画一条竖向参考线。
    void DrawReadout(ICanvasDrawing d, MixStack<T> stack, double left, double to)
    {
        if (mPointerX is not { } px || stack.Layers.Count == 0)
            return;
        d.DrawLine(new Point(px, CurveTop), new Point(px, CurveBottom), GuidePen);
        var w = stack.WeightsAt(PosAt(px));
        var parts = new List<string> { $"{OriginalName} {Percent(1 - w.Sum())}" };
        for (int i = w.Length - 1; i >= 0; i--)
            parts.Add($"{LayerName(stack.Layers[i])} {Percent(w[i])}");
        string text = string.Join("  ·  ", parts);
        double right = Math.Min(to, Host.Width) - Pad;
        if (right - left < d.MeasureText(text, ReadoutStyle).Width + Pad)
            return;
        d.DrawText(text, Rect.FromLTRB(left, Pad, right, Pad + LegendH), HintBrush, ReadoutStyle);
    }

    static string Percent(double v) => string.Format("{0:0}%", Math.Clamp(v, 0, 1) * 100);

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
        int n = stack.Layers.Count;
        if (n == 0)
            return null;
        for (int c = stack.Columns.Count - 1; c >= 0; c--)
        {
            if (Math.Abs(p.X - X(stack.Columns[c].Pos)) > HitRadius)
                continue;
            var group = NearestGroup(MixStack.Boundaries(MixStack.Pad(stack.Columns[c].Weights, n)), p.Y);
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
        if (mDrag != null || mErase is { Claimed: true })
        {
            e.Handled = true;   // 拖动中又按别的键：吞掉
            return;
        }
        if (Host.IsBackground)
            return;   // 叠在下面：点不画，什么都不接
        var p = e.Position;
        bool shift = e.Modifiers.HasFlag(CanvasModifierKeys.Shift);
        if (e.Button == CanvasMouseButton.Primary && ChipAt(p) is { } chip)
        {
            var stack = Stack;
            switch (chip.Kind)
            {
                case ChipKind.Add:
                    e.Handled = true;
                    AddLayer(chip.Rect);
                    break;
                case ChipKind.Remove:
                    e.Handled = true;
                    ApplyLayers(stack.RemoveLayer(chip.Layer));
                    break;
                case ChipKind.Layer when LayerMenu(chip.Layer, stack.Layers[chip.Layer]).Count > 0:
                    e.Handled = true;
                    ShowLayerMenu(chip.Layer, chip.Rect);
                    break;
                case ChipKind.Compact:
                    e.Handled = true;
                    ShowCompactMenu(chip.Rect);
                    break;
            }
            return;
        }
        var hit = HitPoint(p);
        if (e.Button == CanvasMouseButton.Secondary)
        {
            if (shift || Stack.Layers.Count == 0)
                return;   // 交给宿主（范围菜单）
            // 右键划过 = 删掉划过的点。按在点上：接住（只点一下 = 删这个点）；按在空白：先不接（单击照常交给宿主 / 下层），
            //   划过阈值再在移动里认领。
            mErase = new Erase { StartPos = PosAt(p.X), Start = Stack, Pressed = hit?.Column, Claimed = hit != null };
            if (hit != null)
                e.Handled = true;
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
        if (shift || !e.IsDoubleClick || Stack.Layers.Count == 0 || p.Y < CurveTop - HitRadius || p.Y > CurveBottom + HitRadius)
            return;   // 单击空白交给宿主；第二下凭 IsDoubleClick 接住
        e.Handled = true;
        InsertAndDrag(p);
    }

    async void AddLayer(Rect anchor)
    {
        var picked = await PickNewLayer(anchor, Stack);
        if (picked != null)
            ApplyLayers(Stack.AddLayerAtBottom(picked));
    }

    const string RemoveCommand = "remove";
    const string AddCommand = "add";

    List<ComboBoxItem> LayerItems(int index, string prefix)
    {
        var items = LayerMenu(index, Stack.Layers[index])
            .Select(item => Prefixed(item, prefix)).ToList();
        if (items.Count > 0)
            items.Add(ComboBoxItem.Separator());
        items.Add(new ComboBoxItem(PropertyValue.Create(prefix + RemoveCommand), L.Tr("Remove")));
        return items;
    }

    // 子菜单原样保留，叶子的命令名前加上层号。
    static ComboBoxItem Prefixed(ComboBoxItem item, string prefix)
    {
        if (item.SubItems is { } sub)
            return new ComboBoxItem(item.DisplayText ?? string.Empty, sub.Select(s => Prefixed(s, prefix)));
        return item.Value.ToString(out var command) ? item with { Value = PropertyValue.Create(prefix + command) } : item;
    }

    async void ShowLayerMenu(int index, Rect anchor)
    {
        var picked = await Host.PopupMenu(anchor, LayerItems(index, $"{index}:"));
        if (picked is { } value && value.ToString(out var command))
            await Dispatch(command, anchor);
    }

    // 收起的图例：「+」+ 每层一个子菜单（层名 → 该层的操作）。
    async void ShowCompactMenu(Rect anchor)
    {
        var stack = Stack;
        var items = new List<ComboBoxItem>();
        if (CanAdd(stack))
            items.Add(new ComboBoxItem(PropertyValue.Create(AddCommand), L.Tr("Add…")));
        for (int i = stack.Layers.Count - 1; i >= 0; i--)
            items.Add(new ComboBoxItem(LayerName(stack.Layers[i]), LayerItems(i, $"{i}:")));
        if (items.Count == 0)
            return;
        var picked = await Host.PopupMenu(anchor, items);
        if (picked is { } value && value.ToString(out var command))
            await Dispatch(command, anchor);
    }

    async Task Dispatch(string command, Rect anchor)
    {
        if (command == AddCommand)
        {
            AddLayer(anchor);
            return;
        }
        int colon = command.IndexOf(':');
        if (colon <= 0 || !int.TryParse(command[..colon], out int index) || index < 0 || index >= Stack.Layers.Count)
            return;
        string rest = command[(colon + 1)..];
        if (rest == RemoveCommand)
            ApplyLayers(Stack.RemoveLayer(index));
        else
            await OnLayerCommand(index, rest, anchor);
    }

    // 双击空白处：插一列（取现有值、曲线不变），抓住离指针最近的那条线。
    void InsertAndDrag(Point p)
    {
        double pos = ClampPos(PosAt(p.X));
        var stack = Stack.InsertColumn(pos, out int index);
        var boundaries = MixStack.Boundaries(stack.Columns[index].Weights);
        var group = NearestGroup(boundaries, p.Y, double.MaxValue)!.Value;
        SetDraft(stack);
        BeginDrag(stack, index, group.Lo, group.Hi, new Point(p.X, Y(boundaries[group.Lo])), inserted: true);
        // 抓取点在线上而不在指针处：第一下移动就把线拉到指针（双击的位置即落点）。
        mDrag!.GrabOffsetV = 0;
        mDrag.Chosen = p.Y < Y(boundaries[group.Lo]) ? group.Hi : group.Lo;
        DragTo(p);
    }

    double ClampPos(double pos) => Math.Clamp(pos, PosRange.Min, PosRange.Max);

    sealed class Drag
    {
        public required MixStack<T> Start;
        public required int Column;
        public required int Lo;
        public required int Hi;
        public required double[] StartBoundaries;
        public required double GrabOffsetPos;
        public required double PressY;
        public required bool Inserted;
        public required IDisposable Edit;
        public int Chosen = -1;
        public double GrabOffsetV;
    }

    void BeginDrag(MixStack<T> stack, int column, int lo, int hi, Point p, bool inserted)
    {
        var col = stack.Columns[column];
        var b = MixStack.Boundaries(MixStack.Pad(col.Weights, stack.Layers.Count));
        mDrag = new Drag
        {
            Start = stack,
            Column = column,
            Lo = lo,
            Hi = hi,
            StartBoundaries = b,
            GrabOffsetPos = PosAt(p.X) - col.Pos,
            PressY = p.Y,
            Inserted = inserted,
            Edit = Host.EditScope(),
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
        double pos = ClampPos(PosAt(p.X) - drag.GrabOffsetPos);
        if (drag.Column > 0)
            pos = Math.Max(pos, columns[drag.Column - 1].Pos + MinGap);
        if (drag.Column < columns.Count - 1)
            pos = Math.Min(pos, columns[drag.Column + 1].Pos - MinGap);

        if (drag.Chosen < 0 && Math.Abs(p.Y - drag.PressY) >= 2)
            drag.Chosen = p.Y < drag.PressY ? drag.Hi : drag.Lo;   // 叠在一起的线：往上抓最上面那条、往下抓最下面那条，才分得开
        var boundaries = drag.Chosen >= 0
            ? MixStack.DragBoundary(drag.StartBoundaries, drag.Chosen, VAt(p.Y) - drag.GrabOffsetV)
            : drag.StartBoundaries;
        SetDraft(drag.Start.ReplaceColumn(drag.Column, new MixColumn(pos, MixStack.WeightsFromBoundaries(boundaries))));
        int shown = drag.Chosen >= 0 ? drag.Chosen : drag.Lo;
        mHot = (drag.Column, drag.Chosen >= 0 ? shown : drag.Lo, drag.Chosen >= 0 ? shown : drag.Hi);
        Host.Invalidate();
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
            Commit(SpanUnion(MixStack.AffectedSpan(drag.Start.Columns, drag.Column), MixStack.AffectedSpan(now.Columns, drag.Column)));
        drag.Edit.Dispose();
        Host.Invalidate();
    }

    void CancelDrag()
    {
        if (mDrag is not { } drag)
            return;
        mDrag = null;
        DiscardDraft();
        drag.Edit.Dispose();
        Host.Invalidate();
    }

    static (double Start, double End)? SpanUnion((double Start, double End)? a, (double Start, double End)? b)
        => a is { } x && b is { } y ? (Math.Min(x.Start, y.Start), Math.Max(x.End, y.End)) : null;

    // —— 右键划过删点 ——

    sealed class Erase
    {
        // 位置一律按数据的位置单位记（PosAt），不记像素：划的途中视图会滚动，像素就对不上原来的地方了。
        public required double StartPos;
        // 划过的范围 = 指针到过的最左到最右（路径连续，中间都走过）：往回划不会把已删的点还回来（同宿主锚点的右键擦除）。
        public double MinPos = double.PositiveInfinity;
        public double MaxPos = double.NegativeInfinity;
        public required MixStack<T> Start;
        public required int? Pressed;    // 按在哪个点上（只点一下就删它）；按在空白 = null
        public required bool Claimed;    // 这次按下归画布了（按在点上，或空白处划过了阈值）
        public bool Swept;               // 划过了阈值：按划过的范围删
    }

    const double EraseThreshold = 3;

    // 划过的范围里的列：范围按位置记，判定时换到当前视图的 x（含点的半径）。
    List<int> SweptColumns(Erase erase)
    {
        double lo = X(Math.Min(erase.StartPos, erase.MinPos)) - DotRadius, hi = X(Math.Max(erase.StartPos, erase.MaxPos)) + DotRadius;
        var columns = erase.Start.Columns;
        return Enumerable.Range(0, columns.Count).Where(c => X(columns[c].Pos) is var x && x >= lo && x <= hi).ToList();
    }

    void EraseTo(double x)
    {
        if (mErase is not { } erase)
            return;
        double pos = PosAt(x);
        erase.MinPos = Math.Min(erase.MinPos, pos);
        erase.MaxPos = Math.Max(erase.MaxPos, pos);
        var stack = erase.Start;
        foreach (int c in SweptColumns(erase).OrderByDescending(c => c))
            stack = stack.RemoveColumn(c);
        SetDraft(stack);
        mHot = null;
        Host.Invalidate();
    }

    void EndErase()
    {
        if (mErase is not { } erase)
            return;
        mErase = null;
        var removed = erase.Swept ? SweptColumns(erase) : erase.Pressed is { } pressed ? [pressed] : [];
        if (removed.Count == 0)
        {
            DiscardDraft();
            Host.Invalidate();
            return;
        }
        var columns = erase.Start.Columns;
        var stack = erase.Start;
        foreach (int c in removed.OrderByDescending(c => c))
            stack = stack.RemoveColumn(c);
        SetDraft(stack);
        // 改动范围：第一个删掉的点的前一列 … 最后一个删掉的点的后一列（到头了 = 整条）。
        var first = MixStack.AffectedSpan(columns, removed.Min());
        var last = MixStack.AffectedSpan(columns, removed.Max());
        Commit(first is { } a && last is { } b ? (a.Start, b.End) : null);
        mHot = null;
        Host.Invalidate();
    }

    void CancelErase()
    {
        if (mErase == null)
            return;
        mErase = null;
        DiscardDraft();
        Host.Invalidate();
    }

    public void OnMouseMove(CanvasMouseEvent e)
    {
        mPointerX = e.Position.X;
        if (mErase is { } erase)
        {
            if (!erase.Swept && Math.Abs(e.Position.X - X(erase.StartPos)) >= EraseThreshold)
                erase.Swept = erase.Claimed = true;
            if (erase.Swept)
            {
                e.Handled = true;   // 认领这次拖动（空白处按下时还没认领）
                EraseTo(e.Position.X);
            }
            return;
        }
        if (mDrag != null)
        {
            DragTo(e.Position);
            return;
        }
        mHotChip = Host.IsBackground ? null : ChipAt(e.Position) is { } chip ? (chip.Kind, chip.Layer) : null;
        mHot = mHotChip == null && !Host.IsBackground ? HitPoint(e.Position) : null;
        Host.Invalidate();
    }

    public void OnMouseUp(CanvasMouseButtonEvent e)
    {
        if (e.Button == CanvasMouseButton.Primary)
            EndDrag();
        else if (e.Button == CanvasMouseButton.Secondary && mErase is { } erase)
        {
            // 没认领的按下被别人（宿主范围菜单 / 下层画布）拿走时补发的抬起：什么都不做。
            if (!erase.Claimed)
                CancelErase();
            else
                EndErase();
        }
    }

    public void OnMouseLeave(CanvasMouseEvent e)
    {
        if (mDrag != null || mErase != null)
            return;
        mPointerX = null;
        mHot = null;
        mHotChip = null;
        Host.Invalidate();
    }

    public void OnKeyDown(CanvasKeyEvent e)
    {
        if (e.Key == CanvasKey.Escape && mDrag != null)
        {
            e.Handled = true;
            CancelDrag();
        }
        else if (e.Key == CanvasKey.Escape && mErase != null)
        {
            e.Handled = true;
            CancelErase();
        }
    }

    MixStack<T>? mDraft;
    Drag? mDrag;
    Erase? mErase;
    (int Column, int Lo, int Hi)? mHot;
    (ChipKind Kind, int Layer)? mHotChip;
    double? mPointerX;
}
