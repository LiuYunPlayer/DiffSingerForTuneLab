using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TuneLab.Foundation;
using TuneLab.SDK;

namespace DiffSingerForTuneLab;

// 声明面（解析上下文 PartContext 的纯函数）：自动化轨 / 回显轨 / part 面板 / note 面板。
//   据 use_*_embed 暴露可编辑曲线、据 predict_* 暴露只读回显轨；据 manifest 暴露 voice→model→version 与白名单。
//   无 manifest（legacy）→ 退化为今天行为：整模型 1 voice、speaker 下拉 + 混音容器。
//   有 manifest → voice 即说话人、暴露 model/version 下拉、混音候选 = 同包其它暴露 voice、seed 轨按 retake 声明 gating。
// 规格集中在此、单一真相源；会话运行时复用本类的轨 key 与 variance/gender/speed/speaker 集合。设计见 docs/tunelab-voicebank-schema.md。
public static class DiffSingerDeclarations
{
    // 插件独立用户数据根：Voices（默认声库扫描根）/ Vocoders（声码器）/ Cache（张量缓存）均由此派生。
    public static string UserDataRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DiffSingerForTuneLab");

    // —— 暴露给用户的参数键（避开宿主保留名 Volume / VibratoEnvelope）——
    public const string KeyGender = "gender";
    public const string KeySpeed = "speed";
    public const string KeyMouthOpening = "shift_mouth_opening";  // SHMC alpha：键取偏移语义，给将来绝对口型轨留 "mouth_opening"
    public const string KeyExpressiveness = "expressiveness";   // pitch 表现力（PEXP）：仅 dspitch use_expr 时暴露
    public const string KeyToneShift = "tone_shift";            // 音区偏移（SHFC）：仅 pitch_controllable 声码器时暴露
    public const string KeySpeaker = "speaker";    // legacy：part 默认说话人下拉
    public const string KeyLanguage = "language";
    public const string KeyModel = "model";        // manifest：模型下拉（part 属性）
    public const string KeyVersion = "version";    // manifest：版本下拉（part 属性，"" = 最新跟随）
    // 随机种子轨（逐帧 = 时间维×值维 → 区域独立 take）：按 manifest retake 三位 gating。
    public const string KeySeedPitch = "seed_pitch";
    public const string KeySeedVariance = "seed_variance";
    public const string KeySeedAcoustic = "seed_acoustic";
    // seed 轨归一化为 [0,1]（最通用刻度，别的 retake 引擎天然兼容、撞键也不越界）；
    //   合成期 round(v·uint.MaxValue) 放大到 uint32 喂位置寻址哈希（哈希白化 → 刻度不影响噪声质量，见 DiffSingerNoise）。
    public const double SeedCurveMax = 1;
    public const string KeyMix = "mix_speakers";   // part 属性：说话人混合 tag 组，值 = suffix 数组（有序）
    // 1.0 的说话人混合（键控容器，值 = {suffix: {}}）。tag 换新键而非原键改形状（宿主开发文档 §5.2「声明里的闭包与字段演进」）：
    //   旧键不再声明；其键序转成 suffix 数组，作为新键 tag 组的默认值（见 LegacyMixDefault）——1.0 工程打开即显示原选择，
    //   用户一改就写进新键、旧值从此不起作用。
    public const string KeyMixLegacy = "speaker_mix";
    public const string KeyMixPrefix = "mix:";     // 说话人混合自动化轨 key 前缀：mix:<suffix>
    // —— 音素混合（帧级包络，N 槽；与说话人混合正交）。需重导出模型带 tokens_b/blend/encoder_out_b 输入，
    //   无该输入的老库合成期 HasInput gating 静默忽略。键按槽号 1..N（SlotKey），槽号即张量行 = 号-1——
    public const string KeyMixSlots = "phoneme_mix_slots";        // part 属性：音素混合槽数 N（0=关；N=槽 1..N）
    // 1.0 的 per-phoneme 平铺键（不再声明，只为兼容读取，见 PhonemeMixLayers）：目标音素 mix_phoneme:k / 目标语言 mix_phoneme_lang:k。
    //   现在的 per-phoneme 存储是数组 PhonemeMixLayers.KeyMixes。
    public const string KeyMixPhoneme = "mix_phoneme";
    public const string KeyMixLanguage = "mix_phoneme_lang";
    public const string KeyMixCurve = "phoneme_mix";              // part 级前缀：比例包络曲线 [0,1] → phoneme_mix:k
    public const int MaxMixSlots = 8;                             // 槽数上限（UI 理智值；模型动态支持任意 N）

