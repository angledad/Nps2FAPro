using SkiaSharp;

namespace Nps2FA.SelfTest;

/// <summary>
/// 窗口**合成链路**的验证 —— 用户实测反馈「自定义窗口的背景是透明的，导致看不到任何文字」
/// 这个缺陷的看守。
///
/// ★ 为什么这一组必须单独存在 ★
/// <see cref="PanelTests"/> 画的每一帧都是「自己在空画布上 <c>Clear(透明)</c>，然后调
/// <c>ConfigPanel.Draw</c>」，**从来没有把窗口那层底色垫在面板底下**。
/// 而真实窗口是三层叠出来的（见 <c>PanelWindow.Redraw</c>）：
/// <list type="number">
///   <item>先把整块缓冲清成透明；</item>
///   <item>画圆角**实色底**（#1E1E1E）与描边；</item>
///   <item>把画布 **clip 到那个圆角路径**，再调 <c>ConfigPanel.Draw</c> 画面板内容。</item>
/// </list>
/// 缺陷就出在第 3 步内部：面板自己又清了一次屏。而 <c>SKCanvas.Clear</c> 的杀伤范围
/// **正好等于当前 clip** —— 此刻的 clip 恰好就是整块窗口内容区，于是底色被抹得一干二净，
/// 偏偏描边（在 <c>Restore</c> 之后才画）毫发无伤。**文字其实画了**，只是成了
/// 「白字浮在桌面上」，在浅色壁纸下等于看不见；用户看到的现象就是「背景透明 → 看不到文字」。
///
/// 这类缺陷**只有把窗口那层也画进去才会暴露**，所以这里按 <c>PanelWindow.Redraw</c>
/// 的原始顺序复刻一遍，再用像素级断言把它钉住。
///
/// ★ 实测回退值（把修复撤掉跑一遍，确认这些断言真的抓得住）★
/// 左边缘空带 7524 个像素全是 <c>#00000000</c>；窗口内部 **354850** 个全透明像素。
/// </summary>
internal static class RenderPipelineTests
{
    private const float Width = ConfigPanel.DefaultWidth;
    private const float Height = ConfigPanel.DefaultHeight;

    // 与 PanelWindow.Redraw 保持一致的几何 / 颜色常量
    private const float CornerRadius = UiLayout.WindowCornerRadius;
    private const float BorderInset = 0.75f;
    private const float ChromeStroke = 1.5f;

    /// <summary>窗口底色（PanelWindow.Redraw 里那个 <c>new SKColor(30, 30, 30)</c>）。</summary>
    private static readonly SKColor WindowBackground = new(30, 30, 30);

    /// <summary>
    /// 左边缘那条**必然空白**的竖带。
    ///
    /// 描边画在 <c>BorderInset=0.75</c> 上、宽 1.5 ⇒ 只覆盖 x ∈ [0, 1.5]；
    /// 面板的内容从 <c>Pad=16</c> 才开始。于是 x ∈ [4, 14] 这一列**不受任何文字、卡片、
    /// 按钮、分隔线影响**，是纯粹的窗口底色 —— 拿它当「底色在不在」的判据最干净。
    /// </summary>
    private const int StripLeft = 4;
    private const int StripRight = 14;

    public static void Run(TestRunner t)
    {
        var panel = new ConfigPanel(new FakePanelHost());

        // ================================================================
        // 一、先量清楚一条外部事实：canvas.Clear 到底清掉多大一块
        // ================================================================
        // 这一条断言的不是「我们的契约」，而是**做决定前必须先量清的事实** ——
        // 「面板里到底能不能清屏」完全取决于它。
        //
        // 实测（本机 SkiaSharp 2.88.8）：**Clear 只清当前 clip 覆盖的区域**。
        // 这一点决定了后面那条因果链：窗口在调面板之前刚好把画布 clip 到了圆角路径上，
        // 于是面板里一次 Clear 的杀伤范围**正好等于整块窗口内容区** ——
        // 不多不少，把底色抹得一干二净，却让描边（Restore 之后才画）活了下来。
        t.Group("Skia 语义：canvas.Clear 只清当前 clip 覆盖的区域");

        var (factPixels, factStride) = Render(64, 64, (canvas, w, h) =>
        {
            canvas.Clear(SKColors.Transparent);

            using var fill = new SKPaint { Color = new SKColor(200, 30, 30) };
            canvas.DrawRect(new SKRect(0, 0, w, h), fill);   // 整块不透明

            canvas.Save();
            canvas.ClipRect(new SKRect(16, 16, 48, 48));      // 只裁出中间
            canvas.Clear(SKColors.Transparent);               // 在 clip 内清透
            canvas.Restore();
        });

        int outsideAlpha = Pixel(factPixels, factStride, 4, 4).Alpha;    // clip 外
        int insideAlpha = Pixel(factPixels, factStride, 32, 32).Alpha;   // clip 内

        t.Info($"clip 内 Clear(透明) 之后：clip 外 (4,4) A={outsideAlpha}，clip 内 (32,32) A={insideAlpha}"
            + (outsideAlpha == 0 ? " → Clear 无视 clip" : " → Clear 只清 clip 覆盖的区域"));

        t.Eq(insideAlpha, 0, "clip 内的像素被清成透明");
        t.Eq(outsideAlpha, 255, "★ clip 外的已画内容**分毫未动** ⇒ Clear 的杀伤范围 = 当前 clip"
            + " ⇒ 面板里一次 Clear 正好把整块窗口内容区（= 那时的 clip）清掉");

        // ================================================================
        // 二、按 PanelWindow.Redraw 的顺序合成一帧，验证底色留得住
        // ================================================================
        t.Group("配置窗口的合成链：窗口底色必须留住（「背景透明 → 看不到文字」的看守）");

        var (px, stride) = Render((int)Width, (int)Height, (canvas, w, h) => DrawWindowFrame(canvas, panel, w, h));

        // 2.1 左边缘空带必须**逐像素**等于窗口底色
        int stripBad = 0;
        SKColor stripSample = default;
        for (int y = 8; y < (int)Height - 8; y++)
        {
            for (int x = StripLeft; x <= StripRight; x++)
            {
                var c = Pixel(px, stride, x, y);
                if (c != WindowBackground)
                {
                    if (stripBad == 0) stripSample = c;
                    stripBad++;
                }
            }
        }
        t.Eq(stripBad, 0, $"左边缘空带（x {StripLeft}–{StripRight}，逐行）每个像素都必须是窗口底色 #1E1E1E"
            + (stripBad == 0 ? "" : $"；首个不符的像素是 {stripSample}"));

        // 2.2 窗口内部不该有任何全透明像素 —— 底色不透明，会把它们全盖住
        int transparent = CountTransparent(px, stride, (int)Width, (int)Height);
        t.Eq(transparent, 0, "窗口内部没有全透明像素（>0 = 底色被面板抹掉了，桌面会直接透过来）");

        // 2.3 同时确认「面板真的画了东西」—— 否则 2.2 的失败会被误读成「面板什么都没画」
        int bright = CountBright(px, stride, (int)Width, (int)Height);
        t.True(bright > 0, $"面板确实往窗口里画了浅色内容（实测 {bright} 个亮像素）"
            + " ⇒ 2.2 一旦失败，原因必然是「底色被抹掉」，而不是「面板没画」");
    }

