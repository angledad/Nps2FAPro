using System;
using System.Collections.Generic;
using System.Text;

namespace Nps2FA;

/// <summary>
/// 二维码解码器 —— 「扫码添加」这条路的全部算法。
///
/// ★ 为什么自己写，不引第三方库 ★
/// <list type="number">
///   <item>插件至今只依赖 SkiaSharp 一个（宿主已自带），分发包里只有 <c>Nps2FA.dll</c> 一个文件。
///         为扫码引一个解码库，就等于往分发包里塞第二个 dll，而且要与宿主的加载方式、影子拷贝、
///         单文件分发全部重新对齐一遍 —— 代价明显大于收益；</item>
///   <item>QR 解码是一条**完全确定、可逐层验证**的算法链，每一步都能被断言钉住
///         （见验证工程 <c>QrTests</c> / <c>QrReferenceTests</c>），自写的可控性反而更高。</item>
/// </list>
///
/// ── 解码链路（每一步都是一个独立可测的阶段）────────────────────────────
/// <code>
///   灰度图
///     ↓ ① 二值化      全局 Otsu / 分块自适应，各试正反两种极性
///   黑白位图
///     ↓ ② 定位        行扫描找 1:1:3:1:1 游程 → 纵向/横向交叉校验 → 聚类 → 挑出三个定位图形
///   三个中心点
///     ↓ ③ 版本与变换  由中心距/模块边长反推版本，再由三个中心解出「模块坐标 → 像素」的仿射变换
///   仿射矩阵
///     ↓ ④ 采样        在每个模块中心取一个像素 → 模块位矩阵
///   位矩阵
///     ↓ ⑤ 格式信息    两处各读 15 位，BCH 纠错后得到「纠错级别 + 掩码」
///     ↓ ⑥ 读码字      按锯齿序走遍全部非功能模块，逐位去掩码，拼成字节
///     ↓ ⑦ 解交织      按版本+级别的分块表拆成若干块
///     ↓ ⑧ RS 纠错     每块用 GF(256) 上的 Reed-Solomon 纠错
///     ↓ ⑨ 数据解码    数字 / 字母数字 / 字节 / ECI 模式 → 文本
///   文本
/// </code>
///
/// ★ 为什么"试多种二值化"而不是挑一种最好的 ★
/// 干净截图用全局 Otsu 就够；JPEG 压缩、缩放、或者"二维码贴在有底纹的网页上"这类情形下，
/// 全局阈值会把大片区域判成同一色，定位图形就找不到了；而反色（深底浅码）也需要单独一条路。
/// 与其去做一个"能自适应所有情况"的阈值算法（那种算法很难验证），不如**多试几种，
/// 用"能不能解出码"这个客观结果来选** —— 代价是失败时最多多跑几遍，收益是鲁棒性来自"多路尝试"
/// 而不是"某一条路的调参运气"。
///
/// ★ 已知不支持（两条都会**明确失败**，绝不给出错误内容）★
/// <list type="number">
///   <item><b>汉字模式</b>（Shift-JIS 的 Kanji mode）—— 本插件的实际用途是 otpauth 链接与
///         Base32 密钥，都是 ASCII；遇到汉字模式会明确失败而不是给出错误文本；</item>
///   <item><b>透视畸变</b>（手机翻拍屏幕 / 纸张的**照片**）—— 采样用的是仿射变换，
///         能处理旋转与缩放，处理不了"近大远小"。实测一张温和的透视图上，
///         两个定位图形处的模块边长就差 22%，仿射模型在远端会累积到几个模块的偏差。
///         ⚠️ 但这**不影响本功能的两个入口**：截屏与导入图片拿到的都是渲染出来的轴对齐二维码。
///         参考数据里特意留了两张透视图（<c>perspective_mild/strong</c>），
///         验证工程对它们只断言"要么解对、要么如实失败"，把这条边界钉在明处。</item>
/// </list>
/// </summary>
internal static class QrDecode
{
    // ====================================================================
    // 对外入口
    // ====================================================================

    /// <summary>
    /// 从一张灰度图里找出二维码并解出文本。成功返回文本（可能是 otpauth 链接，也可能只是密钥串）；
    /// 失败返回 <c>null</c>，<paramref name="reason"/> 给出一句可读原因（直接进状态行）。
    /// </summary>
    public static string? Decode(QrImage image, out string reason)
    {
        var grid = SampleMatrix(image, out reason);
        if (grid is null) return null;

        string? text = DecodeGrid(grid, out string gridReason);
        if (text is null) reason = gridReason;
        return text;
    }

    /// <summary>
    /// 只做「定位 + 采样」，返回模块位矩阵（<c>[row, col]</c>，true = 深色）。失败返回 <c>null</c>。
    ///
    /// ★ 为什么把这一步单独暴露出来 ★
    /// 解码失败有两个完全不同的原因："图里根本没找到码"（定位问题）与"找到了但读错了"（采样/纠错问题）。
    /// 只看"解出来的文本对不对"，这两类永远分不开。有了这个入口，验证工程可以把采样结果
    /// 与参考实现给出的**真值矩阵逐位比对** —— 一旦不一致，问题就被锁定在②③④这三步之内。
    /// </summary>
    public static bool[,]? SampleMatrix(QrImage image, out string how)
    {
        how = "";
        if (image.Width < 21 || image.Height < 21) { how = "图像太小"; return null; }

        var attempts = new List<string>();
        foreach (var attempt in Attempts)
        {
            Bitmap? bitmap = null;
            try
            {
                // 放大只对"像素不多"的图做，且只在真的需要时才做（见 Attempts 的说明）
                QrImage source = image;
                if (attempt.Upscale > 1)
                {
                    if ((long)image.Width * image.Height * attempt.Upscale * attempt.Upscale > MaxUpscaledPixels)
                    {
                        attempts.Add($"{attempt.Name}: 图太大，跳过");
                        continue;
                    }
                    source = image.Upscale(attempt.Upscale);
                }

                bitmap = attempt.Make(source);
                if (bitmap is null) { attempts.Add($"{attempt.Name}: 二值化失败"); continue; }

                if (!FindFinders(bitmap, out Finder tl, out Finder tr, out Finder bl, out string why))
                {
                    attempts.Add($"{attempt.Name}: {why}");
                    continue;
                }

                if (!EstimateVersion(tl, tr, bl, out int version, out string vwhy))
                {
                    attempts.Add($"{attempt.Name}: {vwhy}");
                    continue;
                }

                int size = version * 4 + 17;
                string geometry = "仿射";

                // ① 先用三个定位图形 + 时序图形把网格精修一遍（客观判据，见 RefineMapper 的说明）。
                //    这一步对"模块只有一两个像素"的图是决定性的；对本来就没偏的图它会原样返回。
                var mapper = RefineMapper(bitmap, AffineFromFinders(tl, tr, bl, size), size);

                var grid = Sample(bitmap, mapper, size);
                if (!LooksLikeQr(grid, version))
                {
                    attempts.Add($"{attempt.Name}: 采样结果不像二维码");
                    continue;
                }

                how = $"{attempt.Name} / {geometry}";
                return grid;
            }
            catch (Exception ex)
            {
                attempts.Add($"{attempt.Name}: 异常 {ex.GetType().Name}");
            }
            finally
            {
                bitmap?.Release();
            }
        }

        // 全部失败：把**每一种尝试**的原因都带上。
        // ★ 为什么不能只报最后一条 ★ 最后一条往往是最不相关的那条（例如"反色 + 自适应"），
        // 而真正接近成功的那条（例如"正常极性只差一点"）才是线索。
        how = attempts.Count > 0
            ? string.Join("；", attempts)
            : "图里没有找到二维码";
        if (how.Length > 300) how = how[..300] + "…";
        return null;
    }

