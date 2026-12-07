using System;
using System.IO;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Nps2FA;

/// <summary>
/// 解码器要处理的**灰度图** —— 把"从哪儿来的像素"与"怎么解码"彻底解耦。
///
/// ★ 为什么中间要有一层灰度图 ★
/// 二维码有两个来源（整屏抓图、用户选的图片文件），它们给出的原始像素格式完全不同
/// （GDI 给 BGRA、SkiaSharp 给各种颜色类型）。如果让解码器直接吃这两种输入，
/// "解码逻辑"就被牵扯进"像素格式"里了 —— 而这两件事的**错误表现完全一样**（解不出码），
/// 混在一起就没法定位。所以两张来源都先归一到「0..255 的单通道灰度」，
/// 解码器只认这一种输入，验证工程也能拿磁盘上的 PNG 直接喂给它。
/// </summary>
internal sealed class QrImage
{
    public int Width { get; }
    public int Height { get; }

    /// <summary>灰度像素，行优先，长度 = <c>Width * Height</c>。0 = 黑，255 = 白。</summary>
    public byte[] Luma { get; }

    private QrImage(int width, int height, byte[] luma)
    {
        Width = width;
        Height = height;
        Luma = luma;
    }

    public byte At(int x, int y) => Luma[y * Width + x];

    /// <summary>直接从灰度数组造一张（验证工程造合成图用；也是两条来源的公共出口）。</summary>
    public static QrImage FromLuma(int width, int height, byte[] luma)
        => new(width, height, luma);

    /// <summary>
    /// 从 <b>BGRA32</b>（每像素 4 字节，顺序 B,G,R,A）造一张。
    /// GDI 抓屏（<see cref="ScreenGrab"/>）与 SkiaSharp 解码图片都走这一个出口。
    /// </summary>
    public static QrImage FromBgra32(int width, int height, byte[] bgra, int stride)
    {
        if (width <= 0 || height <= 0) throw new ArgumentException("尺寸必须为正");
        var luma = new byte[width * height];

        for (int y = 0; y < height; y++)
        {
            int rowAt = y * stride;
            int outAt = y * width;
            for (int x = 0; x < width; x++)
            {
                int i = rowAt + x * 4;
                int b = bgra[i], g = bgra[i + 1], r = bgra[i + 2];

                // Rec.601 亮度权重。用整数运算：0.299*R + 0.587*G + 0.114*B
                // ⚠️ 权重必须真的是"亮度"权重，不能用 (R+G+B)/3 —— 后者的后果是
                //    某些颜色（如绿色背景上的黑码）算出来的对比度与实际观感不符，
                //    表现成"看着挺清楚就是扫不出来"。
                int v = (77 * r + 150 * g + 29 * b) >> 8;
                luma[outAt + x] = (byte)(v > 255 ? 255 : v);
            }
        }

        return new QrImage(width, height, luma);
    }

    /// <summary>
    /// 从图片文件（PNG / JPG / BMP / GIF / WebP）读一张灰度图。失败返回 <c>null</c> 并给一句可读原因。
    ///
    /// ★ 为什么用 SkiaSharp 而不是 System.Drawing ★
    /// SkiaSharp 已经是本插件的既有依赖（宿主自带同版本），再引入一个图形库只为读图片没有道理；
    /// 而且它是跨平台的纯解码路径，不依赖 GDI+ 的编码器注册表状态。
    /// </summary>
    public static QrImage? FromFile(string path, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(path)) { error = "没有指定文件名"; return null; }

        try
        {
            if (!File.Exists(path)) { error = "文件不存在"; return null; }

            using var decoded = SKBitmap.Decode(path);
            if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0)
            {
                error = "这个文件不是能识别的图片格式";
                return null;
            }

