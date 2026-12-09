using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TuneLab.Foundation;
using TuneLab.SDK;

namespace DiffSingerForTuneLab;

// DiffSinger voice 引擎入口。
// 职责：
//   - 经扩展设置接收「声库根目录」与「执行设备」（随宿主持久化、与工程无关）；
//   - 扫描物理模型包、合并为 voice→model→version 注册表（VoiceRegistry），缓存 VoiceSourceInfos；
//   - 解析 (voiceId + part 属性 model/version) → 具体物理包能力集（PartContext），声明面与会话据此工作；
//   - 为每条 part 建一个合成会话。
// 模型以原生 DiffSinger 目录形态存在、与本插件版本解耦：插件不打包模型，只按结构特征扫描发现。
// 设计见 docs/tunelab-voicebank-schema.md。
public sealed class DiffSingerVoiceEngine : IVoiceSynthesisEngine, IExtensionSettings
{
    const string KeyVoicebankDirs = "voicebank_dirs";
    const string KeyVocoderDirs = "vocoder_dirs";
    const string KeyExecutionProvider = "execution_provider";
    const string KeyRuntimeMode = "runtime_mode";
    const string KeySamplingSteps = "sampling_steps";
    const string KeyTensorCache = "tensor_cache";
    const string KeyCacheMaxSizeMb = "cache_max_size_mb";

    public IReadOnlyOrderedMap<string, VoiceSourceInfo> VoiceSourceInfos => mRegistry.Infos;

    // 选择器分组布局（按模型一级分组）：多角色模型（legacy spk_embed 展开、或 manifest voices 声明的 >1 个 voice）
    //   收进一个以模型名命名的组；solo 声库（单角色模型）直接留顶层、不套壳。未来要模型内更细层级再在此扩 layout。
    public IReadOnlyList<VoiceSourceLayoutItem> VoiceSourceLayout => mRegistry.Layout;

    public void Init()
    {
        EnsureDefaultDirectory();
        Rescan();
    }

    public void Destroy()
    {
        mModelCache?.Dispose();
        mModelCache = null;
    }

    public IVoiceSynthesisSession CreateSession(IVoiceSynthesisContext context)
    {
        var voiceId = context.VoiceId;
        if (!mRegistry.Contains(voiceId))
            throw new ArgumentException($"未知 voice: {voiceId}");

        var samplingSteps = (int)mSettings.GetDouble(KeySamplingSteps, 20);
        var tensorCache = mSettings.GetBoolean(KeyTensorCache, true);
        var cacheMaxSizeMb = (int)mSettings.GetDouble(KeyCacheMaxSizeMb, 4096);
        // 会话按需（每次合成）从 part 属性解析到具体物理包——故传解析委托而非固定 config。
        return new DiffSingerSynthesisSession(
            voiceId, context, rp => Resolve(voiceId, rp), EnsureModelCache(),
            samplingSteps, tensorCache, cacheMaxSizeMb);
    }

    // —— 声明（引擎层、纯函数 of (part 声库 + part 值)；宿主在每次 part 参数 commit 时按当前值重算 diff 到 UI）——
    //   多选 part 跨声库的契约：只暴露所有选中 part 的解析包**共有**的 config 项（按 key 取交集）。
    //   单选即退化为该包全量；无选中 / 全未知 → 空声明（不抛）。
    public IReadOnlyOrderedMap<PropertyKey, AutomationConfig> GetAutomationConfigs(IVoiceSynthesisPartPropertyContext context)
    {
        // 1.0 的混合轨按 part 各自判（画布设没设、轨上有没有内容），多选时与其它项一样取交集。
        return CommonItems(context.Parts
            .Select(p => (Pc: Resolve(p.VoiceId, p.PartProperties), Part: p))
            .Where(x => x.Pc != null)
            .Select(x => (IReadOnlyOrderedMap<PropertyKey, AutomationConfig>)DiffSingerDeclarations.BuildAutomationConfigs(
                x.Pc!, DiffSingerDeclarations.LegacyMixTracks(x.Part), DiffSingerDeclarations.LegacyPhonemeMixCurves(x.Pc!, x.Part),
                DiffSingerDeclarations.LegacySeedTracks(x.Pc!, x.Part))));
    }