    // 槽键：base:k（k 从 1）。号 = 张量槽行 k-1。
    public static string SlotKey(string baseKey, int slot) => $"{baseKey}:{slot}";
    // 槽显示名：仅一槽时省略序号（key 不受影响，槽数变化时同一 key 显示名会跟着变）。
    public static string SlotDisplay(string label, int slot, int slots) => slots == 1 ? label : $"{label} {slot}";
    // 实参轨 key：<参数名>_actual。实参轨与回显轨**同用此 key**——同 Id 即宿主的「配对」判据
    //   （点亮实参轨带亮回显、右键可把回显整段烘焙成实参轨锚点，见宿主 SynthesisBake），故两侧必须一致。
    //   为什么加后缀的是实参轨而不是偏差轨：裸名 `energy` 等是**生态标准名 + 存进工程的 key**，按 §14.1/§14.2
    //   该留给归一化偏差轨（别的引擎复用同 key 时值在量程内、语义相近）；绝对声学量与具体模型绑定、
    //   本就不该占公共名。回显 key 不进工程文件（每次合成现算），跟着改零成本。
    public static string ActualKey(string key) => key + "_actual";
    // 实参轨显示名："能量：实参"（冒号而非括号——tabbar 横向空间紧，全角括号占两格、冒号一格）。
    //   key 带 `_actual` 后缀但显示名不带——宿主明文不要求配对两侧同名，
    //   故三条轨的呈现是：偏差轨「能量」、实参轨「能量：实参」、回显 chip「能量」。
    public static string ActualDisplay(string label) => string.Format(L.Tr("{0}: actual"), label);
    // part 属性读槽数，clamp [0, MaxMixSlots]。
    public static int MixSlots(PropertyObject partProperties)
        => Math.Clamp((int)Math.Round(partProperties.GetDouble(KeyMixSlots, 0)), 0, MaxMixSlots);

    // 归一化刻度：gender 中性 0、量程 [-1,1]；speed 中性 1（=原速）、量程 [0,2]（百分比小数化）。
    public const double GenderBaseline = 0, GenderMin = -1, GenderMax = 1;
    public const double SpeedBaseline = 1, SpeedMin = 0, SpeedMax = 2;
    // SHMC 口型偏移 alpha：模型原生量程即 [-1,1]、0 = 不干预（相对模型隐式基线），无 convert 直接透传。
    public const double MouthOpeningBaseline = 0, MouthOpeningMin = -1, MouthOpeningMax = 1;
    // 表现力：混合比（OpenUtau PEXP 0~100 的小数化），1 = 满表现力（模型自由轮廓）、0 = 贴谱面音高。
    public const double ExpressivenessBaseline = 1, ExpressivenessMin = 0, ExpressivenessMax = 1;
    // 音区偏移：半音（物理单位，不归一——对齐 §14.2「归一化只对可任意定标的量做」；OpenUtau SHFC ±1200 音分 = ±12）。
    //   听感音高不变（声码器吃原始 f0）、声学按偏移后的 f0 取音色——「用另一个音区的嗓子唱这个音」。
    public const double ToneShiftBaseline = 0, ToneShiftMin = -12, ToneShiftMax = 12;

    public readonly record struct VarianceSpec(
        string Key, string Display, string Color, string ActualColor,
        Func<VoicebankConfig, bool> Use, Func<VoicebankConfig, bool> Predict,
        double OffsetMin, double OffsetMax, double OffsetNeutral,
        double AcousticMin, double AcousticMax,
        Func<float, float, float> Delta)
    {
        // 三级合成的数值面（零依赖、有单测）：本记录的数值字段照原样转过去，不另立真相源。
        //   internal（VarianceCurveSpec 与 VoicingDomainCodec 皆为插件内部类型，不进公开面）。
        internal VarianceCurveSpec Curve => new(OffsetMin, OffsetMax, OffsetNeutral, AcousticMin, AcousticMax, Delta);
    }

