using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TuneLab.Foundation;
using TuneLab.SDK;

using Range = TuneLab.Foundation.Range;

namespace DiffSingerForTuneLab;

// 说话人混合叠层画布（part 级时间轴 lane 画布 TimelineLaneCanvasConfig，铺满参数面板）：层 = 混入的音色（suffix），位置 = 局部 tick，
//   原成分 = 原音色。画与操作见 MixStackCanvas；「+」从候选音色里挑一个。
// 没设过（Null）时 = 1.0 的数据当默认值：层 = 1.0 part 属性 speaker_mix 所选，曲线 = 1.0 的 mix:<suffix> 曲线换算来的列
//   （旧曲线是 Hermite 插值、各自的点，只能按帧采样、规整后简化成共享列，偏差 ≤ LegacyTolerance）。合成此时仍按旧曲线（精确）；
//   第一次编辑就把这份换算结果连同这次改动整条写进画布，从此只认画布。
public static class SpeakerMixCanvas
{
    public const string Id = "speaker_mix_stack";

    const string KeySpeakers = "speakers";
    const double LegacyTolerance = 0.005;

    // 声明时按值捕获的上下文。Candidates = 可混入的音色（不含原音色）；Legacy = 没设过时 1.0 旧曲线的取样（同一组时刻，全局秒）。
    public sealed record Decor(
        MixStack<string>? Stored,
        IReadOnlyList<string> InitialSpeakers,
        IReadOnlyList<(string Suffix, string Display, string Color)> Candidates,
        string OriginalName,
        IReadOnlyList<(string Suffix, SampledCurve Curve)> Legacy);

    // 标签栏颜色：金（50°；参数配色见 DiffSingerDeclarations 的色相表）。
    public static TimelineLaneCanvasConfig CreateConfig(Decor decor)
        => TimelineLaneCanvasConfig.Create(host => new Canvas(host, decor)).WithColor("#FFCA28");

    // —— 值 ——
    //   {"speakers": ["A", "B"], "columns": [[tick, wA, wB], ...]}：speakers 自下而上；每列 = 局部 tick + 各层厚度（列的读写见 MixStackCodec）。
    //   非字符串 / 重复的音色跳过。形状整个不对 = null（当没设过）。

    public static MixStack<string>? Read(PropertyValue value)
    {
        if (!value.ToObject(out var obj) || !obj.Map.TryGetValue(KeySpeakers, out var speakersValue) || !speakersValue.ToArray(out var speakersArray))
            return null;
        var speakers = new List<string>();
        foreach (var s in speakersArray)
            if (s.ToString(out var suffix) && suffix.Length > 0 && !speakers.Contains(suffix))
                speakers.Add(suffix);
        return new MixStack<string>(speakers, MixStackCodec.ReadColumns(obj, speakers.Count));
    }

    public static PropertyValue Write(MixStack<string> stack)
        => MixStackCodec.Write(KeySpeakers, stack.Layers.Select(PropertyValue.Create), stack);

    sealed class Canvas : MixStackCanvas<string>
    {
        public Canvas(ITimelineLaneCanvasHost host, Decor decor) : base(host)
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

        ICanvasTimeAxis Axis => mHost.TimeAxis;
        protected override MixStack<string> Committed => mDecor.Stored ?? Converted();
        protected override bool WasSet => mDecor.Stored != null;
        protected override PropertyValue Write(MixStack<string> stack) => SpeakerMixCanvas.Write(stack);
        protected override double X(double pos) => Axis.TickToX(pos);
        protected override double PosAt(double x) => Axis.XToTick(x);
        protected override bool AxisIsLinear => true;   // 钢琴窗横轴是 tick 轴
        protected override CanvasToolScope? ToolScope => CanvasToolScope.SpeakerMix;
        protected override double MinGap => 1;
        protected override string OriginalName => mDecor.OriginalName;
        protected override string LayerName(string layer) => mNames.TryGetValue(layer, out var name) ? name : layer;
        protected override Color LayerColor(int index, string layer) => mColors.TryGetValue(layer, out var color) ? color : Fallback;
        protected override string EmptyHint => L.Tr("Click + to mix in another voice");

