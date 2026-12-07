namespace Nps2FA;

/// <summary>
/// 界面几何常量的**唯一真源**。
///
/// ★ 为什么单独一份 ★
/// 「右上角关闭按钮」同时被两处用到：<see cref="PanelWindow"/> 要按它做命中判定，
/// 面板内容要按它给右对齐元素（置顶按钮、状态胶囊）让路。
/// 若两处各写一份数值，改一处就会漂移 —— 表现是「关闭按钮和标题按钮重叠，点下去关窗了」，
/// 这种问题肉眼很难在开发时发现（因为开发机往往是同一个缩放）。
/// </summary>
internal static class UiLayout
{
    /// <summary>关闭按钮圆心距窗口右边缘的距离（逻辑像素）。取自宿主 <c>PluginWindow</c> 的 <c>_width - 18</c>。</summary>
    public const float CloseButtonRightInset = 18f;

    /// <summary>关闭按钮圆心距窗口上边缘的距离（逻辑像素）。</summary>
    public const float CloseButtonTopInset = 16f;

    /// <summary>关闭按钮半径（逻辑像素）。</summary>
    public const float CloseButtonRadius = 10f;

    /// <summary>窗口圆角半径 —— 与宿主 <c>PluginWindow</c> 一致，用户不会觉得「换了个窗口」。</summary>
    public const float WindowCornerRadius = 14f;

    /// <summary>标题条高度：这一条用于拖动窗口，也是「至少露出这么多才算没丢」的判据。</summary>
    public const float TitleStripHeight = 34f;

    /// <summary>拖边缩放的命中宽度。</summary>
    public const float ResizeBorder = 6f;
}