    /// <summary>
    /// 诊断入口：把第一条能定位到三个图形的尝试的内部数据打出来（定位图形中心 / 估计版本 / 变换矩阵的作用结果）。
    ///
    /// ★ 为什么留一个"只给开发用"的方法在生产代码里 ★
    /// 解码器有九个阶段，而**失败时的报错点往往不在真正出错的那一步**：
    /// 采样偏了会报成"纠错失败"、功能图形表差一格会报成"码字数不符"。
    /// 本轮就是靠它一眼看出"仿射变换把整张网格平移了 3.5 个模块"这个真凶（33 个失败用例的症状完全一样）。
    /// 它由验证工程的 <c>--qr-cases</c> 开关调用，不参与任何生产路径。
    /// </summary>
    internal static string Diagnose(QrImage image)
    {
        foreach (var attempt in Attempts)
        {
            Bitmap? b = null;
            try
            {
                b = attempt.Make(image);
                if (b is null) continue;
                if (!FindFinders(b, out Finder tl, out Finder tr, out Finder bl, out string why))
                    return $"[{attempt.Name}] FindFinders: {why}";

                string s = $"[{attempt.Name}] bmp={b.Width}x{b.Height}"
                    + $" tl=({tl.X:0.###},{tl.Y:0.###},m={tl.Module:0.###})"
                    + $" tr=({tr.X:0.###},{tr.Y:0.###},m={tr.Module:0.###})"
                    + $" bl=({bl.X:0.###},{bl.Y:0.###},m={bl.Module:0.###})";

                if (!EstimateVersion(tl, tr, bl, out int v, out string vwhy)) return s + " EstimateVersion: " + vwhy;

                int size = v * 4 + 17;
                var map = AffineFromFinders(tl, tr, bl, size);
                map.Map(0.5, 0.5, out double x0, out double y0);
                map.Map(size - 0.5, size - 0.5, out double x1, out double y1);
                return s + $" v={v} size={size} map(0.5,0.5)=({x0:0.###},{y0:0.###})"
                     + $" map({size - 0.5},{size - 0.5})=({x1:0.###},{y1:0.###})"
                     + $" img={image.Width}x{image.Height}";
            }
            catch (Exception ex)
            {
                return $"[{attempt.Name}] 异常 {ex}";
            }
            finally { b?.Release(); }
        }
        return "没有找到任何可用于诊断的尝试";
    }

    // ====================================================================
    // ① 二值化
    // ====================================================================

    /// <summary>二值位图：只顾"每个像素是不是深色"，不管灰度。</summary>
    private sealed class Bitmap
    {
        private readonly bool[] _dark;
        public int Width { get; }
        public int Height { get; }

        public Bitmap(int width, int height)
        {
            Width = width;
            Height = height;
            _dark = new bool[width * height];
        }

        public bool Dark(int x, int y)
            => x >= 0 && y >= 0 && x < Width && y < Height && _dark[y * Width + x];

        public void Set(int x, int y, bool dark) => _dark[y * Width + x] = dark;

        public void Release() { }
    }

    private delegate Bitmap? Binarizer(QrImage image);

    /// <summary>一次尝试 = 先按倍数放大灰度（1 = 不放大），再二值化。</summary>
    private readonly struct Attempt
    {
        public readonly string Name;
        public readonly int Upscale;
        public readonly Binarizer Make;
        public Attempt(string name, int upscale, Binarizer make) { Name = name; Upscale = upscale; Make = make; }
    }

    /// <summary>放大后允许的最大像素数 —— 防止"一次抓屏 4000 万像素再放大 3 倍"把内存吃光。</summary>
    private const long MaxUpscaledPixels = 12L * 1024 * 1024;

    /// <summary>
    /// 尝试顺序：**先便宜且常见的，再昂贵且兜底的**。
    /// <list type="number">
    ///   <item>不放大 + 全局阈值（正常极性）—— 干净截图走这条，最快；</item>
    ///   <item>反色 —— 深底浅码；</item>
    ///   <item>分块自适应 —— 屏幕明暗不均 / 二维码只占一角；</item>
    ///   <item>放大 2×/3× 再二值化 —— 模块只有一两个像素的缩略图；
    ///         放在最后是因为它最贵（像素数翻 4~9 倍），而且只在前面都失败后才值得试。</item>
    /// </list>
    /// </summary>
    private static readonly Attempt[] Attempts = BuildAttempts();

    private static Attempt[] BuildAttempts()
    {
        var list = new List<Attempt>
        {
            new("全局阈值（正常极性）", 1, img => Otsu(img, invert: false)),
            new("全局阈值（反色）", 1, img => Otsu(img, invert: true)),
            new("分块自适应（正常极性）", 1, img => Adaptive(img, invert: false)),
            new("分块自适应（反色）", 1, img => Adaptive(img, invert: true)),
        };

        foreach (int factor in new[] { 2, 3 })
        {
            // 放大是在灰度上做的，交给 Attempt.Upscale 统一处理；这里只登记用哪种二值化
            list.Add(new($"放大 {factor} 倍后全局阈值", factor, img => Otsu(img, invert: false)));
            list.Add(new($"放大 {factor} 倍后分块自适应", factor, img => Adaptive(img, invert: false)));
        }

        return list.ToArray();
    }

    /// <summary>
    /// 全局 Otsu 阈值：在灰度直方图上找"类间方差最大"的那个阈值。
    /// 对截图这种"前景背景分明"的图像最合适，而且只有一个参数、没有调参空间 —— 这正是选它做首选的原因。
    /// </summary>
    private static Bitmap Otsu(QrImage img, bool invert)
    {
        var hist = new int[256];
        var luma = img.Luma;
        foreach (byte v in luma) hist[v]++;

        int total = luma.Length;
        long sum = 0;
        for (int i = 0; i < 256; i++) sum += (long)i * hist[i];

        long sumB = 0;
        int wB = 0;
        double best = -1;
        int threshold = 128;

        for (int t = 0; t < 256; t++)
        {
            wB += hist[t];
            if (wB == 0) continue;
            int wF = total - wB;
            if (wF == 0) break;
            sumB += (long)t * hist[t];

            double mB = (double)sumB / wB;
            double mF = (double)(sum - sumB) / wF;
            double between = (double)wB * wF * (mB - mF) * (mB - mF);
            if (between > best) { best = between; threshold = t; }
        }

        var bmp = new Bitmap(img.Width, img.Height);
        for (int y = 0; y < img.Height; y++)
        {
            int at = y * img.Width;
            for (int x = 0; x < img.Width; x++)
            {
                bool dark = luma[at + x] <= threshold;
                bmp.Set(x, y, invert ? !dark : dark);
            }
        }
        return bmp;
    }

