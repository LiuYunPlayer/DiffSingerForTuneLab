using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TuneLab.Foundation;
using TuneLab.SDK;

namespace DiffSingerForTuneLab;

// 音素混合叠层画布（音素级时间轴画布 TimelineCanvasConfig：钢琴窗下方的参数面板里每个音素一块；侧栏里宿主只显示摘要 + 编辑按钮）：
//   层 = 目标音素（可带语言），位置 = 音素内相对位置 0..1，原成分 = 本音素。画与操作见 MixStackCanvas；
//   「+」弹出文本框输入目标音素（裸符号），单击层的名字可改目标音素、选语言（多语言库）。
//   横轴：整块就是音素的显示时间段（XToSecond(0)..XToSecond(Width)），位置 = 秒在这段里的比例——与合成按帧比例取值同一口径；
//   x ↔ 秒经宿主换算（速度变化处不均匀），所以逐几个像素取一次。值形状见 PhonemeMixStore。
// 没设过时 = 1.0 的数据当默认值：层 = 1.0 各槽里设了目标的那些（按槽号自下而上），曲线 = part 曲线「音素混合 k」在本音素内的值
//   （各槽逐帧规整后简化成列，偏差 ≤ LegacyTolerance）。合成此时仍按 1.0 数据（精确）；第一次编辑就整个写进新值。
// 宿主约定：值在声明时给（不读回），编辑中的值自己持有、结束时一次提交；值一变宿主作废实例、按新声明重建。
public static class PhonemeMixCanvas
{
    const double LegacyTolerance = 0.005;
    const int LegacySamples = 200;

    // 1.0 数据：Layers = 设了目标的槽（槽号 k 从 1）；Curves[k-1] = part 曲线「音素混合 k」的取样（全局秒），null = 没有这条轨（恒 0）。
    public sealed record Legacy(IReadOnlyList<(int Slot, MixTarget Layer)> Layers, IReadOnlyList<SampledCurve?> Curves);

    // 声明时按值捕获的上下文（视图是调用级的、不得留存）。Symbol = 原音素（多选时 null）；
    //   Languages = 可选语言 (id, 显示名)，null = 单语言、不出语言选项；Legacy = 没存新值时的 1.0 数据，null = 没有。
    public sealed record Decor(string? Symbol, IReadOnlyList<(string Id, string Display)>? Languages, Legacy? Legacy);

    // 第一个颜色同时是标签栏颜色（青，187°；参数配色见 DiffSingerDeclarations 的色相表），其余按色相错开。
    static readonly string[] Palette = { "#26A69A", "#64B5F6", "#81C784", "#FFB74D", "#F06292", "#BA68C8", "#DCE775", "#9575CD" };

    // 每次声明现建（工厂很便宜）。values = 各选中音素存的值（null = 没存）。摘要（侧栏那一行）在这里按值算好；
    //   画布本身只在参数面板里、永远只对应一个音素，所以只有侧栏多选时才会有多个值。
    public static TimelineCanvasConfig CreateConfig(Decor decor, IReadOnlyList<MixStack<MixTarget>?> values)
    {
        var common = Common(values, out bool mixed);
        // 标签栏按钮 / 焦点圆点用最上面一层的颜色（调色板第一个），与画布里最显眼的那层对上。
        return TimelineCanvasConfig.Create(host => new Canvas(host, decor, common))
            .WithColor(Palette[0])
            .WithSummary(Summary(decor, common, mixed));
    }

    static string Summary(Decor decor, MixStack<MixTarget>? value, bool mixed)
    {
        if (mixed)
            return L.Tr("(Multiple)");
        var targets = (value?.Layers ?? decor.Legacy?.Layers.Select(l => l.Layer).ToList() ?? [])
            .Where(l => l.Target.Length > 0).Reverse().Select(l => l.Target).ToList();
        if (targets.Count == 0)
            return L.Tr("No target");
        string joined = string.Join(", ", targets);
        return decor.Symbol is { Length: > 0 } symbol ? $"{symbol} → {joined}" : joined;
    }

    static MixStack<MixTarget>? Common(IReadOnlyList<MixStack<MixTarget>?> values, out bool mixed)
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

    sealed class Canvas : MixStackCanvas<MixTarget>
    {
        const double EditMinWidth = 80;   // 输入目标音素的弹出文本框至少这么宽（可以超出画布）
        static readonly CanvasTextStyle EditStyle = CanvasTextStyle.Create().WithFontSize(12).WithAlignment(CanvasAlignment.LeftCenter);
        const string TargetCommand = "target";
        const string LanguageCommand = "lang:";

        public Canvas(ITimelineCanvasHost host, Decor decor, MixStack<MixTarget>? value) : base(host)
        {
            mHost = host;
            mDecor = decor;
            mValue = value;
        }

        ICanvasTimeAxis Axis => mHost.TimeAxis;
        protected override MixStack<MixTarget> Committed => mValue ?? Converted();
        protected override bool WasSet => mValue != null;
        protected override PropertyValue Write(MixStack<MixTarget> stack) => PhonemeMixStore.Write(stack);

        double SpanStart => Axis.XToSecond(0);
        double SpanEnd => Axis.XToSecond(mHost.Width);
        protected override double X(double pos) => Axis.SecondToX(SpanStart + (SpanEnd - SpanStart) * pos);