    // 每条 variance 参数暴露**两条编辑轨 + 一条回显轨**（分工同宿主参照实现 tests/plugins/V1.Voice，
    //   但后缀加在哪条上刻意相反，理由见 ActualKey）：
    //   · 偏差轨 `<key>`（连续、归一化、裸 key、显示名即参数名）—— 基础调教入口。相对语义：不管模型给什么，
    //     整体"这儿响一点/气一点"。重合成后仍跟随模型新输出，故换 model/version/seed 后手笔不作废。
    //   · 实参轨 `<key>_actual`（分段、真实声学单位、显示名"能量：实参"）—— 细节修改入口，与回显**同 key、同量程**
    //     ⇒ 宿主识别为配对：点亮即带亮回显、右键可把回显烘焙进来（"抓住模型这根线再改中间一段"）。
    //   · 回显轨 `<key>_actual`（只读、同量程、显示名用裸名，见 BuildReadbackConfigs）。
    //   合成顺序（见 CombineVariance）：预测 → 偏差轨 Delta 叠加 → 实参轨绘制段整帧覆盖 → clamp 喂下游。
    //   实参轨在最后 = 用户的最终决定（画的值就是喂下去的值），这也是宿主"把回显烘焙进实参轨"能保持中性的前提。
    // 偏差轨（delta 语义）归一化到小数：energy/breath/tension 中性 0、量程 [-1,1]；voicing 中性 1、量程 [0,1.25]。
    //   Delta(x=预测声学值, y=用户归一化值) 系数按小数刻度 ×100：y=1 等价旧 y=100（energy/breath ±12dB、tension ±5）。
    //   AcousticMin/Max 三处复用：实参轨量程、回显轨量程、合成期输出 clamp；OffsetMin/Max 兼作偏差轨输入 clamp
    //   （宿主数据层无量程硬契约）。
    //   voicing 有意偏离 OpenUtau（其满偏 −12dB 够不着静音底、无法做纯气声段），分两支：
    //     下行（y≤1）饱和有理项 + 十二次幂跳水项：起步斜率 48（浅笔即可闻）、消声点实测 ≈ y 0.2、y=0 恒精确触底 −96。
    //       导数刻意非单调（先陡后缓再跳水）：起步斜率 48 > 可听区平均斜率 ~32，中段必须放缓找平，
    //       末端 ~70dB 挤在最后两成行程——三项需求联立的必然形状，勿当 bug 修。
    //     上行（y>1）线性 +48(y−1)：满偏 1.25 = +12dB（与 energy 正向满偏对齐、避开 0dBFS 过载区）；
    //       中性线两侧斜率相等（48）、过线无顿挫（仅二阶导跳变）。
    //     预测 < −72dB 的帧（本就近静音）下行中段轻微下越 −96，由合成期 clamp 兜住。详见 schema 文档 §14.2。
    // 配色：偏差轨与回显轨用 Color（与本轨历来配色一致），实参轨用同色系提亮的 ActualColor——
    //   同一参数一眼可辨为一家，细线又能压在半透明回显面积上看清。
    public static readonly VarianceSpec[] Variances =
    {
        new("energy",      "Energy",      "#E573A5", "#F0A8C6", c => c.UseEnergyEmbed,      c => c.PredictEnergy,      -1, 1, 0, -96, 0, (x, y) => x + y * 12),
        new("breathiness", "Breathiness", "#73E5C2", "#A8F0DB", c => c.UseBreathinessEmbed, c => c.PredictBreathiness, -1, 1, 0, -96, 0, (x, y) => x + y * 12),
        new("voicing",     "Voicing",     "#C2E573", "#DBF0A8", c => c.UseVoicingEmbed,     c => c.PredictVoicing,      0, 1.25, 1, -96, 0,
            (x, y) => y > 1 ? x + 48 * (y - 1)
                            : x - 48 * (1 - y) / (2 - y) - (x + 72) * MathF.Pow(1 - y, 12)),
        new("tension",     "Tension",     "#A573E5", "#C6A8F0", c => c.UseTensionEmbed,     c => c.PredictTension,     -1, 1, 0, -10, 10, (x, y) => x + y * 5),
    };

    // 无预测器（!Predict 而声学仍需该输入）时的基线：取 0（声学单位）再叠偏差轨（与历史行为一致：那时 x 也取 0）。
    //   绝对量没有"中性值"可言，这只是缺基线时的唯一确定选择；实参轨画满即可完全接管。
    public const float VarianceFallback = DiffSingerVarianceCurve.Fallback;

    // manifest retake 三位（legacy → 全 false ⇒ 不暴露任何 seed 轨）。
    public static (bool Acoustic, bool Pitch, bool Variance) RetakeOf(ResolvedVoice resolved)
        => resolved.Manifest is { } m ? (m.RetakeAcoustic, m.RetakePitch, m.RetakeVariance) : (false, false, false);

    // 音素混合能力（manifest phoneme_mix；legacy/未重导出 → false ⇒ 不暴露任何音素混合 UI）。
    public static bool HasPhonemeMix(PartContext pc) => pc.Resolved.Manifest?.PhonemeMix ?? false;