    public IReadOnlyOrderedMap<PropertyKey, AutomationConfig> GetSynthesizedParameterConfigs(IVoiceSynthesisPartPropertyContext context)
        => CommonItems(SelectedContexts(context).Select(pc =>
            (IReadOnlyOrderedMap<PropertyKey, AutomationConfig>)DiffSingerDeclarations.BuildReadbackConfigs(pc.Config)));

    public ObjectConfig GetPartPropertyConfig(IVoiceSynthesisPartPropertyContext context)
    {
        var merged = context.Parts.Select(p => p.PartProperties).Merge();
        return ObjectConfig.Create(CommonItems(SelectedContexts(context).Select(pc => DiffSingerDeclarations.BuildPartConfig(pc, merged).Properties)));
    }

    public ObjectConfig GetNotePropertyConfig(IVoiceSynthesisNotePropertyContext context)
        => Resolve(context.Part.VoiceId, context.Part.PartProperties) is { } pc ? DiffSingerDeclarations.BuildNoteConfig(pc, context) : EmptyConfig;

    // 音素属性声明（核相对 slot 键控 map，口径 = SDK PhonemeSlots）：语言覆盖 + 音素混合叠层画布（见 PhonemeMixCanvas）。
    //   多语言 / 能力声库才有内容，否则空 map。画布的值在声明时给（宿主不读回）：逐 slot 收集各选中音素存的值，
    //   连同装饰按值捕获进画布工厂，所以每个 slot 现建一份 config（工厂很便宜）。
    //   没存新值、有 1.0 数据的音素：装饰里带上 1.0 设了目标的槽与 part 曲线的取样，画布换算成默认值显示；合成同样按 1.0 数据。
    //   单选音符才带音素级装饰（原音素、part 曲线）；多选时一个 slot 对应多个音素，只给摘要用的层。只捕获取出的值，不留存视图。
    public IReadOnlyMap<int, ObjectConfig> GetPhonemePropertyConfigs(IVoiceSynthesisNotePropertyContext context)
    {
        var map = new Map<int, ObjectConfig>();
        if (Resolve(context.Part.VoiceId, context.Part.PartProperties) is not { } pc)
            return map;
        bool phonemeMix = DiffSingerDeclarations.HasPhonemeMix(pc);
        if (!phonemeMix && !DiffSingerDeclarations.HasLanguageChoice(pc))
            return map;
        int legacySlots = phonemeMix ? DiffSingerDeclarations.MixSlots(context.Part.PartProperties) : 0;
        IReadOnlyList<(string Id, string Display)>? languages =
            DiffSingerDeclarations.HasLanguageChoice(pc) ? DiffSingerDeclarations.EffectiveLanguages(pc) : null;
        bool single = context.Notes.Count == 1;
        foreach (int slot in context.Notes.UnionSlots())
        {
            TimelineCanvasConfig? mix = null;
            if (phonemeMix)
            {
                var members = context.Notes.Select(n => n.PhonemeAt(slot)).OfType<IVoiceSynthesisPhonemeView>().ToList();
                var values = members.Select(ph => PhonemeMixStore.Stored(ph.Properties)).ToList();
                bool one = single && members.Count == 1;
                PhonemeMixCanvas.Legacy? legacy = null;
                if (legacySlots > 0 && members.Count > 0 && values[0] == null)
                {
                    var props = members[0].Properties;
                    var layers = Enumerable.Range(1, legacySlots)
                        .Select(k => (Slot: k, Layer: PhonemeMixStore.LegacySlot(props, k)))
                        .Where(l => l.Layer.Target.Length > 0).ToList();
                    if (layers.Count > 0)
                    {
                        var note = context.Notes[0];
                        var curves = Enumerable.Range(1, legacySlots)
                            .Select(k => one ? SampleCurve(context.Part, k, note.StartTime - 1, note.EndTime + 0.5) : null).ToList();
                        legacy = new PhonemeMixCanvas.Legacy(layers, curves);
                    }
                }
                mix = PhonemeMixCanvas.CreateConfig(new PhonemeMixCanvas.Decor(one ? members[0].Symbol : null, languages, legacy), values);
            }
            map.Add(slot, DiffSingerDeclarations.BuildPhonemeConfig(pc, mix));
        }
        return map;
    }