        protected override double PosAt(double x)
        {
            double start = SpanStart, length = SpanEnd - start;
            return length > 0 ? (Axis.XToSecond(x) - start) / length : 0;
        }

        protected override double MinGap => 0.001;
        protected override (double Min, double Max) PosRange => (0, 1);
        protected override CanvasToolScope? ToolScope => CanvasToolScope.PhonemeMix;
        protected override string OriginalName => mDecor.Symbol is { Length: > 0 } symbol ? symbol : L.Tr("Original phoneme");

        protected override string LayerName(MixTarget layer)
        {
            string name = layer.Target.Length > 0 ? layer.Target : "?";
            return layer.Language.Length > 0 && mDecor.Languages != null ? $"{name} · {LanguageName(layer.Language)}" : name;
        }

        string LanguageName(string id)
            => mDecor.Languages?.FirstOrDefault(l => l.Id == id).Display is { Length: > 0 } display ? display : id;

        // 颜色按层从上往下数：最上面一层用第 1 个颜色，往下依次。新层总加在最下面，所以加层不会改已有层的颜色，
        //   同一块画布里也不会撞色。没有目标：灰（这一层不起作用）。
        protected override Color LayerColor(int index, MixTarget layer)
            => layer.Target.Length > 0 ? Color.FromHex(Palette[(Stack.Layers.Count - 1 - index) % Palette.Length]) : Fallback;

        protected override string EmptyHint => L.Tr("Click + to add a target phoneme");
        protected override bool CommitValue(PropertyValue value, (double Start, double End)? span) => mHost.CommitValue(value);
        protected override bool CanAdd(MixStack<MixTarget> stack) => true;

        protected override async Task<MixTarget?> PickNewLayer(Rect anchor, MixStack<MixTarget> stack)
        {
            var text = await AskTarget(string.Empty, anchor);
            return text is { Length: > 0 } ? new MixTarget(text, string.Empty) : null;
        }

        async Task<string?> AskTarget(string current, Rect anchor)
        {
            var box = new Rect(anchor.Left, anchor.Top, Math.Max(anchor.Width, EditMinWidth), anchor.Height);
            return (await mHost.PopupTextBox(current, box, EditStyle))?.Trim();
        }

        protected override IReadOnlyList<ComboBoxItem> LayerMenu(int index, MixTarget layer)
        {
            var items = new List<ComboBoxItem> { new(PropertyValue.Create(TargetCommand), L.Tr("Set target phoneme…")) };
            if (mDecor.Languages is { } languages)
            {
                // 当前语言标在项尾（标在前面会让这一项文字错位）。
                string Mark(string id, string text) => id == layer.Language ? text + "  ✓" : text;
                var options = new List<ComboBoxItem> { new(PropertyValue.Create(LanguageCommand), Mark("", L.Tr("(follow phoneme)"))) };
                options.AddRange(languages.Select(l => new ComboBoxItem(PropertyValue.Create(LanguageCommand + l.Id), Mark(l.Id, l.Display))));
                items.Add(new ComboBoxItem(L.Tr("Language"), options));
            }
            return items;
        }

        protected override async Task OnLayerCommand(int index, string command, Rect anchor)
        {
            var layer = Stack.Layers[index];
            if (command == TargetCommand)
            {
                var text = await AskTarget(layer.Target, anchor);
                if (text == null)
                    return;   // Esc / 实例已作废
                ApplyLayers(text.Length > 0 ? Stack.ReplaceLayer(index, layer with { Target = text }) : Stack.RemoveLayer(index));
            }
            else if (command.StartsWith(LanguageCommand, StringComparison.Ordinal))
            {
                ApplyLayers(Stack.ReplaceLayer(index, layer with { Language = command[LanguageCommand.Length..] }));
            }
        }

        // 1.0 数据 → 叠层：在本音素的显示时间段里均匀取 LegacySamples 个位置，各槽曲线按秒取值、逐位置按 1.0 的口径归一（所有槽一起，
        //   没设目标的槽也占份额），再取出设了目标的那些层、简化成列。时间段随速度表 / 排版变，按起止重算。
        MixStack<MixTarget> Converted()
        {
            if (mDecor.Legacy is not { } legacy)
                return new MixStack<MixTarget>([], []);
            double start = SpanStart, end = SpanEnd;
            if (mConverted != null && mConvertedSpan == (start, end))
                return mConverted;
            var layers = legacy.Layers.Select(l => l.Layer).ToList();
            var positions = new double[LegacySamples];
            var samples = new double[LegacySamples][];
            for (int k = 0; k < LegacySamples; k++)
            {
                double t = (k + 0.5) / LegacySamples;
                double second = start + (end - start) * t;
                var all = MixStack.Normalize(legacy.Curves.Select(c => c == null ? 0 : Math.Clamp(c.ValueAt(second), 0, 1)).ToArray());
                positions[k] = t;
                samples[k] = legacy.Layers.Select(l => l.Slot - 1 < all.Length ? all[l.Slot - 1] : 0).ToArray();
            }
            mConverted = MixStack.FromSamples(layers, positions, samples, LegacyTolerance);
            mConvertedSpan = (start, end);
            return mConverted;
        }

        readonly ITimelineCanvasHost mHost;
        readonly Decor mDecor;
        readonly MixStack<MixTarget>? mValue;
        MixStack<MixTarget>? mConverted;
        (double, double) mConvertedSpan;
    }
}