    /// <summary>
    /// 分块自适应阈值：每个像素与"它周围一片的平均亮度"比，而不是与整张图的阈值比。
    ///
    /// ★ 为什么需要它 ★
    /// 全局阈值在"二维码只占屏幕一角、而屏幕另一角有一大块深色区域"时会失效 ——
    /// 那块深色会把整张图的阈值拉高，二维码里的白模块也被判成深色，定位图形直接消失。
    /// 自适应阈值只跟邻域比，天然不受这种"全局明暗不均"的影响。
    ///
    /// 实现按 8×8 分块算均值，再取每块**周围 5×5 块**的均值作为该块的阈值
    /// （取邻域而不取块自身，是为了避免"整块都是深色时阈值也被拉成深色"而丢块内对比度）。
    /// </summary>
    private static Bitmap Adaptive(QrImage img, bool invert)
    {
        const int Block = 8;

        int bw = (img.Width + Block - 1) / Block;
        int bh = (img.Height + Block - 1) / Block;
        var blockSum = new int[bw * bh];

        for (int by = 0; by < bh; by++)
        {
            int y0 = by * Block;
            int y1 = Math.Min(img.Height, y0 + Block);
            for (int bx = 0; bx < bw; bx++)
            {
                int x0 = bx * Block;
                int x1 = Math.Min(img.Width, x0 + Block);
                int sum = 0;
                for (int y = y0; y < y1; y++)
                {
                    int at = y * img.Width;
                    for (int x = x0; x < x1; x++) sum += img.Luma[at + x];
                }
                blockSum[by * bw + bx] = sum;
            }
        }

        var bmp = new Bitmap(img.Width, img.Height);
        for (int by = 0; by < bh; by++)
        {
            int y0 = by * Block;
            int y1 = Math.Min(img.Height, y0 + Block);
            for (int bx = 0; bx < bw; bx++)
            {
                int x0 = bx * Block;
                int x1 = Math.Min(img.Width, x0 + Block);

                // 邻域 5×5 块的平均亮度（越界按边界块重复计，避免出现 0 导致阈值塌到很低）
                long sum = 0;
                int count = 0;
                for (int ny = by - 2; ny <= by + 2; ny++)
                {
                    int cy = Math.Min(bh - 1, Math.Max(0, ny));
                    for (int nx = bx - 2; nx <= bx + 2; nx++)
                    {
                        int cx = Math.Min(bw - 1, Math.Max(0, nx));
                        int cw = Math.Min(Block, img.Width - cx * Block);
                        int chh = Math.Min(Block, img.Height - cy * Block);
                        if (cw <= 0 || chh <= 0) continue;
                        sum += (long)blockSum[cy * bw + cx] * Block * Block / (cw * chh);
                        count++;
                    }
                }
                int threshold = count > 0 ? (int)(sum / count) : 128;

                for (int y = y0; y < y1; y++)
                {
                    int at = y * img.Width;
                    for (int x = x0; x < x1; x++)
                    {
                        bool dark = img.Luma[at + x] <= threshold;
                        bmp.Set(x, y, invert ? !dark : dark);
                    }
                }
            }
        }
        return bmp;
    }

    // ====================================================================
    // ② 定位图形
    // ====================================================================

    /// <summary>一个候选定位图形的中心（像素坐标）与它的模块边长估计。</summary>
    private readonly struct Finder
    {
        public readonly double X, Y, Module;
        public readonly int Count;
        public Finder(double x, double y, double module, int count)
        {
            X = x; Y = y; Module = module; Count = count;
        }
    }

    /// <summary>
    /// 在一张二值图里找三个定位图形。
    ///
    /// ── 算法 ──────────────────────────────────────────────────────────────
    /// 定位图形的**任意一行**都是 深:浅:深:浅:深 = 1:1:3:1:1 的游程。
    /// 所以：逐行求出游程序列 → 滑窗取连续 5 个游程 → 起点是深色且比例符合 1:1:3:1:1 就是候选 →
    /// 再用**纵向**交叉校验（同一列上也要出现同样的比例）与**横向**交叉校验淘汰巧合 →
    /// 把位置接近的候选聚成同一个图形。
    ///
    /// ★ 为什么必须做交叉校验 ★
    /// 只看一行，图像里的普通图案（文字、边框、图标）很容易凑出一次 1:1:3:1:1。
    /// 一个"偶然"的候选会污染后面的三点选择，最终表现为"码就在那儿但解不出来"。
    /// 纵向再验一次把误报率压到极低 —— 代价只是一次列扫描。
    /// </summary>
    private static bool FindFinders(Bitmap b, out Finder tl, out Finder tr, out Finder bl, out string reason)
    {
        tl = tr = bl = default;
        reason = "没有找到定位图形";

        var candidates = new List<Finder>();
        var runLen = new int[5];
        var runDark = new bool[5];

        for (int y = 0; y < b.Height; y++)
        {
            int n = 0;
            int x = 0;
            while (x < b.Width)
            {
                bool dark = b.Dark(x, y);
                int start = x;
                while (x < b.Width && b.Dark(x, y) == dark) x++;
                int len = x - start;

                // 滑窗：保留最近 5 个游程
                if (n == 5)
                {
                    Array.Copy(runLen, 1, runLen, 0, 4);
                    Array.Copy(runDark, 1, runDark, 0, 4);
                    n = 4;
                }
                runLen[n] = len;
                runDark[n] = dark;
                n++;

                if (n == 5 && runDark[0] && FoundPatternCross(runLen))
                {
                    // 中心落在中间那一段（3 个模块宽）的中点
                    double centerX = x - runLen[4] - runLen[3] - runLen[2] / 2.0;
                    int total = runLen[0] + runLen[1] + runLen[2] + runLen[3] + runLen[4];

                    double? centerY = CrossCheckVertical(b, (int)centerX, y, total);
                    if (centerY is not null)
                    {
                        double? cx = CrossCheckHorizontal(b, (int)centerX, (int)centerY.Value, total);
                        if (cx is not null)
                        {
                            double module = total / 7.0;
                            Merge(candidates, cx.Value, centerY.Value, module);
                        }
                    }
                }
            }
        }

        if (candidates.Count < 3) { reason = $"只找到 {candidates.Count} 个定位图形（需要 3 个）"; return false; }

        return SelectTriple(candidates, out tl, out tr, out bl, out reason);
    }

    /// <summary>1:1:3:1:1 的比例校验（容差按模块边长的比例给，因此与缩放无关）。</summary>
    private static bool FoundPatternCross(int[] c)
    {
        int total = c[0] + c[1] + c[2] + c[3] + c[4];
        if (total < 7) return false;

        double module = total / 7.0;
        double maxVariance = module * 0.6;

        return Math.Abs(c[0] - module) <= maxVariance
            && Math.Abs(c[1] - module) <= maxVariance
            && Math.Abs(c[2] - 3 * module) <= 3 * maxVariance
            && Math.Abs(c[3] - module) <= maxVariance
            && Math.Abs(c[4] - module) <= maxVariance;
    }

    /// <summary>纵向交叉校验：从候选中心那一列上下各走一遍，看是否也能读出 1:1:3:1:1。</summary>
    private static double? CrossCheckVertical(Bitmap b, int centerX, int centerY, int originalTotal)
    {
        int maxCount = originalTotal;
        var c = new int[5];

        int y = centerY;
        while (y >= 0 && b.Dark(centerX, y)) { c[2]++; y--; }
        if (y < 0) return null;
        while (y >= 0 && !b.Dark(centerX, y) && c[1] <= maxCount) { c[1]++; y--; }
        if (y < 0 || c[1] > maxCount) return null;
        while (y >= 0 && b.Dark(centerX, y) && c[0] <= maxCount) { c[0]++; y--; }
        if (c[0] > maxCount) return null;

        y = centerY + 1;
        while (y < b.Height && b.Dark(centerX, y)) { c[2]++; y++; }
        if (y == b.Height) return null;
        while (y < b.Height && !b.Dark(centerX, y) && c[3] < maxCount) { c[3]++; y++; }
        if (y == b.Height || c[3] >= maxCount) return null;
        while (y < b.Height && b.Dark(centerX, y) && c[4] < maxCount) { c[4]++; y++; }
        if (c[4] >= maxCount) return null;

        int total = c[0] + c[1] + c[2] + c[3] + c[4];
        // 纵向总长与横向总长不该差太多（同一个图形，两个方向都是 7 个模块）
        if (5 * Math.Abs(total - originalTotal) >= 2 * originalTotal) return null;
        if (!FoundPatternCross(c)) return null;

        return y - c[4] - c[3] - c[2] / 2.0;
    }

