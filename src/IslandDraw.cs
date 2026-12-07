using SkiaSharp;

namespace Nps2FA;

/// <summary>
/// 岛内组件与详情页共用的绘制 / 格式化工具。
///
/// ★ 为什么必须共用 ★
/// 「验证码怎么分组」「剩几秒该变红」「盾牌图标怎么画」这几件事在**组件**和**详情页**里
/// 都要出现。各写一份的结果是两处观感慢慢分叉（岛上 3+3 分组、详情页却连成一串），
/// 而这类不一致没有任何报错、只靠肉眼发现。所以几何与配色只有一份。
/// </summary>
internal static class IslandDraw
{
    /// <summary>剩余时间低于这个比例时变成「快过期」的琥珀色。</summary>
    public const float WarnRatio = 0.30f;

    /// <summary>剩余时间低于这个比例时变成「马上过期」的警示红。</summary>
    public const float CriticalRatio = 0.12f;

    /// <summary>剩余比例 → 进度条颜色。三个档位是为了让用户**瞥一眼**就知道还能不能用。</summary>
    public static SKColor ProgressColor(float ratio) => ratio switch
    {
        <= CriticalRatio => new SKColor(255, 99, 113),    // 与 WinUI 的 SystemFillColorCritical 同族
        <= WarnRatio => new SKColor(255, 196, 0),         // 琥珀
        _ => new SKColor(76, 175, 80),                     // 绿
    };

    /// <summary>
    /// 验证码的显示分组：6 位 → <c>123 456</c>，8 位 → <c>1234 5678</c>。
    /// 中间的空白是**刻意**的：连着六位数字人眼容易读错位，分组后能一眼比对。
    /// Steam 的 5 位不解码（本身就是字母数字混排），原样显示。
    /// </summary>
    public static string FormatCode(string? code, OtpKind kind)
    {
        if (string.IsNullOrEmpty(code)) return "";

        if (kind == OtpKind.Steam) return code;

        return code.Length switch
        {
            6 => code[..3] + " " + code[3..],
            8 => code[..4] + " " + code[4..],
            _ => code,
        };
    }

    /// <summary>隐私模式下的遮盖串：保持与原文**同样的分段形状**，长度不泄露信息量之外的东西。</summary>
    public static string MaskCode(OtpKind kind)
        => kind == OtpKind.Steam ? "•••••" : "••• •••";

    /// <summary>
    /// 画一个盾牌（2FA 的通用意象）。用路径而不是字符，是因为「🛡」这类表情符号在
    /// 不同 Windows 版本上的字形差异极大，而这里只有 14 像素的余地。
    /// </summary>
    public static void DrawShield(SKCanvas canvas, float centerX, float centerY, float size, SKPaint paint)
    {
        float halfWidth = size * 0.42f;
        float halfHeight = size * 0.5f;

        using var path = new SKPath();
        path.MoveTo(centerX, centerY - halfHeight);
        path.LineTo(centerX + halfWidth, centerY - halfHeight * 0.62f);
        path.LineTo(centerX + halfWidth, centerY + halfHeight * 0.15f);
        // 底部收成一个尖：用二次贝塞尔，比直线更像盾牌
        path.QuadTo(centerX + halfWidth, centerY + halfHeight * 0.78f, centerX, centerY + halfHeight);
        path.QuadTo(centerX - halfWidth, centerY + halfHeight * 0.78f, centerX - halfWidth, centerY + halfHeight * 0.15f);
        path.LineTo(centerX - halfWidth, centerY - halfHeight * 0.62f);
        path.Close();

        paint.Style = SKPaintStyle.Stroke;
        paint.StrokeWidth = Math.Max(1.2f, size * 0.11f);
        canvas.DrawPath(path, paint);

        // 内部一个小实心点，远看像一个锁孔，比纯轮廓更「有内容」
        paint.Style = SKPaintStyle.Fill;
        canvas.DrawCircle(centerX, centerY - halfHeight * 0.05f, Math.Max(1f, size * 0.085f), paint);
    }

    /// <summary>
    /// 在矩形底部画一条「剩余时间」进度下划线。
    /// 比画圆环省地方（岛内组件只有 29 像素高），信息量却一样：长度即剩余比例。
    /// </summary>
    public static void DrawProgressUnderline(SKCanvas canvas, SKRect rect, float ratio, SKColor color, float inset = 0f)
    {
        ratio = Math.Clamp(ratio, 0f, 1f);
        if (ratio <= 0f) return;

        float left = rect.Left + inset;
        float right = rect.Right - inset;
        float width = (right - left) * ratio;
        if (width <= 0.5f) return;

        float y = rect.Bottom - 1.2f;
        var paint = new SKPaint { IsAntialias = true, Color = color, Style = SKPaintStyle.Fill };
        using (paint) canvas.DrawRect(new SKRect(left, y, left + width, y + 1.6f), paint);
    }

    /// <summary>按当前主题色画一行文字；返回实际绘制宽度（供调用方接着排下一个元素）。</summary>
    public static float DrawText(SKCanvas canvas, SKPaint paint, string text, float x, float baseline, SKColor color)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        PluginFonts.Fit(paint, text);
        paint.Color = color;
        canvas.DrawText(text, x, baseline, paint);
        return paint.MeasureText(text);
    }

    /// <summary>截断到指定宽度（字体先定好，再量再截 —— 顺序错了会出现「按甲字体量、按乙字体画」）。</summary>
    public static string Truncate(SKPaint paint, string? text, float maxWidth)
    {
        if (string.IsNullOrEmpty(text)) return "";
        PluginFonts.Fit(paint, text);
        return TextLayout.Truncate(paint, text, maxWidth);
    }
}