    // ====================================================================
    // 复刻 PanelWindow.Redraw 的合成顺序
    // ====================================================================

    /// <summary>
    /// 按 <c>PanelWindow.Redraw</c> 的原始顺序画一帧（不含右上角关闭按钮 ——
    /// 它落在 x &gt; w-28 处，与本节取样的左边缘空带毫无交集）。
    ///
    /// ⚠️ 不直接调 <c>PanelWindow</c> 自己的方法：那需要真建一个 Win32 分层窗口
    /// （必须建在 UI 线程、会在屏幕上闪、还依赖桌面会话）。
    /// 复刻的好处是它**能在任何环境里跑**；代价是这段顺序必须与真窗口同步维护 ——
    /// 所以两边都写了互相指认的注释。
    /// </summary>
    private static void DrawWindowFrame(SKCanvas canvas, ConfigPanel panel, int width, int height)
    {
        canvas.Clear(SKColors.Transparent);

        using var bgPaint = new SKPaint { Color = WindowBackground, IsAntialias = true };
        using var borderPaint = new SKPaint
        {
            Color = new SKColor(255, 255, 255, 95),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = ChromeStroke,
            IsAntialias = true,
        };

        var bg = new SKRoundRect(new SKRect(0, 0, width, height), CornerRadius);
        canvas.DrawRoundRect(bg, bgPaint);

        canvas.Save();
        canvas.ClipRoundRect(bg, antialias: true);
        panel.Draw(canvas, width, height);   // ← 面板只能在这个被裁好的区域里画，不能清屏
        canvas.Restore();

        var border = new SKRoundRect(
            new SKRect(BorderInset, BorderInset, width - BorderInset, height - BorderInset),
            CornerRadius - 1f);
        canvas.DrawRoundRect(border, borderPaint);
    }

    // ====================================================================
    // 像素工具
    // ====================================================================

    private static (byte[] Pixels, int Stride) Render(int width, int height, Action<SKCanvas, int, int> draw)
    {
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        draw(surface.Canvas, width, height);

        using var image = surface.Snapshot();
        using var bitmap = SKBitmap.FromImage(image);
        return (bitmap.Bytes, bitmap.RowBytes);
    }

    private static SKColor Pixel(byte[] pixels, int stride, int x, int y)
    {
        int i = y * stride + x * 4;   // Bgra8888
        return new SKColor(pixels[i + 2], pixels[i + 1], pixels[i], pixels[i + 3]);
    }

    /// <summary>
    /// 统计窗口内部**全透明**的像素数。取样区向内收 <see cref="CornerRadius"/> 像素，
    /// 保证整块都落在圆角矩形以内 —— 四角圆角之外本来就是透明的，不该算进缺陷。
    /// </summary>
    private static int CountTransparent(byte[] pixels, int stride, int width, int height)
    {
        int inset = (int)Math.Ceiling(CornerRadius);
        int count = 0;
        for (int y = inset; y < height - inset; y++)
            for (int x = inset; x < width - inset; x++)
                if (Pixel(pixels, stride, x, y).Alpha == 0) count++;
        return count;
    }

    /// <summary>统计「浅色内容」像素数（文字 / 浅色控件）—— 用来证明面板确实画了东西。</summary>
    private static int CountBright(byte[] pixels, int stride, int width, int height)
    {
        int count = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                var c = Pixel(pixels, stride, x, y);
                if (c.Alpha >= 200 && c.Red >= 200 && c.Green >= 200 && c.Blue >= 200) count++;
            }
        }
        return count;
    }
}
