using System;
using System.Collections.Generic;
using System.Linq;
using TuneLab.Foundation;

namespace DiffSingerForTuneLab;

// 音素混合的一槽（per-phoneme）：混向哪个音素（Target，裸符号；空 = 本槽不混）、按哪种语言解析它（Language；空 = 跟随本音素语言）、
//   以及音素内的比例包络（Points；null = 跟随 part 级「音素混合 k」曲线，见 PhonemeMixEnvelopeCurve）。
public sealed record MixLayer(string Target, string Language, EnvelopePoint[]? Points)
{
    public static readonly MixLayer Empty = new(string.Empty, string.Empty, null);

    public bool Equals(MixLayer? other)
        => other is not null && Target == other.Target && Language == other.Language
           && (Points == null ? other.Points == null : other.Points != null && Points.SequenceEqual(other.Points));

    public override int GetHashCode() => HashCode.Combine(Target, Language, Points?.Length ?? -1);
}

// 音素混合在音素属性里的存储（值形状、读写、与 1.0 平铺字段的兼容）。
//   当前：per-phoneme 属性 phoneme_mixes = 定长数组（长度 = part 槽数 N，第 i 个元素 = 槽 i+1，对应 part 曲线 phoneme_mix:i+1），
//     每个元素是对象 { "mix": { "target": "i", "language": "zh", "points": [[t, v], ...] } }——
//     外面那层对象是因为画布只能作为对象成员（宿主约定），里层才是画布的值；三个成员缺省即空 / 跟随。
//   1.0：平铺键 mix_phoneme:k（目标）/ mix_phoneme_lang:k（语言），没有包络。
//   兼容（宿主开发文档 §5.2「声明里的闭包与字段演进」）：新键里某槽有值就用它，没有就用 1.0 平铺键转换出来的值——
//     画布没有默认值，这个兜底在读值时做（Effective），显示与合成走同一个函数；用户一改就写进新键，旧键从此对该槽不起作用。
public static class PhonemeMixLayers
{
    public const string KeyMixes = "phoneme_mixes";   // per-phoneme 数组
    public const string KeyLayer = "mix";             // 数组元素对象里的画布成员
    const string KeyTarget = "target";
    const string KeyLanguage = "language";
    const string KeyPoints = "points";

    // 画布值（里层对象）→ 一槽。不是对象 / 空对象 = 未设（null）。成员形状不对的按缺省处理（撤销 / preset / agent 可能写来任意形状）。
    public static MixLayer? Read(PropertyValue value) => value.ToObject(out var obj) ? Read(obj) : null;

    public static MixLayer? Read(PropertyObject value)
    {
        if (value.Map.Count == 0)
            return null;
        return new MixLayer(
            value.GetString(KeyTarget, string.Empty).Trim(),
            value.GetString(KeyLanguage, string.Empty),
            ReadPoints(value.GetValue(KeyPoints, PropertyArray.Empty)));
    }

    // 包络点列：非空数组、每个元素恰为 2 个有限 number 才算设了，钳到 [0,1]、按 t 排序（首点不必在 0：首点之前延续首点的值）；其余 null = 跟随曲线
    //   （不让形状不对的值去盖掉用户画的曲线）。
    public static EnvelopePoint[]? ReadPoints(PropertyArray array)
    {
        if (array.Count == 0)
            return null;
        var points = new List<EnvelopePoint>(array.Count);
        foreach (var item in array)
        {
            if (!item.ToArray(out var pair) || pair.Count != 2
                || !pair[0].ToDouble(out var t) || !double.IsFinite(t)
                || !pair[1].ToDouble(out var v) || !double.IsFinite(v))
                return null;
            points.Add(new EnvelopePoint(t, v));
        }
        return PhonemeMixEnvelopeCurve.Normalize(points);
    }

    // 一槽 → 画布值。只写非空成员；全空即 {}（= 未设）。
    public static PropertyValue Write(MixLayer layer)
    {
        var map = new Map<string, PropertyValue>();
        if (layer.Target.Length > 0)
            map[KeyTarget] = PropertyValue.Create(layer.Target);
        if (layer.Language.Length > 0)
            map[KeyLanguage] = PropertyValue.Create(layer.Language);
        if (layer.Points != null)
            map[KeyPoints] = new PropertyArray(layer.Points.Select(p => PropertyValue.Create(new PropertyArray(new[]
                { PropertyValue.Create(p.T), PropertyValue.Create(p.V) }))).ToList());
        return PropertyValue.Create(new PropertyObject(map));
    }

    // 1.0 平铺键转换出的一槽（k 从 1）；两个键都空 = 未设（null）。
    public static MixLayer? FromLegacy(PropertyObject phoneme, int k)
    {
        var target = phoneme.GetString(DiffSingerDeclarations.SlotKey(DiffSingerDeclarations.KeyMixPhoneme, k), string.Empty).Trim();
        var language = phoneme.GetString(DiffSingerDeclarations.SlotKey(DiffSingerDeclarations.KeyMixLanguage, k), string.Empty);
        return target.Length == 0 && language.Length == 0 ? null : new MixLayer(target, language, null);
    }

    // 新键里存的一槽（k 从 1）：数组 phoneme_mixes 的第 k 个元素；没有 / 为空 = null。
    public static MixLayer? Stored(PropertyObject phoneme, int k)
    {
        var array = phoneme.GetValue(KeyMixes, PropertyArray.Empty);
        return k - 1 < array.Count && array[k - 1].ToObject(out var element) ? Read(element.GetObject(KeyLayer)) : null;
    }

    // 生效的一槽：新键有值用新键，否则 1.0 平铺键转换（声明交给画布与合成同用这一个函数）。
    public static MixLayer? Effective(PropertyObject phoneme, int k) => Stored(phoneme, k) ?? FromLegacy(phoneme, k);
}