        // 提交：报会变的那段 tick；没设过（这次从旧数据切到画布，整条的声音都变）或外延到无穷时报整条。
        protected override bool CommitValue(PropertyValue value, (double Start, double End)? span)
            => WasSet && span is { } s
                ? mHost.CommitValue(value, [new Range(s.Start, s.End)])
                : mHost.CommitValue(value);

        IEnumerable<(string Suffix, string Display, string Color)> Candidates(MixStack<string> stack)
            => mDecor.Candidates.Where(c => !stack.Layers.Contains(c.Suffix));

        protected override bool CanAdd(MixStack<string> stack) => Candidates(stack).Any();

        protected override async Task<string?> PickNewLayer(Rect anchor, MixStack<string> stack)
        {
            var items = Candidates(stack).Select(c => new ComboBoxItem(PropertyValue.Create(c.Suffix), c.Display)).ToList();
            if (items.Count == 0)
                return null;
            var picked = await mHost.PopupMenu(anchor, items);
            return picked is { } value && value.ToString(out var suffix) ? suffix : null;
        }

        // 1.0 旧曲线 → 叠层：取样时刻换成局部 tick（速度表一变换算器就换一份，按引用重算），各层逐帧规整后简化成列。
        MixStack<string> Converted()
        {
            var converter = Axis.TimeConverter;
            if (mConverted == null || !ReferenceEquals(converter, mConvertedBy))
            {
                mConverted = ConvertLegacy(converter);
                mConvertedBy = converter;
            }
            return mConverted;
        }

        MixStack<string> ConvertLegacy(ITimeConverter converter)
        {
            var speakers = mDecor.InitialSpeakers;
            if (mDecor.Legacy.Count == 0)
                return new MixStack<string>(speakers, []);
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
            return MixStack.FromSamples(speakers, converter.ToTicks(seconds), samples, LegacyTolerance);
        }

        static int IndexOf(IReadOnlyList<string> list, string item)
        {
            for (int i = 0; i < list.Count; i++)
                if (list[i] == item)
                    return i;
            return -1;
        }

        readonly ITimelineLaneCanvasHost mHost;
        readonly Decor mDecor;
        readonly Dictionary<string, string> mNames = [];
        readonly Dictionary<string, Color> mColors = [];
        MixStack<string>? mConverted;
        ITimeConverter? mConvertedBy;
    }
}

// 叠层值的读写（两种画布同一种列格式）：{"<layersKey>": [...], "columns": [[pos, w0, w1, ...], ...]}。
//   读值一律校验：形状不对的列跳过，厚度规整（≥0、和 ≤1），列按位置排序。
public static class MixStackCodec
{
    const string KeyColumns = "columns";

    public static List<MixColumn> ReadColumns(PropertyObject obj, int layers)
    {
        var columns = new List<MixColumn>();
        if (obj.Map.TryGetValue(KeyColumns, out var columnsValue) && columnsValue.ToArray(out var columnsArray))
        {
            foreach (var item in columnsArray)
            {
                if (!item.ToArray(out var row) || row.Count == 0 || !row[0].ToDouble(out var pos) || !double.IsFinite(pos))
                    continue;
                var weights = new double[layers];
                for (int i = 0; i < weights.Length && i + 1 < row.Count; i++)
                    weights[i] = row[i + 1].ToDouble(out var w) ? w : 0;
                columns.Add(new MixColumn(pos, MixStack.Normalize(weights)));
            }
        }
        columns.Sort((a, b) => a.Pos.CompareTo(b.Pos));
        return columns;
    }

    public static PropertyValue Write<T>(string layersKey, IEnumerable<PropertyValue> layers, MixStack<T> stack)
    {
        var map = new Map<string, PropertyValue>
        {
            [layersKey] = PropertyValue.Create(new PropertyArray(layers.ToList())),
            [KeyColumns] = PropertyValue.Create(new PropertyArray(stack.Columns.Select(c => PropertyValue.Create(new PropertyArray(
                new[] { PropertyValue.Create(c.Pos) }.Concat(Enumerable.Range(0, stack.Layers.Count).Select(i => PropertyValue.Create(c.WeightAt(i)))).ToList()))).ToList())),
        };
        return PropertyValue.Create(new PropertyObject(map));
    }
}