    // 时间轴 lane 画布：说话人混合叠层（声库有可混入的其他音色才声明）、重录（声库声明了任一类 retake 才声明）。值从声明视图取、
    //   按值捕获进工厂；画布是 part 级的，多选 part 时只看第一个（参数面板一次只编辑一个 part）。附上 1.0 的数据——
    //   混合：没设过时所选的层与 mix:<suffix> 曲线的取样，画布换算成默认值；重摇：种子曲线的逐点 seed，画布画成"旧 take"底子。
    public IReadOnlyOrderedMap<PropertyKey, TimelineLaneCanvasConfig> GetTimelineLaneCanvasConfigs(IVoiceSynthesisPartPropertyContext context)
    {
        var map = new OrderedMap<PropertyKey, TimelineLaneCanvasConfig>();
        if (context.Parts.Count == 0 || Resolve(context.Parts[0].VoiceId, context.Parts[0].PartProperties) is not { } pc)
            return map;
        var part = context.Parts[0];
        AddSpeakerMixCanvas(map, pc, part);
        AddRetakeCanvas(map, pc, part);
        return map;
    }

    static void AddRetakeCanvas(OrderedMap<PropertyKey, TimelineLaneCanvasConfig> map, PartContext pc, IVoiceSynthesisPartView part)
    {
        var rows = DiffSingerDeclarations.RetakeRows(pc.Resolved);
        if (!rows.Any(r => r))
            return;
        var stored = part.TimelineLaneCanvases.TryGetValue(RetakeCanvas.Id, out var value) ? RetakeCanvas.Read(value) : null;
        // 音符按宿主显示的样子截：人声"后盖前"，止点不越过下一个音符的起点。
        var sorted = part.Notes.OrderBy(n => n.StartTime).ToList();
        var notes = sorted.Select((n, i) => new RetakeCanvas.Block(n.StartTime,
            i + 1 < sorted.Count ? Math.Min(n.EndTime, sorted[i + 1].StartTime) : n.EndTime, n.Lyric))
            .Where(n => n.End > n.Start).ToList();
        // 音素：会话合成后登记的时间线（还没合成 = 空，画布先用音符块顶着）。
        var phonemes = RetakeCanvas.Timelines.TryGetValue(part.PartId, out var timeline) ? timeline : [];
        var legacy = new RetakeCanvas.LegacySeeds?[3];
        if (part.Notes.Count > 0)
        {
            double start = part.Notes.Min(n => n.StartTime) - 1, end = part.Notes.Max(n => n.EndTime) + 1;
            for (int r = 0; r < 3; r++)
                if (rows[r])
                    legacy[r] = SampleSeeds(part, DiffSingerDeclarations.SeedKeys[r], start, end);
        }
        var decor = new RetakeCanvas.Decor(part.PartId, stored, rows, phonemes, notes, legacy);
        map.Add((RetakeCanvas.Id, L.Tr("Retake")), RetakeCanvas.CreateConfig(decor));
    }

    // 1.0 的种子曲线在整个 part 的音符范围内按 5ms 逐点取 seed（至多 40000 点）；没有这条轨 → null。
    static RetakeCanvas.LegacySeeds? SampleSeeds(IVoiceSynthesisPartView part, string key, double start, double end)
    {
        if (!part.Automations.TryGetValue(key, out var evaluator))
            return null;
        int n = Math.Clamp((int)Math.Ceiling((end - start) / 0.005) + 1, 2, 40000);
        double step = (end - start) / (n - 1);
        var positions = Enumerable.Range(0, n).Select(i => start + step * i).ToArray();
        return new RetakeCanvas.LegacySeeds(start, step, evaluator.Evaluate(positions).Select(DiffSingerDeclarations.SeedFromCurve).ToArray());
    }