    /// <summary>横向交叉校验：精度 refine（中心由纵向定，这里只确认横向也符合并给出更准的 X）。</summary>
    private static double? CrossCheckHorizontal(Bitmap b, int centerX, int centerY, int originalTotal)
    {
        int maxCount = originalTotal;
        var c = new int[5];

        int x = centerX;
        while (x >= 0 && b.Dark(x, centerY)) { c[2]++; x--; }
        if (x < 0) return null;
        while (x >= 0 && !b.Dark(x, centerY) && c[1] <= maxCount) { c[1]++; x--; }
        if (x < 0 || c[1] > maxCount) return null;
        while (x >= 0 && b.Dark(x, centerY) && c[0] <= maxCount) { c[0]++; x--; }
        if (c[0] > maxCount) return null;

        x = centerX + 1;
        while (x < b.Width && b.Dark(x, centerY)) { c[2]++; x++; }
        if (x == b.Width) return null;
        while (x < b.Width && !b.Dark(x, centerY) && c[3] < maxCount) { c[3]++; x++; }
        if (x == b.Width || c[3] >= maxCount) return null;
        while (x < b.Width && b.Dark(x, centerY) && c[4] < maxCount) { c[4]++; x++; }
        if (c[4] >= maxCount) return null;

        int total = c[0] + c[1] + c[2] + c[3] + c[4];
        if (5 * Math.Abs(total - originalTotal) >= originalTotal) return null;
        if (!FoundPatternCross(c)) return null;

        return x - c[4] - c[3] - c[2] / 2.0;
    }

    /// <summary>把一个新看到的中心并入候选表（与已有候选足够近就做加权平均，否则新增）。</summary>
    private static void Merge(List<Finder> list, double x, double y, double module)
    {
        for (int i = 0; i < list.Count; i++)
        {
            var p = list[i];
            // 用"数量差"与"位置差"双条件；只有位置近、且大小也接近才算同一个图形
            if (Math.Abs(x - p.X) <= p.Module && Math.Abs(y - p.Y) <= p.Module
                && Math.Abs(module - p.Module) <= 1.0 + p.Module * 0.4)
            {
                double w = p.Count;
                list[i] = new Finder(
                    (p.X * w + x) / (w + 1),
                    (p.Y * w + y) / (w + 1),
                    (p.Module * w + module) / (w + 1),
                    p.Count + 1);
                return;
            }
        }
        list.Add(new Finder(x, y, module, 1));
    }

    /// <summary>
    /// 从候选里挑出真正构成一个二维码的三个定位图形。
    ///
    /// 判据（都是"二维码的几何事实"，不是调参）：
    /// <list type="bullet">
    ///   <item>三个图形的模块边长应当接近；</item>
    ///   <item>它们的中心构成一个**等腰直角三角形** —— 直角顶点就是左上角，斜边是左上到右下那条对角线；</item>
    ///   <item>两条直角边长度接近（正方形），且都至少有 10 个模块长（否则不可能是二维码）。</item>
    /// </list>
    /// </summary>
    private static bool SelectTriple(List<Finder> all, out Finder tl, out Finder tr, out Finder bl, out string reason)
    {
        tl = tr = bl = default;
        reason = "候选点构不成二维码的三个角";

        // 出现次数多的更可信；只取前 12 个做组合，避免组合爆炸
        var list = new List<Finder>(all);
        list.Sort((a, b) => b.Count.CompareTo(a.Count));
        if (list.Count > 12) list.RemoveRange(12, list.Count - 12);

        double bestScore = double.MaxValue;
        bool found = false;
        Finder btl = default, btr = default, bbl = default;

        for (int i = 0; i < list.Count; i++)
        for (int j = i + 1; j < list.Count; j++)
        for (int k = j + 1; k < list.Count; k++)
        {
            var p = new[] { list[i], list[j], list[k] };

            double mMin = Math.Min(p[0].Module, Math.Min(p[1].Module, p[2].Module));
            double mMax = Math.Max(p[0].Module, Math.Max(p[1].Module, p[2].Module));
            if (mMin <= 0 || mMax / mMin > 1.6) continue;

            // 三条边，最长的是斜边，它对面的顶点是直角顶点（左上角）
            double d01 = Distance(p[0], p[1]);
            double d02 = Distance(p[0], p[2]);
            double d12 = Distance(p[1], p[2]);

            int cornerIdx;
            double hyp, legA, legB;
            if (d01 >= d02 && d01 >= d12) { cornerIdx = 2; hyp = d01; legA = d02; legB = d12; }
            else if (d02 >= d01 && d02 >= d12) { cornerIdx = 1; hyp = d02; legA = d01; legB = d12; }
            else { cornerIdx = 0; hyp = d12; legA = d01; legB = d02; }

            if (legA <= 0 || legB <= 0) continue;
            // ⚠️ 两条直角边"接近相等"这条判据在**透视**下不成立：透视会把正方形映射成一般四边形，
            //    两条边的长度比可以明显偏离 1。放宽到 1.8 倍 —— 仍然足以挡住"三点根本不成方形"的巧合
            //    （真正的兜底在采样之后的 LooksLikeQr：定位图形与时序图形必须真的对得上）。
            if (legA / legB > 1.8 || legB / legA > 1.8) continue;

            // 勾股：斜边² 应约等于两直角边² 之和（透视下同样只是"约等于"，容差放到 35%）
            double expect = legA * legA + legB * legB;
            double err = Math.Abs(hyp * hyp - expect) / expect;
            if (err > 0.35) continue;

            // 直角边至少 10 个模块（v1 的定位图形中心距 = 14 个模块）
            double module = (p[0].Module + p[1].Module + p[2].Module) / 3.0;
            if (Math.Min(legA, legB) / module < 10) continue;

            if (err < bestScore)
            {
                bestScore = err;
                var corner = p[cornerIdx];
                var a = p[(cornerIdx + 1) % 3];
                var b2 = p[(cornerIdx + 2) % 3];

                // 图像坐标 y 向下时，左上角的"右下方向"两个点满足叉积为正：
                // (TR-TL) × (BL-TL) > 0。为负说明拿到的 a/b 互换了。
                double cross = (a.X - corner.X) * (b2.Y - corner.Y) - (a.Y - corner.Y) * (b2.X - corner.X);
                if (cross < 0) { var t = a; a = b2; b2 = t; }

                btl = corner; btr = a; bbl = b2;
                found = true;
            }
        }

        if (!found) return false;

        tl = btl; tr = btr; bl = bbl;
        return true;
    }