    // —— 自动化轨（可编辑曲线）= 固定轨 + 已启用的说话人混合轨 ——
    //   mixSelection = 已选混合说话人（多选时为各 part 的并集，见 MixSelection）；partProperties 只供槽数等标量。
    public static OrderedMap<PropertyKey, AutomationConfig> BuildAutomationConfigs(
        PartContext pc, PropertyObject partProperties, IReadOnlyList<string> mixSelection)
    {
        var map = BuildFixedAutomationConfigs(pc.Config, RetakeOf(pc.Resolved));
        var set = SpeakerSet.Compute(pc.Resolved);
        foreach (var (suffix, display, color) in SelectedMixTracks(set, mixSelection))
            map.Add((KeyMixPrefix + suffix, display), Continuous(color, 0, 0, 1));   // 混合权重归一化 [0,1]（0=不混入）
        // 音素混合比例包络：按槽数 N 生成 phoneme_mix:1..N（逐帧 [0,1]、基线 0）。仅能力声库暴露；目标音素在 per-phoneme 面板设。
        //   逐音素画布（参数面板）已能代替它：没加点的音素才跟随这条曲线，且画布会把它画出来。所以照常声明（老工程数据照常生效）
        //   但默认不在标签栏显示，用户要用时在标签栏右键勾上。
        int mixSlots = HasPhonemeMix(pc) ? MixSlots(partProperties) : 0;
        for (int k = 1; k <= mixSlots; k++)
            map.Add((SlotKey(KeyMixCurve, k), SlotDisplay(L.Tr("Global phoneme mix"), k, mixSlots)),
                Continuous(MixColors[(k - 1) % MixColors.Length], 0, 0, 1).WithVisibility(ControllerVisibility.HiddenByDefault));
        return map;
    }

    // 固定轨（与 part 属性无关）：variance（按声库能力）+ Gender/Speed + seed（按 retake gating）。
    public static OrderedMap<PropertyKey, AutomationConfig> BuildFixedAutomationConfigs(
        VoicebankConfig config, (bool Acoustic, bool Pitch, bool Variance) retake)
    {
        var map = new OrderedMap<PropertyKey, AutomationConfig>();
        // 呈现次序（tabbar 按声明序排）= 基础调教区（四条偏差轨 + gender/speed/…）→ 实参轨四条 → seed 三条，
        //   越常用越靠前。偏差轨与实参轨**各自成块、不穿插**：穿插会让常用的四条被高级轨隔开、横向找轨要跳着看。
        foreach (var v in Variances)
            if (v.Use(config))
                map.Add((v.Key, L.Tr(v.Display)), Continuous(v.Color, v.OffsetNeutral, v.OffsetMin, v.OffsetMax));

        if (config.UseKeyShiftEmbed)
            map.Add((KeyGender, L.Tr("Gender")), Continuous("#E5A573", GenderBaseline, GenderMin, GenderMax));
        if (config.UseSpeedEmbed)
            map.Add((KeySpeed, L.Tr("Speed")), Continuous("#73B5E5", SpeedBaseline, SpeedMin, SpeedMax));
        if (config.UseShiftMouthOpeningEmbed)
            map.Add((KeyMouthOpening, L.Tr("Mouth opening")),
                Continuous("#C273E5", MouthOpeningBaseline, MouthOpeningMin, MouthOpeningMax));
        // 表现力（pitch 模型 expr 口，dspitch use_expr 声明）；音区偏移（宿主 f0 技巧，仅 pitch_controllable 声码器可行）。
        if (config.UseExpr)
            map.Add((KeyExpressiveness, L.Tr("Expressiveness")), Continuous("#E573E5", ExpressivenessBaseline, ExpressivenessMin, ExpressivenessMax));
        if (config.VocoderPitchControllable)
            map.Add((KeyToneShift, L.Tr("Tone shift")), Continuous("#73E573", ToneShiftBaseline, ToneShiftMin, ToneShiftMax));

        // 实参轨（分段、真实声学单位、`_actual` key、与回显配对）：重度用户的细节修改入口，
        //   四条**连成一块**、排在基础调教区之后 seed 之前——与上面的偏差轨一一对应、组内顺序同 Variances 表序。
        foreach (var v in Variances)
            if (v.Use(config))
                map.Add((ActualKey(v.Key), ActualDisplay(L.Tr(v.Display))), Piecewise(v.ActualColor, v.AcousticMin, v.AcousticMax));

        // seed 轨：仅当 manifest 声明对应 retake 能力时暴露（连续、基线 0、量程 [0,SeedCurveMax]）。
        //   排在最后——三条里最不常用（换 take 是偶发动作，不是逐句调教）。
        if (retake.Pitch)
            map.Add((KeySeedPitch, L.Tr("Pitch seed")), Continuous("#9E9E9E", 0, 0, SeedCurveMax, randomizable: true));
        if (retake.Variance)
            map.Add((KeySeedVariance, L.Tr("Variance seed")), Continuous("#9E9E9E", 0, 0, SeedCurveMax, randomizable: true));
        if (retake.Acoustic)
            map.Add((KeySeedAcoustic, L.Tr("Timbre seed")), Continuous("#9E9E9E", 0, 0, SeedCurveMax, randomizable: true));
        return map;
    }