    static void AddSpeakerMixCanvas(OrderedMap<PropertyKey, TimelineLaneCanvasConfig> map, PartContext pc, IVoiceSynthesisPartView part)
    {
        var set = SpeakerSet.Compute(pc.Resolved);
        var candidates = DiffSingerDeclarations.MixCandidates(set).ToList();
        if (candidates.Count == 0)
            return;
        var stored = part.TimelineLaneCanvases.TryGetValue(SpeakerMixCanvas.Id, out var value) ? SpeakerMixCanvas.Read(value) : null;
        var initial = DiffSingerDeclarations.LegacyMixSelection(part.PartProperties).Where(s => candidates.Any(c => c.Suffix == s)).ToList();
        var legacy = new List<(string Suffix, SampledCurve Curve)>();
        if (stored == null && part.Notes.Count > 0)
        {
            double start = part.Notes.Min(n => n.StartTime) - 1, end = part.Notes.Max(n => n.EndTime) + 1;
            foreach (var suffix in initial)
                if (SampleSpeakerMix(part, suffix, start, end) is { } curve)
                    legacy.Add((suffix, curve));
        }
        string original = set.Options.FirstOrDefault(o => o.Suffix == set.DefaultSuffix)?.Display ?? L.Tr("Original voice");
        var decor = new SpeakerMixCanvas.Decor(stored, initial, candidates, original, legacy);
        map.Add((SpeakerMixCanvas.Id, L.Tr("Speaker mix")), SpeakerMixCanvas.CreateConfig(decor));
    }

    // 旧的说话人混合曲线 mix:<suffix> 在整个 part 的音符范围内按 10ms 取样（至多 20000 点）；没有这条轨 → null。
    static SampledCurve? SampleSpeakerMix(IVoiceSynthesisPartView part, string suffix, double start, double end)
    {
        if (!part.Automations.TryGetValue(DiffSingerDeclarations.KeyMixPrefix + suffix, out var evaluator))
            return null;
        int n = Math.Clamp((int)Math.Ceiling((end - start) / 0.01) + 1, 2, 20000);
        double step = (end - start) / (n - 1);
        var positions = Enumerable.Range(0, n).Select(i => start + step * i).ToArray();
        return new SampledCurve(start, step, evaluator.Evaluate(positions).Select(v => double.IsNaN(v) ? 0f : (float)Math.Clamp(v, 0, 1)).ToArray());
    }

    // 1.0 的 part 曲线「音素混合 k」在时间窗内按 5ms 均匀取样（全局秒，与合成采样同轴），画布换算 1.0 数据用；没有这条轨 → null。
    //   NaN（未画）按 0。时间窗要盖住本音素可能显示的范围：音素的显示时间由宿主排版、声明时拿不到，
    //   所以取 note 前后留余量（引导辅音在 note 头之前）。
    static SampledCurve? SampleCurve(IVoiceSynthesisPartView part, int k, double start, double end)
    {
        if (!part.Automations.TryGetValue(DiffSingerDeclarations.SlotKey(DiffSingerDeclarations.KeyMixCurve, k), out var evaluator))
            return null;
        int n = Math.Clamp((int)Math.Ceiling((end - start) / 0.005) + 1, 2, 2048);
        double step = (end - start) / (n - 1);
        var positions = Enumerable.Range(0, n).Select(i => start + step * i).ToArray();
        return new SampledCurve(start, step, evaluator.Evaluate(positions).Select(v => double.IsNaN(v) ? 0f : (float)Math.Clamp(v, 0, 1)).ToArray());
    }

    // 选中 part 去重后的已知解析上下文集（未知/解析失败过滤掉）。
    IEnumerable<PartContext> SelectedContexts(IVoiceSynthesisPartPropertyContext context)
        => context.Parts.Select(p => Resolve(p.VoiceId, p.PartProperties)).OfType<PartContext>();

    // 解析：voiceId + (model/version 选择) → 物理包能力集。未知 voice / 解析失败 → null。
    PartContext? Resolve(string voiceId, ResolveProps props)
        => mRegistry.Resolve(voiceId, props) is { } resolved
            ? new PartContext(ConfigForRoot(resolved.RootPath), resolved, mRegistry, voiceId)
            : null;

