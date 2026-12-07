using SkiaSharp;

namespace Nps2FA;

/// <summary>
/// 配置面板的配色。
///
/// 本插件**不使用**宿主的 <c>RenderTheme</c>：配置窗口是插件自建的独立窗口，
/// 宿主的主题快照描述的是「灵动岛当前那一帧」的颜色（黑/白主题、淡入透明度），
/// 与一个独立窗口该长什么样无关；而且引用宿主类型会让面板无法被独立验证工程编译。
/// 因此这里给一份固定配色 —— 对齐 WinUI 3 的**深色主题** ThemeResources。
/// </summary>
internal readonly record struct PanelTheme(
    SKColor Text, SKColor SubText, SKColor Background, SKColor Accent, SKColor Box,
    SKColor Card, SKColor ControlFill, SKColor ControlFillHover, SKColor ControlFillPressed,
    SKColor Stroke, SKColor Divider, SKColor AccentFill, SKColor Error, SKColor TextTertiary)
{
    /// <summary>
    /// 独立窗口使用：**WinUI 3 深色主题**（Fluent Design），取值对照官方 ThemeResources：
    /// <list type="bullet">
    /// <item><c>SolidBackgroundFillColorBase</c> = #202020 → <see cref="Background"/></item>
    /// <item><c>CardBackgroundFillColorDefault</c> = #FFFFFF0D → <see cref="Card"/></item>
    /// <item><c>ControlFillColorDefault/Secondary/Tertiary</c> = #FFFFFF0F / 15 / 0A</item>
    /// <item><c>ControlStrokeColorDefault</c> = #FFFFFF12 → <see cref="Stroke"/></item>
    /// <item><c>DividerStrokeColorDefault</c> = #FFFFFF15 → <see cref="Divider"/></item>
    /// <item><c>TextFillColorPrimary/Secondary/Tertiary</c> = #FFFFFF / C8 / 8B</item>
    /// <item><c>AccentTextFillColorPrimary</c> = #60CDFF → <see cref="Accent"/></item>
    /// <item><c>AccentFillColorDefault</c> = #0078D4 → <see cref="AccentFill"/></item>
    /// <item><c>SystemFillColorCritical</c> = #FF99A4 → <see cref="Error"/></item>
    /// </list>
    /// 窗口底色是**实色** #202020，所以这些「半透明白」会正确地叠出层次（6% ≈ #2D2D2D、8% ≈ #303030）。
    /// </summary>
    public static PanelTheme Window => new(
        Text: new SKColor(255, 255, 255),
        SubText: new SKColor(255, 255, 255, 200),
        Background: new SKColor(32, 32, 32),
        Accent: new SKColor(96, 205, 255),
        Box: new SKColor(255, 255, 255, 15),
        Card: new SKColor(255, 255, 255, 13),
        ControlFill: new SKColor(255, 255, 255, 15),
        ControlFillHover: new SKColor(255, 255, 255, 21),
        ControlFillPressed: new SKColor(255, 255, 255, 10),
        Stroke: new SKColor(255, 255, 255, 18),
        Divider: new SKColor(255, 255, 255, 21),
        AccentFill: new SKColor(0, 120, 212),
        Error: new SKColor(255, 153, 164),
        TextTertiary: new SKColor(255, 255, 255, 139));
}