    // 已启用混合的说话人 (suffix, 显示名, 稳定配色)：按 selection 的顺序（= 用户在 tag 组里排的顺序，轨的呈现序随之），
    //   跳过默认 speaker 与本包没有的 suffix（换了模型/旧数据）。配色仍按说话人在集合里的固定索引轮转
    //  （manifest voice 自带 color 则优先）——调序不换色。
    public static IEnumerable<(string Suffix, string Display, string Color)> SelectedMixTracks(SpeakerSet set, IReadOnlyList<string> selection)
    {
        foreach (var suffix in selection)
        {
            if (suffix == set.DefaultSuffix)
                continue;
            for (int i = 0; i < set.Options.Count; i++)
            {
                var opt = set.Options[i];
                if (opt.Suffix == suffix)
                {
                    yield return (opt.Suffix, opt.Display, opt.Color ?? MixColors[i % MixColors.Length]);
                    break;
                }
            }
        }
    }

    // 一个 part 的已选混合说话人（有序、去重）：新键存了数组就只看它（非字符串元素跳过）；没存则用 1.0 旧键转换来的默认值——
    //   与 tag 组此刻显示的一致（宿主未设时显示声明的默认值）。
    public static List<string> MixSelection(PropertyObject partProperties)
    {
        if (!partProperties.GetValue(KeyMix, PropertyValue.Null).ToArray(out var array))
            return LegacyMixKeys(partProperties);
        var result = new List<string>();
        foreach (var v in array)
            if (v.ToString(out var s) && !result.Contains(s))
                result.Add(s);
        return result;
    }

    static List<string> LegacyMixKeys(PropertyObject partProperties)
        => partProperties.GetObject(KeyMixLegacy).Map.Select(kvp => kvp.Key).ToList();

    // 新键 tag 组的默认值 = 旧键转换结果；多选时各 part 转换结果不一致则回到原本的默认值（空）——同 §5.2 的口径，
    //   不拿某一个 part 的旧值去冒充全体。
    public static List<string> LegacyMixDefault(IEnumerable<PropertyObject> parts)
    {
        List<string>? common = null;
        foreach (var part in parts)
        {
            var keys = LegacyMixKeys(part);
            if (common == null)
                common = keys;
            else if (!common.SequenceEqual(keys))
                return [];
        }
        return common ?? [];
    }

    // 多选：各 part 选择集的并集（首见序）。不能读合并后的属性——数组按位置合并，["A","B"] 与 ["B"] 会合成逐位 Multiple，
    //   丢掉集合语义；并集也正是宿主 tag 组多选时的显示口径（部分 part 才有的 tag 半透明显示）。
    public static List<string> MixSelection(IEnumerable<PropertyObject> parts)
    {
        var result = new List<string>();
        foreach (var part in parts)
            foreach (var s in MixSelection(part))
                if (!result.Contains(s))
                    result.Add(s);
        return result;
    }

    // 只读回显轨：仅当声学接受该量为输入且方差器能产基线时——显示实参（预测 → 偏差轨叠加 → 实参轨覆盖后的值）。
    //   key **必须**与实参轨一致（`_actual`，配对判据只认 Id）；量程一致是烘焙不出界的前提；
    //   显示名则用裸名（chip 上就叫"能量"——用户认的是物理量，"：实参"只用来标可写那条）。
    public static OrderedMap<PropertyKey, AutomationConfig> BuildReadbackConfigs(VoicebankConfig config)
    {
        var map = new OrderedMap<PropertyKey, AutomationConfig>();
        foreach (var v in Variances)
            if (v.Use(config) && v.Predict(config))
                map.Add((ActualKey(v.Key), L.Tr(v.Display)), Piecewise(v.Color, v.AcousticMin, v.AcousticMax));
        return map;
    }