            // 统一转成 BGRA32 再取像素：不同图片的颜色类型不同（灰度/565/RGBA/CMYK…），
            // 直接读原始像素会读到"某种颜色类型下的字节"，而不一定是我们要的三通道。
            //
            // ⚠️ 这里用「画一遍」而不是 SKBitmap.ReadPixels —— 本工程锁定的 SkiaSharp 2.88.8
            //    没有那个重载（实测 CS1061）。画一遍的额外好处是**颜色转换由 Skia 负责**，
            //    而且我们显式先填一层白底：PNG 的透明区域如果按预乘 alpha 直接读，
            //    亮度会趋近 0（=黑），于是整片透明背景会被当成一片深色区域 ——
            //    那正好会破坏"定位图形附近要有静默区"这个前提。
            var info = new SKImageInfo(decoded.Width, decoded.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bgra = new SKBitmap(info);
            using (var canvas = new SKCanvas(bgra))
            {
                canvas.Clear(SKColors.White);
                canvas.DrawBitmap(decoded, 0, 0);
            }

            var buffer = new byte[bgra.RowBytes * bgra.Height];
            Marshal.Copy(bgra.GetPixels(), buffer, 0, buffer.Length);
            return FromBgra32(bgra.Width, bgra.Height, buffer, bgra.RowBytes);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// 裁一块出来（验证工程用它模拟「二维码只占屏幕一角」的情形）。
    /// 越界部分按白色补齐 —— 而不是抛异常，因为这个方法在解码的容错路径上。
    /// </summary>
    public QrImage Crop(int left, int top, int width, int height)
    {
        var luma = new byte[width * height];
        for (int i = 0; i < luma.Length; i++) luma[i] = 255;

        for (int y = 0; y < height; y++)
        {
            int sy = top + y;
            if (sy < 0 || sy >= Height) continue;
            for (int x = 0; x < width; x++)
            {
                int sx = left + x;
                if (sx < 0 || sx >= Width) continue;
                luma[y * width + x] = Luma[sy * Width + sx];
            }
        }
        return new QrImage(width, height, luma);
    }

    /// <summary>
    /// 双线性放大（<paramref name="factor"/> 倍）。
    ///
    /// ★ 为什么解码器需要这个 ★
    /// 二维码在屏幕上被渲染得很小（一个缩略图、一张被压过的截图）时，一个模块可能只有 1~2 个像素，
    /// 而且带抗锯齿 / 缩放振铃。这时**二值化会把模块边界判偏**，行游程的 1:1:3:1:1 比例被破坏，
    /// 定位图形就找不到了。
    ///
    /// 先把**灰度**放大（注意：是放大灰度，不是放大二值图 —— 二值图已经丢掉灰度信息了，
    /// 放大它不会让边界变准），插值会把这些模糊的过渡摊开，再二值化时边界就落得更稳。
    /// 这是"小二维码"这一类失败的标准解法。
    /// </summary>
    public QrImage Upscale(int factor)
    {
        if (factor <= 1) return this;

        int w = Width * factor, h = Height * factor;
        var luma = new byte[w * h];

        for (int y = 0; y < h; y++)
        {
            double sy = (y + 0.5) / factor - 0.5;
            int y0 = (int)Math.Floor(sy);
            double fy = sy - y0;
            int y1 = Math.Min(Height - 1, Math.Max(0, y0 + 1));
            y0 = Math.Min(Height - 1, Math.Max(0, y0));

            int rowAt = y * w;
            int row0 = y0 * Width, row1 = y1 * Width;

            for (int x = 0; x < w; x++)
            {
                double sx = (x + 0.5) / factor - 0.5;
                int x0 = (int)Math.Floor(sx);
                double fx = sx - x0;
                int x1 = Math.Min(Width - 1, Math.Max(0, x0 + 1));
                x0 = Math.Min(Width - 1, Math.Max(0, x0));

                double top = Luma[row0 + x0] + (Luma[row0 + x1] - Luma[row0 + x0]) * fx;
                double bottom = Luma[row1 + x0] + (Luma[row1 + x1] - Luma[row1 + x0]) * fx;
                double v = top + (bottom - top) * fy;
                luma[rowAt + x] = (byte)Math.Clamp(v, 0, 255);
            }
        }

        return new QrImage(w, h, luma);
    }
}