    // 声明面（part 视图给 PropertyObject）用：从属性抽 model/version 再解析。
    PartContext? Resolve(string voiceId, PropertyObject props)
        => Resolve(voiceId, new ResolveProps(
            props.GetString(DiffSingerDeclarations.KeyModel, string.Empty) is { Length: > 0 } m ? m : null,
            props.GetString(DiffSingerDeclarations.KeyVersion, string.Empty) is { Length: > 0 } v ? v : null));

    // 按 key 取多张有序 map 的交集（只保留每张都含的键，顺序与 value 取首张）；零张 → 空 map。
    static OrderedMap<PropertyKey, T> CommonItems<T>(IEnumerable<IReadOnlyOrderedMap<PropertyKey, T>> maps)
    {
        var list = maps.ToList();
        var result = new OrderedMap<PropertyKey, T>();
        if (list.Count == 0)
            return result;
        foreach (var kvp in list[0])
            if (list.All(m => m.ContainsKey(kvp.Key)))
                result.Add(kvp.Key, kvp.Value);
        return result;
    }

    // 声库能力集按物理 RootPath 缓存（解析每次 commit 都调，避免重复解析 dsconfig）；config 随包不可变，扫描重建时清空
    //   （「声码器目录」设置变更 → ApplySettings → Rescan 清缓存 ⇒ pitch_controllable 判定随新目录即时重算）。
    VoicebankConfig ConfigForRoot(string rootPath)
    {
        if (mConfigCache.TryGetValue(rootPath, out var cached))
            return cached;
        var config = VoicebankConfig.Load(rootPath, TuneLabContext.Global.GetLogger(), CollectVocoderRoots());
        mConfigCache[rootPath] = config;
        return config;
    }

    // 模型缓存按当前执行设备设置懒建；provider 变更则弃旧建新（旧缓存 Dispose 释放原生会话）。
    DiffSingerModelCache EnsureModelCache()
    {
        var provider = mSettings.GetString(KeyExecutionProvider, "directml");
        var runtimeMode = mSettings.GetString(KeyRuntimeMode, "subprocess");
        if (mModelCache == null || mProviderInUse != provider || mRuntimeModeInUse != runtimeMode)
        {
            mModelCache?.Dispose();
            mModelCache = new DiffSingerModelCache(provider, runtimeMode, TuneLabContext.Global.GetLogger());
            mProviderInUse = provider;
            mRuntimeModeInUse = runtimeMode;
        }
        mModelCache.VocoderRoots = CollectVocoderRoots();   // 每次刷入：改「声码器目录」设置即时生效，无需重建缓存/重启
        return mModelCache;
    }

    // —— 扩展设置（设置 > 扩展 面板，随宿主持久化、跨工程共享）——
    public ObjectConfig GetSettingsConfig(IExtensionSettingsContext context)
    {
        var properties = new OrderedMap<PropertyKey, IControllerConfig>
        {
            {
                (KeyVoicebankDirs, L.Tr("Voicebank directories")),
                DirListConfig(context.Settings, KeyVoicebankDirs)
            },
            {
                (KeyVocoderDirs, L.Tr("Vocoder directories")),
                DirListConfig(context.Settings, KeyVocoderDirs)
            },
            {
                (KeyExecutionProvider, L.Tr("Execution device")),
                ComboBoxConfig.Create(new List<ComboBoxItem>
                {
                    new(PropertyValue.Create("directml"), L.Tr("GPU (DirectML)")),
                    new(PropertyValue.Create("cpu"), L.Tr("CPU")),
                })
            },
            {
                (KeyRuntimeMode, L.Tr("Inference mode")),
                ComboBoxConfig.Create(new List<ComboBoxItem>
                {
                    new(PropertyValue.Create("subprocess"), L.Tr("Isolated process (recommended)")),
                    new(PropertyValue.Create("inprocess"), L.Tr("In-process")),
                })
            },
            {
                (KeySamplingSteps, L.Tr("Sampling steps")),
                SliderConfig.Integer(20, 1, 1000)
            },
            {
                (KeyTensorCache, L.Tr("Tensor cache")),
                CheckBoxConfig.Create(true)
            },
            {
                (KeyCacheMaxSizeMb, L.Tr("Cache size limit (MB, 0 = unlimited)")),
                SliderConfig.Integer(4096, 0, 102400)
            },
            {
                // 混合画布（说话人混合、音素混合）进来时的工具；面板里切换只在本次运行有效、不改这里（见 CanvasTools）。
                (CanvasTools.SettingDefaultTool, L.Tr("Default mix canvas tool")),
                ComboBoxConfig.Create(CanvasTools.Items).WithDefault(CanvasTools.ItemOf(CanvasTools.BuiltInDefault))
            },
        };
        return ObjectConfig.Create(properties);
    }