    private static double Distance(Finder a, Finder b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    // ====================================================================
    // ③ 版本与仿射变换
    // ====================================================================

    /// <summary>
    /// 由三个定位图形的中心反推版本号。
    ///
    /// 依据：**两个定位图形中心之间的距离恒等于 (size - 7) 个模块**，而 size = 17 + 4×版本。
    /// 于是 size ≈ 7 + 距离/模块边长，四舍五入到最近的合法 size 即得版本。
    /// 两个方向（横、竖）分别算一遍再取平均，顺便还能发现"这不是一个正方形码"。
    /// </summary>
    private static bool EstimateVersion(Finder tl, Finder tr, Finder bl, out int version, out string reason)
    {
        version = 0;
        reason = "版本估计失败";

        double module = (tl.Module + tr.Module + bl.Module) / 3.0;
        if (module <= 0) return false;

        double dx = Distance(tl, tr) / module + 7;
        double dy = Distance(tl, bl) / module + 7;
        double size = (dx + dy) / 2.0;

        // ⚠️ "横竖两个方向的尺寸必须接近"这个判据**不能太严**。
        // 透视畸变（拍屏幕 / 拍打印件）下，横向与纵向的模块边长**本来就不同** —— 那正是透视的含义。
        // 实测：一张温和的透视图上 dx=34.1、dy=39.8，差 5.7 个模块；按"差 ≤ 4"判就直接放弃了整张图，
        // 报出来的是"横竖尺寸差太多"，而真正的原因（透视）连边都没沾到。
        // 放宽成"相对 + 绝对取大"，既能容纳透视，又能挡住"三点根本不成方形"的情况。
        double sizeTolerance = Math.Max(6.0, size * 0.25);
        if (Math.Abs(dx - dy) > sizeTolerance)
        {
            reason = $"横竖两个方向算出的尺寸差太多（{dx:0.#} vs {dy:0.#}，允许差 {sizeTolerance:0.#}）";
            return false;
        }

        int v = (int)Math.Round((size - 17) / 4.0);
        if (v < 1 || v > 40) { reason = $"尺寸 {size:0.#} 超出二维码范围"; return false; }

        // 用四舍五入后的版本反算模块边长，与实测值比对 —— 偏差过大说明这三点不是二维码。
        // 同样要留出透视的余量（两个方向分别比，各自允许 60%）。
        int realSize = v * 4 + 17;
        double mxFix = Distance(tl, tr) / (realSize - 7);
        double myFix = Distance(tl, bl) / (realSize - 7);
        if (mxFix <= 0 || myFix <= 0
            || Math.Abs(mxFix - module) > module * 0.6
            || Math.Abs(myFix - module) > module * 0.6)
        {
            reason = "三点距离与模块边长不自洽";
            return false;
        }

        version = v;
        return true;
    }

    /// <summary>
    /// 「模块坐标 → 像素坐标」的**仿射**映射（2×2 线性部分 + 平移）。
    ///
    /// 能表达的畸变：旋转、缩放、错切（以及三者的任意组合）。
    ///
    /// ★ 为什么只有仿射、没有单应（透视）★
    /// 本功能的两个入口是「截屏」与「导入图片」，它们拿到的都是**渲染出来的、轴对齐的**二维码；
    /// 透视畸变只出现在"用手机翻拍屏幕 / 纸张"的照片里 —— 那不是这两条入口的产物。
    /// 单应变换的代码我写过一版，但**没有任何用例能覆盖它**（把它关掉，43 张参考图的结果一模一样）。
    /// 在本工程里，"没被断言覆盖的代码"就是负债：它会让人误以为透视已经被支持，
    /// 而真遇到透视图时失败点又会落在"纠错失败"上，与真正的采样错误混在一起，更难排查。
    /// 所以删掉它，并把「不支持透视图」明确写进类注释的已知限制。
    /// 相关的边界证据：参考数据里的 <c>perspective_mild/strong</c> 两张透视图，
    /// 验证工程对它们只断言"**要么解对、要么如实失败**"（绝不给出错误内容）。
    /// </summary>
    private readonly struct Mapper
    {
        private readonly double _a, _b, _c, _d, _e, _f;

        public Mapper(double a, double b, double c, double d, double e, double f)
        {
            _a = a; _b = b; _c = c; _d = d; _e = e; _f = f;
        }

        /// <summary>列方向每 +1 个模块在像素上的位移（供采样点偏移用）。</summary>
        public (double X, double Y) ColumnStep => (_a, _d);

        /// <summary>行方向每 +1 个模块在像素上的位移（供采样点偏移用）。</summary>
        public (double X, double Y) RowStep => (_b, _e);

        public void Map(double mx, double my, out double px, out double py)
        {
            px = _a * mx + _b * my + _c;
            py = _d * mx + _e * my + _f;
        }
    }

    /// <summary>解出「模块坐标 → 像素」的仿射变换（三个定位图形中心，见 <see cref="Sample"/> 的说明）。</summary>
    private static Mapper AffineFromFinders(Finder tl, Finder tr, Finder bl, int size)
    {
        double d = size - 7;
        double ax = (tr.X - tl.X) / d, ay = (tr.Y - tl.Y) / d;
        double bx = (bl.X - tl.X) / d, by = (bl.Y - tl.Y) / d;
        // 模块坐标里定位图形中心恒为 (3.5, 3.5)
        return new Mapper(ax, bx, tl.X - 3.5 * (ax + bx), ay, by, tl.Y - 3.5 * (ay + by));
    }

    /// <summary>
    /// 用**已知的功能图形**把采样网格再精修一遍。
    ///
    /// ── 要解决的问题 ───────────────────────────────────────────────────────
    /// 三个定位图形中心是"点"测量，各自带约半个像素的误差；由此定出的变换在
    /// **尺度**上会有千分之几的偏差。偏差随距离线性放大：靠近右下角的模块会越走越偏，
    /// 最后越过模块边界、采到隔壁去。现象是"定位图形找到了、格式信息也读对了，但纠错失败"。
    ///
    /// ── 为什么可以用"功能图形"当标尺 ────────────────────────────────────────
    /// 三个定位图形（147 个模块）与时序图形（每行/列交替）的内容是**标准规定的、已知的**，
    /// 不依赖任何解码结果。于是可以拿它们当标尺：
    /// 在"尺度微调 + 偏移微调"这个很小的参数空间里搜一遍，取"与已知图形吻合得最好"的那组。
    ///
    /// ★ 为什么这是"客观判据"而不是"调参"★
    /// 目标函数是"命中了多少个已知模块"，有唯一的最大值，且 (1, 0, 0) 永远在搜索范围内 ——
    /// 对本来就没偏的图（绝大多数情况）搜索会原样返回它，不会把好结果改坏。
    /// </summary>
    private static Mapper RefineMapper(Bitmap b, Mapper map, int size)
    {
        var probes = new List<(int Row, int Col, bool Dark)>(256);

        foreach (var (r0, c0) in new[] { (0, 0), (0, size - 7), (size - 7, 0) })
        {
            for (int r = 0; r < 7; r++)
            {
                for (int c = 0; c < 7; c++)
                {
                    bool ring = r == 0 || r == 6 || c == 0 || c == 6;
                    bool core = r >= 2 && r <= 4 && c >= 2 && c <= 4;
                    probes.Add((r0 + r, c0 + c, ring || core));
                }
            }
        }
        for (int i = 8; i < size - 8; i++)
        {
            probes.Add((6, i, i % 2 == 0));
            probes.Add((i, 6, i % 2 == 0));
        }

        int Score(double sx, double sy, double dx, double dy)
        {
            int hit = 0;
            foreach (var (r, c, want) in probes)
            {
                // 在模块坐标里做"围绕定位图形中心 (3.5,3.5) 的缩放 + 整体平移"
                double mx = 3.5 + (c + 0.5 - 3.5) * sx + dx;
                double my = 3.5 + (r + 0.5 - 3.5) * sy + dy;
                map.Map(mx, my, out double px, out double py);
                if (b.Dark((int)Math.Floor(px), (int)Math.Floor(py)) == want) hit++;
            }
            return hit;
        }

        double bestSx = 1, bestSy = 1, bestDx = 0, bestDy = 0;
        int best = Score(1, 1, 0, 0);

        void Search(double[] scales, double[] offsets)
        {
            foreach (double sx in scales)
            foreach (double sy in scales)
            foreach (double dx in offsets)
            foreach (double dy in offsets)
            {
                int s = Score(sx, sy, dx, dy);
                if (s > best) { best = s; bestSx = sx; bestSy = sy; bestDx = dx; bestDy = dy; }
            }
        }

        // 粗搜 → 细搜（两轮足够：第一轮定位到千分之几，第二轮把偏移收到 0.02 个模块）
        Search(new[] { 0.985, 0.9925, 1.0, 1.0075, 1.015 }, new[] { -0.4, -0.2, 0.0, 0.2, 0.4 });
        Search(
            new[] { bestSx - 0.004, bestSx - 0.002, bestSx, bestSx + 0.002, bestSx + 0.004 },
            new[] { bestDy - 0.06, bestDy - 0.03, bestDy, bestDy + 0.03, bestDy + 0.06 });
        Search(
            new[] { bestSx - 0.001, bestSx, bestSx + 0.001 },
            new[] { bestDx - 0.02, bestDx, bestDx + 0.02 });

        if (bestSx == 1 && bestSy == 1 && bestDx == 0 && bestDy == 0) return map;

        // 把"模块坐标里围绕 (3.5,3.5) 的缩放 + 平移"折进原变换：
        //   p(mx,my) = O + ((mx-3.5)·bestSx + bestDx)·C + ((my-3.5)·bestSy + bestDy)·R
        //   O = 定位图形中心的像素位置，C/R = 列/行方向的每模块步长
        // 折进去之后仍是同一个仿射形态，后面所有代码不必区分两种口径。
        map.Map(3.5, 3.5, out double ox, out double oy);
        var (csx, csy) = map.ColumnStep;
        var (rsx, rsy) = map.RowStep;

        double ax = csx * bestSx, bx = rsx * bestSy;
        double ay = csy * bestSx, by = rsy * bestSy;
        double cx = ox - 3.5 * (ax + bx) + bestDx * csx + bestDy * rsx;
        double cy = oy - 3.5 * (ay + by) + bestDx * csy + bestDy * rsy;
        return new Mapper(ax, bx, cx, ay, by, cy);
    }

    /// <summary>
    /// 用 <paramref name="map"/> 把每个模块中心映射到像素后采样（五点多票，见循环里的说明）。
    /// </summary>
    private static bool[,] Sample(Bitmap b, Mapper map, int size)
    {
        var grid = new bool[size, size];
        var (ax, ay) = map.ColumnStep;
        var (bx, by) = map.RowStep;
        // ⚠️ 取像素一律用 Floor（取"该点所在的那个像素"），**不能用 Math.Round**：
        //   模块中心的坐标经常正好落在像素边界上（1 像素/模块时中心恒为 x.5），
        //   而 .NET 的 Math.Round 默认是"银行家舍入"（.5 进位到偶数），于是相邻模块的
        //   舍入方向交替相反、偏差 ±0.5 像素。3 像素/模块时无害；
        //   **1 像素/模块时会直接采到隔壁模块** —— 症状是"定位图形都找到了，采样出来的矩阵不像码"。
        //  （本轮实测：--qr-cases 里"1 像素/模块"那张图就是这么挂的。）
        // ⚠️ 传进 Map 的必须是**绝对模块坐标**（模块 col 的中心 = col + 0.5）。
        //   AffineFromFinders 里已经按"定位图形中心在 3.5"扣过一次，这里再减 3.5 就会扣两遍，
        //   整张网格会平移 3.5 个模块 —— 现象是"定位图形明明找到了，采样结果却完全不像码"。
        for (int row = 0; row < size; row++)
        {
            double my = row + 0.5;
            for (int col = 0; col < size; col++)
            {
                double mx = col + 0.5;
                map.Map(mx, my, out double px, out double py);

                // ★ 五点多票，而不是只取中心那一个像素 ★
                // 模块只有一两个像素宽时（缩略图、被压过的截图），中心的那个像素很容易落在
                // 抗锯齿 / 缩放振铃的过渡带上，取错一次就是错一个模块 —— 而错误模块数一旦
                // 超过纠错能力，表现出来就是"纠错失败"，看不出是采样的问题。
                // 在中心**四周各取一点点**（0.25 个模块，模块宽时这四点仍落在同一模块内，
                // 所以对干净大图毫无影响），5 点取多数，等于一个极便宜的噪声滤波器。
                int votes = 0;
                if (b.Dark((int)Math.Floor(px), (int)Math.Floor(py))) votes++;
                if (b.Dark((int)Math.Floor(px + 0.25 * ax), (int)Math.Floor(py + 0.25 * ay))) votes++;
                if (b.Dark((int)Math.Floor(px - 0.25 * ax), (int)Math.Floor(py - 0.25 * ay))) votes++;
                if (b.Dark((int)Math.Floor(px + 0.25 * bx), (int)Math.Floor(py + 0.25 * by))) votes++;
                if (b.Dark((int)Math.Floor(px - 0.25 * bx), (int)Math.Floor(py - 0.25 * by))) votes++;

                grid[row, col] = votes >= 3;
            }
        }

        return grid;
    }

    /// <summary>
    /// 粗判"采样的结果像不像一个二维码"：定位图形必须真的是定位图形，深色比例必须落在合理区间。
    ///
    /// ★ 为什么要在这一步就拦 ★
    /// 采样位置错了，拿到的会是一堆看似随机的位。这种矩阵后面每一步都会失败，
    /// 但失败的**报错点**会落在"格式信息校验不过"或者"纠错失败"上，与"图里根本没有码"混在一起。
    /// 在这里用最便宜的两个判据（定位图形形状 + 深色占比）先拦一道，
    /// 就能让"这个二值化方案不行，换下一个"尽早发生。
    /// </summary>
    private static bool LooksLikeQr(bool[,] g, int version)
    {
        int size = version * 4 + 17;

        // 三个角上的 7×7 定位图形必须是"外框深、中环浅、中心深"。
        // ⚠️ 允许少量不匹配：采样在极端尺度下（1 像素/模块）难免有几个模块取错，
        //    而这些错误本来就该由后面的 RS 纠错去修。设成"必须一个不错"的后果，
        //    是把"采样基本正确但需要纠错"误判成"这里没有二维码"，直接放弃了整条路。
        foreach (var (r0, c0) in new[] { (0, 0), (0, size - 7), (size - 7, 0) })
        {
            int match = 0;
            for (int r = 0; r < 7; r++)
            {
                for (int c = 0; c < 7; c++)
                {
                    bool ring = r == 0 || r == 6 || c == 0 || c == 6;
                    bool core = r >= 2 && r <= 4 && c >= 2 && c <= 4;
                    if (g[r0 + r, c0 + c] == (ring || core)) match++;
                }
            }
            if (match < 42) return false;   // 49 格中至少对上 42 格（≈86%）
        }

        // 第 6 行/第 6 列的时序图形应当严格交替；同样容忍少量错
        int timingMatch = 0, timingTotal = 0;
        for (int i = 8; i < size - 8; i++)
        {
            if (g[6, i] == (i % 2 == 0)) timingMatch++;
            timingTotal++;
            if (g[i, 6] == (i % 2 == 0)) timingMatch++;
            timingTotal++;
        }
        if (timingTotal > 0 && timingMatch * 10 < timingTotal * 8) return false;   // 至少 80%

        // 深色占比：真实二维码大致在 35%~65%（含功能图形）；落在这个区间外基本可以判定采错了
        int dark = 0;
        for (int r = 0; r < size; r++)
            for (int c = 0; c < size; c++)
                if (g[r, c]) dark++;
        double ratio = (double)dark / (size * size);
        return ratio >= 0.25 && ratio <= 0.75;
    }

    // ====================================================================
    // ⑤～⑨ 从位矩阵到文本
    // ====================================================================

    /// <summary>把模块位矩阵解成文本。<paramref name="reason"/> 在失败时给一句可读原因。</summary>
    private static string? DecodeGrid(bool[,] g, out string reason)
    {
        reason = "";
        int size = g.GetLength(0);
        if (size != g.GetLength(1)) { reason = "位矩阵不是正方形"; return null; }
        if (size < 21 || size > 177 || (size - 17) % 4 != 0) { reason = "位矩阵尺寸不是合法的二维码尺寸"; return null; }

        int version = (size - 17) / 4;

        // 版本信息（v7+）：两处各 18 位，任一能通过 BCH 精确匹配即可（它与上一步算出的版本必须一致）
        if (version >= 7)
        {
            bool ok = false;
            foreach (bool secondary in new[] { false, true })
            {
                int bits = ReadVersionInfo(g, size, secondary);
                if (QrTables.TryDecodeVersionInfo(bits, out int v2) && v2 == version) { ok = true; break; }
            }
            if (!ok) { reason = "版本信息校验不通过"; return null; }
        }

        // 格式信息：两处各 15 位；各自纠错后作为候选，按汉明距离从小到大依次尝试
        var candidates = new List<(int Ec, int Mask, int Dist)>();
        foreach (bool secondary in new[] { false, true })
        {
            int bits = ReadFormatInfo(g, size, secondary);
            if (QrTables.TryDecodeFormat(bits, out int ec, out int mask, out int dist))
            {
                if (!candidates.Exists(c => c.Ec == ec && c.Mask == mask)) candidates.Add((ec, mask, dist));
            }
        }
        if (candidates.Count == 0) { reason = "格式信息校验不通过（两处都读不出合法的纠错级别与掩码）"; return null; }
        candidates.Sort((a, b) => a.Dist.CompareTo(b.Dist));

        string? lastReason = "解码失败";
        foreach (var cand in candidates)
        {
            string? text = TryExtract(g, size, version, cand.Ec, cand.Mask, out string why);
            if (text is not null) return text;
            lastReason = why;
        }

        reason = lastReason;
        return null;
    }

    /// <summary>
    /// 读一处格式信息，返回 15 位整数。位序与标准一致：**第 i 位**放在第 i 个槽位
    /// （<see cref="QrTables.FormatInfo"/> 生成的就是这个序，两边必须同源）。
    /// </summary>
    private static int ReadFormatInfo(bool[,] g, int size, bool secondary)
    {
        int bits = 0;
        for (int i = 0; i < 15; i++)
        {
            bool bit;
            if (!secondary)
            {
                // 第一处：第 8 列（0..5，跳第 6 行，7、8）+ 第 8 行左侧
                int row = i < 6 ? i : (i < 8 ? i + 1 : size - 15 + i);
                bit = g[row, 8];
            }
            else
            {
                // 第二处：第 8 行右侧 + 第 8 列下方
                int col = i < 8 ? size - 1 - i : (i < 9 ? 15 - i : 14 - i);
                bit = g[8, col];
            }
            if (bit) bits |= 1 << i;
        }
        return bits;
    }

    /// <summary>读一处版本信息（v7+），返回 18 位整数。</summary>
    private static int ReadVersionInfo(bool[,] g, int size, bool secondary)
    {
        int bits = 0;
        for (int i = 0; i < 18; i++)
        {
            bool bit = secondary
                ? g[i % 3 + size - 11, i / 3]          // 左下
                : g[i / 3, i % 3 + size - 11];         // 右上
            if (bit) bits |= 1 << i;
        }
        return bits;
    }

    /// <summary>
    /// 按锯齿序读出全部码字，并按掩码逐位翻转。
    ///
    /// ⚠️ **只取「总码字数 × 8」位**：模块总数比它多出来的那几个叫「剩余位」
    /// （见 <see cref="QrTables.RemainderBits"/>），它们在锯齿序里紧随码字之后、固定为 0。
    /// 若把它们也当数据读进来，后面每个字节都会错位一格，报出来的是「码字数不符」——
    /// 现象与"功能图形占位表少标了一格"完全一样，很难分辨。
    /// </summary>
    private static byte[] ReadCodewords(bool[,] g, int size, int version, int mask, int totalCodewords)
    {
        var func = QrTables.FunctionMask(version);
        var bytes = new byte[totalCodewords];
        int byteIndex = 0, bitIndex = 7;
        int row = size - 1, inc = -1;
        bool full = false;

        for (int c = size - 1; c > 0 && !full; c -= 2)
        {
            int left = c <= 6 ? c - 1 : c;
            while (true)
            {
                for (int k = 0; k < 2; k++)
                {
                    int col = left - k;
                    if (!func[row, col])
                    {
                        bool dark = g[row, col];
                        if (QrTables.MaskBit(mask, row, col)) dark = !dark;
                        if (dark) bytes[byteIndex] |= (byte)(1 << bitIndex);
                        if (--bitIndex < 0)
                        {
                            bitIndex = 7;
                            if (++byteIndex >= totalCodewords) { full = true; break; }
                        }
                    }
                }
                if (full) break;

                row += inc;
                if (row < 0 || row >= size) { row -= inc; inc = -inc; break; }
            }
        }

        return bytes;
    }

    /// <summary>
    /// 把"按锯齿序读出来的一串码字"按分块表拆成每块的数据码字与纠错码字（解交织）。
    ///
    /// 交织规则：**先按列取数据**（第 0 个码字取自第 0 块、第 1 个取自第 1 块……轮完一轮再取下一列），
    /// **再按列取纠错**。长块比短块多一个码字，所以轮到最后几列时短块已经取完，只剩长块。
    ///
    /// ★ 为什么单独抽出来 ★
    /// 解交织错一位，后面每个字节都是错的，纠错必然失败 —— 而现象与"采样错了"一模一样。
    /// 抽出来之后，验证工程可以直接拿**参考实现给的真值码字**逐字节比：
    /// 这一步对不对，一眼就能确定，不用再去猜。
    /// </summary>
    internal static bool SplitRaw(byte[] raw, int version, int ecIndex,
        out byte[][] dataBlocks, out byte[][] ecBlocks, out string reason)
    {
        dataBlocks = Array.Empty<byte[]>();
        ecBlocks = Array.Empty<byte[]>();
        reason = "";

        var cell = QrEccTable.Get(version, ecIndex);
        if (cell is null) { reason = $"版本 {version} / 纠错级别 {QrTables.EcName(ecIndex)} 不在支持范围内"; return false; }

        var (ecCodewords, count1, dataWords1, count2, dataWords2) = cell.Value;
        int totalBlocks = count1 + count2;
        int totalData = count1 * dataWords1 + count2 * dataWords2;
        int totalCodewords = totalData + totalBlocks * ecCodewords;
        if (raw.Length != totalCodewords)
        {
            reason = $"码字数（{raw.Length}）与版本/级别应有的数量（{totalCodewords}）不符";
            return false;
        }

        var data = new byte[totalBlocks][];
        var ecc = new byte[totalBlocks][];
        for (int b = 0; b < totalBlocks; b++)
        {
            data[b] = new byte[b < count1 ? dataWords1 : dataWords2];
            ecc[b] = new byte[ecCodewords];
        }

        int at = 0;
        int maxData = Math.Max(dataWords1, dataWords2);
        for (int k = 0; k < maxData; k++)
            for (int b = 0; b < totalBlocks; b++)
                if (k < data[b].Length) data[b][k] = raw[at++];

        for (int k = 0; k < ecCodewords; k++)
            for (int b = 0; b < totalBlocks; b++)
                ecc[b][k] = raw[at++];

        if (at != totalCodewords) { reason = "解交织时码字数不匹配"; return false; }

        dataBlocks = data;
        ecBlocks = ecc;
        return true;
    }

    /// <summary>「格式信息 + 码字 → 文本」的完整一趟；失败给出可读原因。</summary>
    private static string? TryExtract(bool[,] g, int size, int version, int ecIndex, int mask, out string reason)
    {
        reason = "";
        var cell = QrEccTable.Get(version, ecIndex);
        if (cell is null) { reason = $"版本 {version} / 纠错级别 {QrTables.EcName(ecIndex)} 不在支持范围内"; return null; }

        var (ecCodewords, count1, dataWords1, count2, dataWords2) = cell.Value;
        int totalBlocks = count1 + count2;
        int totalData = count1 * dataWords1 + count2 * dataWords2;
        int totalCodewords = totalData + totalBlocks * ecCodewords;

        var raw = ReadCodewords(g, size, version, mask, totalCodewords);

        // ⑦ 解交织
        if (!SplitRaw(raw, version, ecIndex, out var data, out var ecc, out reason)) return null;

        // ⑧ 每块各自纠错
        var flat = new byte[totalData];
        int write = 0;
        for (int b = 0; b < totalBlocks; b++)
        {
            if (!ReedSolomon.Correct(data[b], ecc[b]))
            {
                reason = $"第 {b + 1} 块的纠错失败（该块错得太多，超出纠错能力）";
                return null;
            }
            Array.Copy(data[b], 0, flat, write, data[b].Length);
            write += data[b].Length;
        }

        // ⑨ 数据解码
        return ParseData(flat, version, out reason);
    }

    // ====================================================================
    // ⑨ 数据段解码
    // ====================================================================

    private const string Alphanumeric = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ $%*+-./:";

    private static string? ParseData(byte[] data, int version, out string reason)
    {
        reason = "";
        int totalBits = data.Length * 8;
        int pos = 0;

        var sb = new StringBuilder();
        int eci = -1;

        bool Need(int bits) => pos + bits <= totalBits;

        int ReadBits(int bits)
        {
            int v = 0;
            for (int i = 0; i < bits; i++)
            {
                int byteAt = pos >> 3;
                int bitAt = 7 - (pos & 7);
                v = (v << 1) | ((data[byteAt] >> bitAt) & 1);
                pos++;
            }
            return v;
        }

        while (true)
        {
            if (!Need(4)) break;
            int mode = ReadBits(4);

            if (mode == 0b0000) break;                                   // 终止符

            if (mode == 0b0111)                                          // ECI
            {
                int first = Need(8) ? ReadBits(8) : 0;
                if ((first & 0x80) == 0) eci = first;
                else if ((first & 0xC0) == 0x80) eci = ((first & 0x3F) << 8) | (Need(8) ? ReadBits(8) : 0);
                else eci = ((first & 0x1F) << 16) | (Need(16) ? ReadBits(16) : 0);
                continue;
            }

            if (mode == 0b0011)                                          // 结构链接：跳过 16 位
            {
                if (!Need(16)) break;
                ReadBits(16);
                continue;
            }

            if (mode == 0b0101) continue;                                // FNC1 第一位置
            if (mode == 0b1001) { if (Need(8)) ReadBits(8); continue; }   // FNC1 第二位置

            if (mode == 0b0001)                                          // 数字
            {
                int countBits = version <= 9 ? 10 : version <= 26 ? 12 : 14;
                if (!Need(countBits)) { reason = "数字段长度域被截断"; return null; }
                int count = ReadBits(countBits);
                while (count >= 3)
                {
                    if (!Need(10)) { reason = "数字段内容被截断"; return null; }
                    int v = ReadBits(10);
                    if (v > 999) { reason = "数字段出现非法三元组"; return null; }
                    sb.Append((char)('0' + v / 100)).Append((char)('0' + v / 10 % 10)).Append((char)('0' + v % 10));
                    count -= 3;
                }
                if (count == 2)
                {
                    if (!Need(7)) { reason = "数字段内容被截断"; return null; }
                    int v = ReadBits(7);
                    if (v > 99) { reason = "数字段出现非法二元组"; return null; }
                    sb.Append((char)('0' + v / 10)).Append((char)('0' + v % 10));
                }
                else if (count == 1)
                {
                    if (!Need(4)) { reason = "数字段内容被截断"; return null; }
                    int v = ReadBits(4);
                    if (v > 9) { reason = "数字段出现非法单字符"; return null; }
                    sb.Append((char)('0' + v));
                }
                continue;
            }

            if (mode == 0b0010)                                          // 字母数字
            {
                int countBits = version <= 9 ? 9 : version <= 26 ? 11 : 13;
                if (!Need(countBits)) { reason = "字母数字段长度域被截断"; return null; }
                int count = ReadBits(countBits);
                while (count >= 2)
                {
                    if (!Need(11)) { reason = "字母数字段内容被截断"; return null; }
                    int v = ReadBits(11);
                    if (v >= 45 * 45) { reason = "字母数字段出现非法二元组"; return null; }
                    sb.Append(Alphanumeric[v / 45]).Append(Alphanumeric[v % 45]);
                    count -= 2;
                }
                if (count == 1)
                {
                    if (!Need(6)) { reason = "字母数字段内容被截断"; return null; }
                    int v = ReadBits(6);
                    if (v >= 45) { reason = "字母数字段出现非法字符"; return null; }
                    sb.Append(Alphanumeric[v]);
                }
                continue;
            }

            if (mode == 0b0100)                                          // 字节
            {
                int countBits = version <= 9 ? 8 : 16;
                if (!Need(countBits)) { reason = "字节段长度域被截断"; return null; }
                int count = ReadBits(countBits);
                if (!Need(count * 8)) { reason = "字节段内容被截断"; return null; }
                var bytes = new byte[count];
                for (int i = 0; i < count; i++) bytes[i] = (byte)ReadBits(8);
                sb.Append(DecodeBytes(bytes, eci));
                continue;
            }

            if (mode == 0b1000)
            {
                reason = "这段二维码用的是日文汉字模式，本插件暂不支持";
                return null;
            }

            reason = $"遇到不认识的模式指示符 0b{Convert.ToString(mode, 2).PadLeft(4, '0')}";
            return null;
        }

        string text = sb.ToString();
        if (text.Length == 0) { reason = "二维码里没有任何文本内容"; return null; }
        return text;
    }

    /// <summary>
    /// 把字节段转成字符串。
    ///
    /// ★ 为什么先试 UTF-8 再退 ISO-8859-1 ★
    /// 标准规定"没有 ECI 时字节段是 ISO-8859-1"，但现实里绝大多数平台（GitHub、Google、各家
    /// 验证器）写进去的就是 UTF-8。若严格按标准用 Latin-1 解，中文别名会变成一串乱码 ——
    /// 而乱码**不会报错**，只会被当成别名存进密钥库，属于"看着成功、结果是坏的"。
    /// 所以：有 ECI 就按 ECI；没有就**先用严格 UTF-8 试**（非法序列会抛异常），
    /// 失败才退回 Latin-1（纯 ASCII 的 otpauth 链接在两种解释下结果完全相同，不受影响）。
    /// </summary>
    private static string DecodeBytes(byte[] bytes, int eci)
    {
        if (eci == 3) return Encoding.Latin1.GetString(bytes);          // ISO-8859-1
        if (eci > 0 && eci != 26) return Encoding.UTF8.GetString(bytes); // 其它编码一律按 UTF-8 尽力

        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(bytes);
        }
        catch
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }
}