    // part 级面板：manifest 暴露 model/version 下拉；legacy 暴露 speaker 下拉；两者皆可有混音容器 + 默认语言。
    //   mixDefault = 说话人混合 tag 组的默认值（1.0 旧值转换而来，见 LegacyMixDefault）。
    public static ObjectConfig BuildPartConfig(PartContext pc, PropertyObject mergedProps, IReadOnlyList<string> mixDefault)
    {
        var properties = new OrderedMap<PropertyKey, IControllerConfig>();
        var registry = pc.Registry;

        // 模型下拉（含此 voice 的模型 >1 时）：默认 = released 最新（浮动）。
        if (registry.ModelOptions(pc.VoiceId) is { } modelOptions)
        {
            properties.Add((KeyModel, L.Tr("Model")), ComboBoxConfig
                .Create(modelOptions.Select(o => new ComboBoxItem(PropertyValue.Create(o.Value), o.Display)).ToList())
                .WithDefault(PropertyValue.Create(string.Empty)));   // "" = 最新 sentinel（浮动跟随最新模型）
        }
        // 版本下拉（当前选中模型版本 >1 时）：首项 "" = 最新（跟随）。
        string? selectedModel = mergedProps.GetString(KeyModel, string.Empty) is { Length: > 0 } sm ? sm : null;
        if (registry.VersionOptions(pc.VoiceId, selectedModel) is { } versionOptions)
        {
            properties.Add((KeyVersion, L.Tr("Version")), ComboBoxConfig
                .Create(versionOptions.Select(o => new ComboBoxItem(PropertyValue.Create(o.Value), o.Display)).ToList())
                .WithDefault(PropertyValue.Create(string.Empty)));
        }

        // 默认语言：多语言切换属高频操作，排在进阶的混音容器之上。
        if (HasLanguageChoice(pc))
            properties.Add((KeyLanguage, L.Tr("Language")), LanguageCombo(EffectiveLanguages(pc), DefaultLanguageId(pc.Config, pc.Resolved)));

        // 说话人混合容器：候选 = 同包暴露 voice 中除当前 voice 外的（legacy 即旧 speaker 下拉里的其他人）。
        var set = SpeakerSet.Compute(pc.Resolved);
        if (set.Options.Any(o => o.Suffix != set.DefaultSuffix))
            properties.Add((KeyMix, L.Tr("Speaker mix")), BuildSpeakerMixConfig(set, mixDefault));

        // 音素混合槽数（仅能力声库暴露）：0=关；调到 N → 自动化面板出 N 条 phoneme_mix:k 曲线、每个音素出 N 组目标音素/语言。
        if (HasPhonemeMix(pc))
            properties.Add((KeyMixSlots, L.Tr("Phoneme mix slots")),
                DraggableNumberBoxConfig.Integer(0).WithRange(0, MaxMixSlots));

        return ObjectConfig.Create(properties);
    }

    // 说话人混合 tag 组：候选 = 同包暴露 voice 除默认（值 suffix、显示 voice 名）；默认值 = 1.0 旧值转换结果。
    //   默认值里本包没有的 suffix 照样保留——宿主显示为候选外的琥珀色，不替用户删。
    static TagConfig BuildSpeakerMixConfig(SpeakerSet set, IReadOnlyList<string> mixDefault)
        => TagConfig.Create(set.Options
                .Where(o => o.Suffix != set.DefaultSuffix)
                .Select(o => new TagItem(PropertyValue.Create(o.Suffix), o.Display))
                .ToList())
            .WithDefault(mixDefault.Select(PropertyValue.Create).ToList());

    // note 级面板：多语言暴露 per-note 语言覆盖；默认值取 part 当前默认语言。
    public static ObjectConfig BuildNoteConfig(PartContext pc, IVoiceSynthesisNotePropertyContext context)
    {
        var properties = new OrderedMap<PropertyKey, IControllerConfig>();
        if (HasLanguageChoice(pc))
        {
            var partDefault = context.Part.PartProperties.GetString(KeyLanguage, DefaultLanguageId(pc.Config, pc.Resolved));
            properties.Add((KeyLanguage, L.Tr("Language")), LanguageCombo(EffectiveLanguages(pc), partDefault));
        }
        return ObjectConfig.Create(properties);
    }

    // per-phoneme 面板：多语言时暴露 per-phoneme 语言覆盖（默认空 = 跟随 note）；按 part 槽数 N 暴露音素混合定长数组。
    //   slots 来自 part 属性 phoneme_mix_slots；数组第 i 个元素 = 槽 i+1，一块画布同时编辑目标音素 / 语言 / 音素内包络
    //   （值形状与 1.0 兼容见 PhonemeMixLayers）。layer：给槽号 k 返回该槽画布 config（声明时现建，带各音素的值与装饰，
    //   见引擎 GetPhonemePropertyConfigs）。定长数组（不是可增删的列表）：第 i 个元素与 part 曲线 phoneme_mix:i+1 绑定，
    //   长度由 part 槽数决定，用户在这里增删会让后面的槽与曲线错配。
    public static ObjectConfig BuildPhonemeConfig(PartContext pc, int slots, Func<int, CanvasLaneConfig> layer)
    {
        var props = new OrderedMap<PropertyKey, IControllerConfig>();
        if (HasLanguageChoice(pc))
        {
            var options = new List<ComboBoxItem> { new(PropertyValue.Create(string.Empty), L.Tr("(follow note)")) };
            foreach (var (id, display) in EffectiveLanguages(pc))
                options.Add(new ComboBoxItem(PropertyValue.Create(id), display));
            props.Add((KeyLanguage, L.Tr("Language")), ComboBoxConfig.Create(options).WithDefault(PropertyValue.Create(string.Empty)));
        }
        // 音素混合（帧级）：比例由本槽画布的音素内包络给，没画则由 part 级「Phoneme mix k」曲线逐帧给。
        //   调整任一项 → 宿主自动钉死该 note；目标符号合成期按语言解析、查不到即不混。
        //   定长数组 phoneme_mixes，每个元素是只含一块时间轴画布的对象：画布在钢琴窗下方的参数面板里逐音素编辑，
        //   侧栏里宿主只显示「字段名 + 摘要 + 编辑按钮」。
        if (slots > 0)
        {
            var elements = Enumerable.Range(1, slots)
                .Select(k => (IControllerConfig)ObjectConfig.Create(new OrderedMap<PropertyKey, IControllerConfig>
                {
                    { (PhonemeMixLayers.KeyLayer, L.Tr("Phoneme mix")), layer(k) },
                }))
                .ToList();
            props.Add((PhonemeMixLayers.KeyMixes, L.Tr("Phoneme mix")), ArrayConfig.Create(elements));
        }
        return ObjectConfig.Create(props);
    }