    // 目录列表（变长）：每行一个路径 TextBox、+ 追加空行。行数按当前已存值算——
    // 缺席（从未配置）= 0 行、不 seed（默认目录本就隐式生效，无需列在此）。
    static ListConfig DirListConfig(PropertyObject settings, string key)
    {
        int count = settings.GetValue(key, PropertyArray.Empty).Count;
        var elements = Enumerable.Range(0, count)
            .Select(_ => (IControllerConfig)TextBoxConfig.Create())
            .ToList();
        return ListConfig.Create(elements, [new AddableElement(TextBoxConfig.Create(), L.Tr("Directory"))]);
    }

    public void ApplySettings(PropertyObject settings)
    {
        mSettings = settings;
        CanvasTools.Default = CanvasTools.Parse(settings.GetString(CanvasTools.SettingDefaultTool, CanvasTools.ValueOf(CanvasTools.BuiltInDefault)), CanvasTools.BuiltInDefault);
        Rescan();
    }

    // —— 内部：扫描与状态 ——
    void Rescan()
    {
        var logger = TuneLabContext.Global.GetLogger();
        var roots = CollectRoots();
        var packages = VoicebankScanner.Scan(roots, logger);
        mRegistry = VoiceRegistry.Build(packages, TuneLabContext.Global.Language, logger);
        mConfigCache.Clear();   // 包集变更：弃旧声明缓存（RootPath 可能变）
        logger.Info($"DiffSinger：在 {roots.Count} 个根目录下发现 {packages.Count} 个模型包。");
    }

    List<string> CollectRoots()
    {
        var roots = new List<string> { DefaultVoicebankDirectory };
        roots.AddRange(ConfiguredDirs(KeyVoicebankDirs));
        return roots;
    }

    // 声码器搜索根 = 默认 Vocoders 目录 + 用户追加。与声库目录同构：默认始终生效、追加项在后。
    List<string> CollectVocoderRoots()
    {
        var roots = new List<string> { DiffSingerModelCache.VocodersDirectory };
        roots.AddRange(ConfiguredDirs(KeyVocoderDirs));
        return roots;
    }

    // 从设置读用户配置的目录列表（PropertyArray of string）：跳过空白行、去首尾空白。
    IEnumerable<string> ConfiguredDirs(string key)
    {
        foreach (var v in mSettings.GetValue(key, PropertyArray.Empty))
            if (v.ToString(out var s) && !string.IsNullOrWhiteSpace(s))
                yield return s.Trim();
    }

    static string DefaultVoicebankDirectory => Path.Combine(DiffSingerDeclarations.UserDataRoot, "Voices");

    static void EnsureDefaultDirectory()
    {
        try { Directory.CreateDirectory(DefaultVoicebankDirectory); }
        catch { }
        try { Directory.CreateDirectory(DiffSingerModelCache.VocodersDirectory); }
        catch { }
    }

    PropertyObject mSettings = PropertyObject.Empty;

    volatile VoiceRegistry mRegistry = VoiceRegistry.Empty;

    readonly Dictionary<string, VoicebankConfig> mConfigCache = new(StringComparer.OrdinalIgnoreCase);
    static readonly ObjectConfig EmptyConfig = ObjectConfig.Create(new OrderedMap<PropertyKey, IControllerConfig>());

    DiffSingerModelCache? mModelCache;
    string mProviderInUse = string.Empty;
    string mRuntimeModeInUse = string.Empty;
}
