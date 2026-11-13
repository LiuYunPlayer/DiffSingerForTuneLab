using System.Collections.Generic;
using TuneLab.SDK;

namespace DiffSingerForTuneLab;

// 插件侧自译：宿主不参与查表，插件读当前宿主语言后用自带词典出文案，未收录词回退原文（英文）。
// 面向最终用户的文案（设置项标题、下拉选项、声库名等）经此本地化。
internal static class L
{
    static readonly Dictionary<string, Dictionary<string, string>> Dict = new()
    {
        ["zh-CN"] = new()
        {
            ["Voicebank directories"] = "声库目录",
            ["Vocoder directories"] = "声码器目录",
            ["Execution device"] = "执行设备",
            ["GPU (DirectML)"] = "GPU（DirectML）",
            ["CPU"] = "CPU",
            ["Inference mode"] = "推理模式",
            ["Isolated process (recommended)"] = "隔离进程（推荐）",
            ["In-process"] = "进程内",
            ["Sampling steps"] = "采样步数",
            ["Tensor cache"] = "张量缓存",
            ["Cache size limit (MB, 0 = unlimited)"] = "缓存大小上限（MB，0 = 不限）",
            ["Speaker"] = "说话人",
            ["Speaker mix"] = "说话人混合",
            ["Original voice"] = "原音色",
            ["Click + to mix in another voice"] = "点左上角的 + 混入其他音色",
            ["Double-click to add points"] = "双击添加点",
            ["Language"] = "语言",
            ["Model"] = "模型",
            ["Version"] = "版本",
            ["Latest"] = "最新",
            ["(follow note)"] = "（跟随音符）",
            ["Mix phoneme"] = "混合音素",
            ["Mix language"] = "混合语言",
            ["(follow phoneme)"] = "（跟随音素）",
            ["Follow curve"] = "跟随曲线",
            ["No target"] = "未设置目标",
            ["{0} points"] = "{0} 个点",
            ["Target"] = "目标",
            ["Set target phoneme…"] = "设置目标音素…",
            ["(Multiple)"] = "（多个值）",
            ["Phoneme mix"] = "音素混合",
            ["Global phoneme mix"] = "全局音素混合",
            ["Phoneme mix slots"] = "音素混合槽数",
            ["Gender"] = "性别",
            ["Speed"] = "语速",
            ["Mouth opening"] = "口型",
            ["Expressiveness"] = "表现力",
            ["Tone shift"] = "音区偏移",
            // 实参轨显示名模板（{0} = 参数名）：可写的那条标注"实参"，同 key 的只读回显轨仍用裸名。
            //   用冒号而非括号——tabbar 横向空间紧，全角括号占两格、全角冒号一格。
            ["{0}: actual"] = "{0}：实参",
            ["Energy"] = "能量",
            ["Breathiness"] = "气声",
            ["Voicing"] = "发声",
            ["Tension"] = "张力",
            ["Pitch seed"] = "音高种子",
            ["Variance seed"] = "参数种子",
            ["Timbre seed"] = "音色种子",
            ["Synthesizing"] = "合成中",
        },
    };

    public static string Tr(string text)
    {
        var lang = TuneLabContext.Global.Language;
        return Dict.TryGetValue(lang, out var m) && m.TryGetValue(text, out var v) ? v : text;
    }
}
