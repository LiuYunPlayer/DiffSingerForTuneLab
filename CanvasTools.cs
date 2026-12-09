using System;
using System.Collections.Generic;
using TuneLab.Foundation;
using TuneLab.SDK;

namespace DiffSingerForTuneLab;

// 混合画布（说话人混合、音素混合）的两种工具：锚点（显示并拖锚点）/ 画笔（像宿主参数轨那样直接画）。
public enum CanvasTool { Anchor, Pen }

public enum CanvasToolScope { SpeakerMix, PhonemeMix }

// 当前工具：面板里切换的只在本次运行有效（不进工程、也不改设置——选哪个工具是操作习惯，不是数据）；
//   没切换过就用插件设置里的「混合画布默认工具」（出厂 = 锚点：混合是大粒度的几段过渡）。
public static class CanvasTools
{
    // ⚠️ 设置键是持久化引用，发布后不可改名。
    public const string SettingDefaultTool = "default_mix_tool";
    public const string ValueAnchor = "anchor";
    public const string ValuePen = "pen";
    public const CanvasTool BuiltInDefault = CanvasTool.Anchor;

    static volatile int sDefault = (int)BuiltInDefault;
    static readonly int[] sSession = [-1, -1];

    public static CanvasTool Default
    {
        get => (CanvasTool)sDefault;
        set => sDefault = (int)value;
    }

    public static CanvasTool Get(CanvasToolScope scope)
        => sSession[(int)scope] is var v and >= 0 ? (CanvasTool)v : Default;

    public static void Set(CanvasToolScope scope, CanvasTool tool) => sSession[(int)scope] = (int)tool;

    public static string ValueOf(CanvasTool tool) => tool == CanvasTool.Pen ? ValuePen : ValueAnchor;

    public static CanvasTool Parse(string value, CanvasTool fallback)
        => value == ValuePen ? CanvasTool.Pen : value == ValueAnchor ? CanvasTool.Anchor : fallback;

    public static ComboBoxItem ItemOf(CanvasTool tool) => Items[tool == CanvasTool.Pen ? 1 : 0];

    public static IReadOnlyList<ComboBoxItem> Items =>
    [
        new(PropertyValue.Create(ValueAnchor), L.Tr("Anchor Tool")),
        new(PropertyValue.Create(ValuePen), L.Tr("Pen Tool")),
    ];
}

// 画布右上角的工具切换：两个小图标按钮（锚点 / 画笔），不带文字。
public sealed class ToolToggle
{
    public const double Size = 22;
    const double Gap = 2;

    static readonly Color White = Color.FromRgb(255, 255, 255);
    static readonly CanvasBrush Back = CanvasBrush.Solid(Color.FromArgb(200, 40, 40, 44));
    static readonly CanvasBrush Hover = CanvasBrush.Solid(Color.FromArgb(220, 70, 70, 76));
    static readonly CanvasBrush Selected = CanvasBrush.Solid(Color.FromArgb(235, 96, 96, 104));
    static readonly CanvasBrush IconOn = CanvasBrush.Solid(White.WithAlpha(240));
    static readonly CanvasBrush IconOff = CanvasBrush.Solid(White.WithAlpha(130));
    static readonly CanvasBrush TipBack = CanvasBrush.Solid(Color.FromArgb(235, 16, 16, 19));
    static readonly CanvasPen TipPen = CanvasPen.Create(Color.FromHex("#4A4A55"), 1);
    static readonly CanvasBrush TipText = CanvasBrush.Solid(White.WithAlpha(235));
    static readonly CanvasTextStyle TipStyle = CanvasTextStyle.Create().WithFontSize(12);

    Rect mAnchorRect, mPenRect;
    bool mVisible;

    // 右上角对齐到 (right, top)；返回整个控件的左缘（别的内容排到它左边）。
    public double Layout(double right, double top)
    {
        mPenRect = new Rect(right - Size, top, Size, Size);
        mAnchorRect = new Rect(mPenRect.Left - Gap - Size, top, Size, Size);
        mVisible = true;
        return mAnchorRect.Left;
    }

    public void Hide() => mVisible = false;

    public CanvasTool? HitTest(Point p)
        => !mVisible ? null : mAnchorRect.Contains(p) ? CanvasTool.Anchor : mPenRect.Contains(p) ? CanvasTool.Pen : null;

    public void Draw(ICanvasDrawing d, CanvasTool current, CanvasTool? hovered)
    {
        if (!mVisible)
            return;
        DrawButton(d, mAnchorRect, current == CanvasTool.Anchor, hovered == CanvasTool.Anchor);
        DrawButton(d, mPenRect, current == CanvasTool.Pen, hovered == CanvasTool.Pen);

        // 锚点：与锚点本身同一个样子（实心点 + 圈）。
        var c = new Point(mAnchorRect.Left + Size / 2, mAnchorRect.Top + Size / 2);
        var anchorBrush = current == CanvasTool.Anchor ? IconOn : IconOff;
        d.FillEllipse(c, 2.5, 2.5, anchorBrush);
        d.StrokeEllipse(c, 6, 6, CanvasPen.Create(current == CanvasTool.Anchor ? White.WithAlpha(240) : White.WithAlpha(130), 1.2));

        // 画笔：一笔弯曲的线。
        var r = mPenRect;
        var stroke = new List<Point>();
        for (int i = 0; i <= 12; i++)
        {
            double t = i / 12.0;
            stroke.Add(new Point(r.Left + 5 + t * (Size - 10), r.Top + Size / 2 - Math.Sin(t * Math.PI * 1.6) * 4.5));
        }
        d.DrawPolyline(stroke, CanvasPen.Create(current == CanvasTool.Pen ? White.WithAlpha(240) : White.WithAlpha(130), 1.6));
    }

    // 悬停提示：画布宿主没有 tooltip，自己在按钮下方画工具名（右缘对齐按钮，不出画布右边）。要在画布其余内容之后画，才不被盖住。
    public void DrawTip(ICanvasDrawing d, CanvasTool? hovered)
    {
        if (!mVisible || hovered is not { } tool)
            return;
        var button = tool == CanvasTool.Anchor ? mAnchorRect : mPenRect;
        string text = L.Tr(tool == CanvasTool.Anchor ? "Anchor Tool" : "Pen Tool");
        var size = d.MeasureText(text, TipStyle);
        double w = size.Width + 14, h = size.Height + 8;
        var box = new Rect(Math.Max(0, mPenRect.Right - w), button.Bottom + 4, w, h);
        d.DrawRectangle(box, TipBack, TipPen, 4);
        d.DrawText(text, box, TipText, TipStyle);
    }

    static void DrawButton(ICanvasDrawing d, Rect rect, bool selected, bool hovered)
        => d.FillRectangle(rect, selected ? Selected : hovered ? Hover : Back, 4);
}