    // 多语言判据只看语言表：languages 表管「有哪些语言」；use_lang_id（→ ONNX languages 输入）只管「要不要 lang embed」，
    //   前缀音素库（多词典多语言）use_lang_id=false 照样多语言（对齐 OpenUtau：语言=phonemizer 选择，与 use_lang_id 解耦）。
    public static bool HasLanguageChoice(PartContext pc)
        => EffectiveLanguages(pc).Count > 1;

    // 有效语言 (id, 显示名)：id 来自 dsconfig 语言表；manifest 的 languages.expose 非空则按其白名单 + 顺序 + 显示名/i18n 叠加。
    public static List<(string Id, string Display)> EffectiveLanguages(PartContext pc)
    {
        var configLangs = pc.Config.Languages;
        var manifest = pc.Resolved.Manifest;
        if (manifest is not null && manifest.Languages.Count > 0)
        {
            var set = new HashSet<string>(configLangs, StringComparer.Ordinal);
            var result = manifest.Languages
                .Where(l => set.Contains(l.Id))
                .Select(l => (l.Id, I18n.Resolve(string.IsNullOrWhiteSpace(l.Name) ? l.Id : l.Name!, l.NameI18n, HostLang)))
                .ToList();
            if (result.Count > 0)
                return result;
        }
        return configLangs.Select(id => (id, id)).ToList();
    }

    // 默认语言回退链：manifest 模型级 default → 当前 voice 的 default → character.yaml default_phonemizer
    //   （OpenUtau 生态既有的作者声明，类名关键词映射语言）→ 宿主界面语言命中 → 语言表首键。
    //   每层都要求命中 dsconfig 语言表才采用；语言表键序来自训练配置、与“主语言”无必然关系，故首键仅作末位兜底。
    public static string DefaultLanguageId(VoicebankConfig config, ResolvedVoice resolved)
    {
        var (id, source) = Resolve();
        LogDefaultLanguageOnce(resolved.RootPath, id, source);
        return id;

        (string Id, string Source) Resolve()
        {
            var ids = new HashSet<string>(config.Languages, StringComparer.Ordinal);
            if (resolved.Manifest?.DefaultLanguage is { } md && ids.Contains(md))
                return (md, "manifest");
            if (resolved.CurrentVoice?.DefaultLanguage is { } vd && ids.Contains(vd))
                return (vd, "voice");
            if (PhonemizerLanguage(CharacterMetadata.Read(resolved.RootPath).DefaultPhonemizer) is { } pl && ids.Contains(pl))
                return (pl, "default_phonemizer");
            if (HostLang is { } host)
            {
                var hostLang = LangPart(host);
                if (config.Languages.FirstOrDefault(x => string.Equals(x, hostLang, StringComparison.OrdinalIgnoreCase)) is { } hl)
                    return (hl, "host");
            }
            return config.Languages.Count > 0 ? (config.Languages[0], "first-key") : (string.Empty, "none");
        }
    }

    // 诊断：每 (包, 宿主语言, 结果, 判据) 只记一次——“默认语言不符预期”类问题的现场证据，量极小不刷屏。
    static readonly HashSet<string> mLoggedLangDefaults = [];
    static void LogDefaultLanguageOnce(string rootPath, string id, string source)
    {
        var host = HostLang ?? "(null)";
        lock (mLoggedLangDefaults)
        {
            if (!mLoggedLangDefaults.Add($"{rootPath}|{host}|{id}|{source}"))
                return;
        }
        TuneLabContext.Global.GetLogger().Info(
            $"DiffSinger：默认语言 \"{id}\"（判据 {source}，宿主语言 \"{host}\"）—— {Path.GetFileName(rootPath)}");
    }

    // OpenUtau phonemizer 类名 → 语言 id（按关键词包含匹配；如 DiffSingerARPAPlusEnglishPhonemizer → en）。
    //   查无返回 null，由上层回退链继续。Jyutping 须先于 Chinese 无所谓——两词无包含关系，表序仅习惯。
    static readonly (string Keyword, string Lang)[] PhonemizerLangKeywords =
    {
        ("Jyutping", "yue"), ("Cantonese", "yue"), ("Chinese", "zh"), ("English", "en"),
        ("Japanese", "ja"), ("Korean", "ko"), ("Russian", "ru"), ("Spanish", "es"),
        ("German", "de"), ("French", "fr"), ("Italian", "it"), ("Portuguese", "pt"),
    };

