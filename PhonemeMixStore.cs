using System;
using System.Collections.Generic;
using System.Linq;
using TuneLab.Foundation;

namespace DiffSingerForTuneLab;

// 音素混合的一层：混向哪个音素（Target，裸符号；空 = 这一层不起作用）、按哪种语言解析它（Language；空 = 跟随本音素语言）。
public sealed record MixTarget(string Target, string Language);

// 音素混合在音素属性里的存储（值形状、读写、1.0 数据）。
//   当前：per-phoneme 属性 phoneme_mix_stack = 叠层（MixStack<MixTarget>，位置 = 音素内相对位置 0..1）：
//     {"layers": [{"target": "i", "language": "zh"}, ...], "columns": [[t, w0, w1, ...], ...]}，layers 自下而上，language 缺省即跟随。
//   1.0：part 属性 phoneme_mix_slots = 槽数 N；每个音素的平铺键 mix_phoneme:k（目标）/ mix_phoneme_lang:k（语言）；
//     比例 = part 曲线 phoneme_mix:k（各槽逐帧和 > 1 时归一）。
//   兼容（宿主开发文档 §5.2）：音素存了新值就只认新值；没存时按 1.0 数据合成（精确），画布显示由 1.0 数据换算的叠层，
//     用户一编辑就整个写成新值。
public static class PhonemeMixStore
{
    public const string Key = "phoneme_mix_stack";
    const string KeyLayers = "layers";
    const string KeyTarget = "target";
    const string KeyLanguage = "language";

    // 画布值 → 叠层。不是对象 / 没有 layers 数组 = 未设（null）。层的成员形状不对的按空处理（撤销 / preset / agent 可能写来任意形状）。
    public static MixStack<MixTarget>? Read(PropertyValue value)
    {
        if (!value.ToObject(out var obj) || !obj.Map.TryGetValue(KeyLayers, out var layersValue) || !layersValue.ToArray(out var layersArray))
            return null;
        var layers = layersArray.Select(v => v.ToObject(out var layer)
            ? new MixTarget(layer.GetString(KeyTarget, string.Empty).Trim(), layer.GetString(KeyLanguage, string.Empty))
            : new MixTarget(string.Empty, string.Empty)).ToList();
        return new MixStack<MixTarget>(layers, MixStackCodec.ReadColumns(obj, layers.Count));
    }

    public static MixStack<MixTarget>? Stored(PropertyObject phoneme) => Read(phoneme.GetValue(Key, PropertyValue.Null));

    public static PropertyValue Write(MixStack<MixTarget> stack)
        => MixStackCodec.Write(KeyLayers, stack.Layers.Select(LayerValue), stack);

    static PropertyValue LayerValue(MixTarget layer)
    {
        var map = new Map<string, PropertyValue> { [KeyTarget] = PropertyValue.Create(layer.Target) };
        if (layer.Language.Length > 0)
            map[KeyLanguage] = PropertyValue.Create(layer.Language);
        return PropertyValue.Create(new PropertyObject(map));
    }

    // 1.0 的第 k 槽（k 从 1）：目标与语言，原样（不 Trim——与 1.0 合成逐位一致）；目标空 = 该槽没设。
    public static MixTarget LegacySlot(PropertyObject phoneme, int k)
        => new(phoneme.GetString(DiffSingerDeclarations.SlotKey(DiffSingerDeclarations.KeyMixPhoneme, k), string.Empty),
            phoneme.GetString(DiffSingerDeclarations.SlotKey(DiffSingerDeclarations.KeyMixLanguage, k), string.Empty));
}