    static string? PhonemizerLanguage(string? phonemizer)
    {
        if (string.IsNullOrWhiteSpace(phonemizer))
            return null;
        foreach (var (keyword, lang) in PhonemizerLangKeywords)
            if (phonemizer.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return lang;
        return null;
    }

    // "zh-CN" → "zh"（宿主 culture 的语言部；语言表键即语言码）。
    static string LangPart(string locale)
    {
        int dash = locale.IndexOf('-');
        return dash > 0 ? locale[..dash] : locale;
    }

    static string? HostLang => TuneLabContext.Global.Language;

    static ComboBoxConfig LanguageCombo(List<(string Id, string Display)> langs, string defaultValue)
        => ComboBoxConfig
            .Create(langs.Select(l => new ComboBoxItem(PropertyValue.Create(l.Id), l.Display)).ToList())
            .WithDefault(PropertyValue.Create(defaultValue));


    // 说话人混合轨 (key=mix:<suffix>, suffix)：每候选一条；同 suffix 去重。会话据此订阅 + 渲染期解析。
    public static IEnumerable<(string Key, string Suffix)> SpeakerMixTracks(SpeakerSet set)
    {
        foreach (var opt in set.Options)
            yield return (KeyMixPrefix + opt.Suffix, opt.Suffix);
    }

    // 全部候选 mix 轨 key（从解析包的 ExposedVoices）——供会话订阅期使用（彼时只有实时属性、无 PropertyObject 快照）。
    public static IEnumerable<(string Key, string Suffix)> MixTrackKeys(ResolvedVoice resolved)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var v in resolved.ExposedVoices)
        {
            var suffix = Suffix(v.Speaker);
            if (!string.IsNullOrEmpty(suffix) && seen.Add(suffix))
                yield return (KeyMixPrefix + suffix, suffix);
        }
    }

    // dsconfig 说话人条目 → 显示/匹配用 suffix（"260509a.Miku" → "Miku"；无点则原样）。
    public static string Suffix(string speaker)
    {
        int dot = speaker.LastIndexOf('.');
        return dot >= 0 && dot < speaker.Length - 1 ? speaker[(dot + 1)..] : speaker;
    }

    static readonly string[] MixColors =
    {
        "#E57373", "#F06292", "#BA68C8", "#9575CD", "#7986CB", "#64B5F6",
        "#4DD0E1", "#4DB6AC", "#81C784", "#DCE775", "#FFD54F", "#FFB74D",
    };

    // 分段轨：不调 WithDefault → DefaultValue 保持 NaN（= 分段、无基线）。
    static AutomationConfig Piecewise(string color, double min, double max)
        => AutomationConfig.Create(min, max).WithColor(color);

    // 连续轨：WithDefault 给实数基线 → 连续；按需 WithRandomizable。
    static AutomationConfig Continuous(string color, double baseline, double min, double max, bool randomizable = false)
        => AutomationConfig.Create(min, max).WithDefault(baseline).WithColor(color).WithRandomizable(randomizable);
}

// 一个 part 当前的“可用说话人集合”：驱动默认说话人、混音候选/轨、嵌入解析。
//   统一从解析包的 ExposedVoices 取（manifest 显式声明；legacy 由 dsconfig speakers 自动派生）——无 legacy 特例分支。
//   Options = 同包暴露 voices（显示=voice 名，可 i18n / 自带 color）；默认 = 当前 voice 的 speaker。
public sealed class SpeakerSet
{
    public IReadOnlyList<SpeakerOption> Options { get; }
    public string DefaultSuffix { get; }

    SpeakerSet(IReadOnlyList<SpeakerOption> options, string defaultSuffix)
    {
        Options = options;
        DefaultSuffix = defaultSuffix;
    }

    public static SpeakerSet Compute(ResolvedVoice resolved)
    {
        string? host = TuneLabContext.Global.Language;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var options = new List<SpeakerOption>();
        foreach (var v in resolved.ExposedVoices)
        {
            var suffix = DiffSingerDeclarations.Suffix(v.Speaker);
            if (string.IsNullOrEmpty(suffix) || !seen.Add(suffix))
                continue;
            var display = I18n.Resolve(string.IsNullOrWhiteSpace(v.Name) ? suffix : v.Name!, v.NameI18n, host);
            options.Add(new SpeakerOption(suffix, display, v.Color));
        }
        return new SpeakerSet(options, DiffSingerDeclarations.Suffix(resolved.VoiceSpeaker ?? string.Empty));
    }
}

public sealed record SpeakerOption(string Suffix, string Display, string? Color);
