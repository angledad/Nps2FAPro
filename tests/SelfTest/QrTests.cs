using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Nps2FA.SelfTest;

/// <summary>
/// 「扫码添加」这条路（用户 2026-09-29 要求：为插件加入二维码识别，支持**截屏**与**导入二维码图片**两种方式）。
///
/// ── 这条链路的形状 ──────────────────────────────────────────────────────
/// <code>
///   配置面板的两个按钮
///     ├─ 截屏扫码 ──→ IPanelHost.ScanQrFromScreen ──→ ConfigWindow（先藏窗口）
///     │                                                   → QrScan.FromScreen → ScreenGrab（GDI BitBlt）
///     └─ 导入二维码图片 → FileDialogRequested(用途 "qr") → IPanelHost.ScanQrFromImage
///                                                          → QrScan.FromImageFile → QrImage.FromFile（SkiaSharp）
///   两条路合成同一张灰度图
///        ↓ QrDecode：二值化 → 定位图形 → 版本 → 仿射/单应 → 采样 → 格式信息 → 码字 → 解交织 → RS 纠错 → 数据段
///        ↓ QrScanOutcome（原文 + 一句话结论）
///   面板：otpauth 链接 → 复用「从剪贴板解析链接」那条既有链路；裸 Base32 → 填进密钥框；其它 → 如实说明不可用
/// </code>
///
/// ── 本组最重要的证据 ────────────────────────────────────────────────────
/// 解码器是**自写的**（不引第三方库，见 QrDecode 的类注释）。自写算法的最大风险是
/// "自己编码 → 自己解码，一个错误两边抵消，测试全绿而真机扫不出来"。
/// 所以本组的判别力**不来自自洽**，而来自一份与本实现毫无共享代码的外部参考：
/// Python 的 <c>qrcode</c> 库。由它产出四类真值（生成脚本见 <c>data/qr/generate.py</c>）：
/// <list type="number">
///   <item><b>标准表</b>（160 行分块结构 / 40 行对齐坐标 / 32 条格式信息 / 34 条版本信息）——
///         逐元素比对，排除"照抄标准抄错一个数字"；</item>
///   <item><b>41 张图片</b>（覆盖 v1..v10、v15、v20、v25、v40、四种纠错级别、数字/字母数字/UTF-8/otpauth 载荷、
///         1~8 像素每模块、旋转 90/180/270、反色、JPEG 压缩、缩小、紧贴边界、仿真截屏、8 种掩码）——
///         每张都要解出**完全相同的原文**；</item>
///   <item><b>38 份真值模块矩阵</b>—— 把"采样"这一步单独钉住（解码错了究竟是采样错还是纠错错，一眼分开）；</item>
///   <item><b>真值码字</b>（每块的数据/纠错码字 + 交织流）—— 把"解交织"与"RS 纠错"分别钉住。</item>
/// </list>
/// 另外还有一条**不依赖图片**的一致性断言：功能图形占位表 + 剩余位必须与
/// "总码字数 × 8"严格吻合（覆盖全部 40 个版本）。本轮就是靠它发现了漏掉"剩余位"这个缺陷。
/// </summary>
internal static class QrTests
{
    /// <summary>参考数据目录（随验证工程一起复制到输出目录）。</summary>
    private static string DataDir => Path.Combine(AppContext.BaseDirectory, "data", "qr");

    /// <summary>
    /// 采样结果**允许**与真值矩阵不同的格数。正常都是 0（逐位一致）；
    /// 只有 <c>shrink</c> 那一张（3 像素/模块的图被 Lanczos 缩到 1.71 像素/模块，带振铃）
    /// 允许 1~2 格误差 —— 那点误差本来就该由 RS 纠错兜住，也是这张图存在的意义。
    /// </summary>
    private static int GridTolerance(string id) => id == "shrink" ? 2 : 0;

    public static void Run(TestRunner t)
    {
        t.Group("扫码添加：二维码解码（自写实现，对照外部参考实现逐层验证）");

        if (!Directory.Exists(DataDir))
        {
            t.True(false, $"参考数据目录存在（期望 {DataDir}）—— 它由 SelfTest.csproj 的 Content 复制过来");
            return;
        }

        // ────────────────────────────────────────────────────────────────
        // ① 标准表：与独立实现逐元素比对
        // ────────────────────────────────────────────────────────────────
        CheckEccBlocks(t);
        CheckAlignment(t);
        CheckFormatInfo(t);
        CheckVersionInfo(t);

        // ────────────────────────────────────────────────────────────────
        // ② 功能图形占位表 + 剩余位：不依赖图片的强一致断言（覆盖全部 40 版本）
        // ────────────────────────────────────────────────────────────────
        CheckFunctionMaskAndRemainder(t);

        // ────────────────────────────────────────────────────────────────
        // ③ 真值码字：解交织与 RS 纠错分别钉住
        // ────────────────────────────────────────────────────────────────
        CheckCodewords(t);

        // ────────────────────────────────────────────────────────────────
        // ④ 端到端：41 张参考图片逐张解出完全相同的原文
        //    并顺带量化"采样"这一步的精度（与真值矩阵比对）
        // ────────────────────────────────────────────────────────────────
        CheckReferenceImages(t);

        // ────────────────────────────────────────────────────────────────
        // ⑤ 读图片 / 抓屏幕 / 失败路径 / 文案安全
        // ────────────────────────────────────────────────────────────────
        CheckImageSources(t);

        // ────────────────────────────────────────────────────────────────
        // ⑥ 面板接线：两个按钮的几何、命中、点击路由与三种落点
        // ────────────────────────────────────────────────────────────────
        CheckPanelWiring(t);
    }

    // ====================================================================
    // ① 标准表
    // ====================================================================

    private static void CheckEccBlocks(TestRunner t)
    {
        string[] lines = ReadDataLines("rsblocks.txt");
        t.True(lines.Length == 160, $"分块表参考数据有 160 行（40 版本 × 4 级别），实际 {lines.Length}");

        int compared = 0, wrong = 0;
        string firstWrong = "";
        foreach (string line in lines)
        {
            var f = line.Split('\t');
            if (f.Length < 3 || !int.TryParse(f[0], out int version)) continue;
            int ecIndex = f[1] switch { "L" => QrTables.EcL, "M" => QrTables.EcM, "Q" => QrTables.EcQ, "H" => QrTables.EcH, _ => -1 };

            var cell = QrEccTable.Get(version, ecIndex);
            if (cell is null) { wrong++; firstWrong = $"v{version}{f[1]}：表里没有这一格"; continue; }
            var (ecw, c1, d1, c2, d2) = cell.Value;

            // 参考那侧：`count,total,data;count,total,data`（total - data 就是纠错码字数）
            int refEc = -1, refC1 = 0, refD1 = 0, refC2 = 0, refD2 = 0;
            foreach (string part in f[2].Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var n = part.Split(',');
                int cnt = int.Parse(n[0]), total = int.Parse(n[1]), data = int.Parse(n[2]);
                if (refEc < 0) { refEc = total - data; refC1 = cnt; refD1 = data; }
                else { refC2 = cnt; refD2 = data; }
            }

            compared++;
            bool ok = ecw == refEc && c1 == refC1 && d1 == refD1 && c2 == refC2 && d2 == refD2;
            if (!ok)
            {
                wrong++;
                if (firstWrong.Length == 0)
                {
                    firstWrong = $"v{version}{f[1]}：本实现 ({ecw},{c1},{d1},{c2},{d2}) 对参考 ({refEc},{refC1},{refD1},{refC2},{refD2})";
                }
            }
        }

        t.Eq(compared, 160, "160 格全部与参考数据比对过（缺一行就意味着某个版本/级别没被验证）");
        t.True(wrong == 0,
            "★ Reed-Solomon 分块表与独立实现逐元素一致 ★"
            + "（抄错一个数字的症状是「某个版本解不出来」，与「算法写错」完全一样，所以这条必须是最严的）"
            + (wrong == 0 ? "" : $"　第一处不符：{firstWrong}"));
    }

    private static void CheckAlignment(TestRunner t)
    {
        string[] lines = ReadDataLines("alignment.txt");
        t.True(lines.Length == 40, $"对齐坐标参考数据有 40 行，实际 {lines.Length}");

        int wrong = 0;
        string detail = "";
        foreach (string line in lines)
        {
            var f = line.Split('\t');
            if (f.Length < 2 || !int.TryParse(f[0], out int version)) continue;
            var expected = f[1].Length == 0
                ? Array.Empty<int>()
                : Array.ConvertAll(f[1].Split(','), int.Parse);
            var actual = QrTables.AlignmentPositions(version);
            if (expected.Length != actual.Length || !expected.SequenceEqual(actual))
            {
                wrong++;
                if (detail.Length == 0)
                    detail = $"v{version}：本实现 [{string.Join(",", actual)}] 对参考 [{string.Join(",", expected)}]";
            }
        }

        t.True(wrong == 0,
            "★ 对齐图形坐标（按公式算出）与独立实现的 40 行表逐版本一致 ★" + (wrong == 0 ? "" : $"　{detail}"));
        t.Eq(QrTables.AlignmentPositions(1).Length, 0, "v1 没有对齐图形（公式必须特判它，否则会算出一堆不存在的图形）");
    }

    private static void CheckFormatInfo(TestRunner t)
    {
        string[] lines = ReadDataLines("formatinfo.txt");
        t.True(lines.Length == 32, $"格式信息参考数据有 32 条，实际 {lines.Length}");

        // 位串（高位在前，长度 15）→ 整数
        int BitStringToInt(string bits)
        {
            int v = 0;
            foreach (char c in bits) v = (v << 1) | (c == '1' ? 1 : 0);
            return v;
        }

        int wrong = 0;
        string detail = "";
        foreach (string line in lines)
        {
            var f = line.Split('\t');
            if (f.Length < 3 || !int.TryParse(f[1], out int mask)) continue;
            int ecIndex = f[0] switch { "L" => QrTables.EcL, "M" => QrTables.EcM, "Q" => QrTables.EcQ, "H" => QrTables.EcH, _ => -1 };
            int expected = BitStringToInt(f[2]);
            int actual = QrTables.FormatInfo((QrTables.FormatBitsOfEcIndex(ecIndex) << 3) | mask);
            if (actual != expected)
            {
                wrong++;
                if (detail.Length == 0) detail = $"{f[0]}/{mask}：本实现 {Convert.ToString(actual, 2).PadLeft(15, '0')} 对参考 {f[2]}";
            }
        }
        t.True(wrong == 0, "★ 32 条格式信息的 BCH(15,5) 编码与独立实现逐条一致 ★" + (wrong == 0 ? "" : $"　{detail}"));

        t.Eq(QrTables.AllFormats.Count, 32, "去纠错用的合法格式信息表恰好 32 条（4 级别 × 8 掩码）");

        // 去纠错：① 不翻转时精确命中；② 翻 3 位仍能纠回；③ 翻 4 位必须被拒（BCH(15,5) 的纠错上限就是 3）
        int probe = QrTables.FormatInfo((QrTables.FormatBitsOfEcIndex(QrTables.EcQ) << 3) | 5);
        t.True(QrTables.TryDecodeFormat(probe, out int ec1, out int m1, out int d1) && ec1 == QrTables.EcQ && m1 == 5 && d1 == 0,
            "无错时格式信息精确命中（级别 + 掩码都对）");

        int three = probe ^ ((1 << 0) | (1 << 5) | (1 << 10));   // 恰好 3 位（BCH(15,5) 的纠错上限）
        t.True(QrTables.TryDecodeFormat(three, out int ec2, out int m2, out _) && ec2 == QrTables.EcQ && m2 == 5,
            "★ 翻 3 位仍能纠回 ★ —— 这正是格式信息带 BCH 的意义（采样偶发读错不该让整张码报废）");

        // ★ 码的最小距离 ★ 32 条合法格式信息两两至少差 7 位（BCH(15,5) 的性质）。
        // 这一条同时解释了为什么"翻 3 位一定能唯一纠回"，也说明**不能**断言"翻 4 位一定被拒" ——
        // 翻 4 位有可能正好落进另一条合法码字的 3 位邻域（那是编码容量本身的边界，不是缺陷）。
        int minDistance = 15;
        var formats = QrTables.AllFormats;
        for (int i = 0; i < formats.Count; i++)
        {
            for (int j = i + 1; j < formats.Count; j++)
            {
                int d = QrTables.PopCount(formats[i].Bits ^ formats[j].Bits);
                if (d < minDistance) minDistance = d;
            }
        }
        t.True(minDistance >= 7,
            $"★ 32 条合法格式信息两两至少差 {minDistance} 位（BCH(15,5) 的最小距离）★ —— "
            + "它才是「翻 3 位仍能唯一纠回」的依据");

        // 离所有合法值都很远的串必须被拒 —— 少了「距离 ≤ 3 才算命中」这道闸，
        // 随便一个 15 位串都会匹配到某个合法组合，级别/掩码被猜错，后面拿到的是一堆
        // 看着合法、实则错位的码字，最终只表现为"纠错失败"，真正的原因早被掩盖了。
        t.False(QrTables.TryDecodeFormat(0, out _, out _, out int dFar),
            $"全 0 的 15 位串会被拒绝（它到最近合法格式信息的距离是 {dFar}，> 3）");
    }

    private static void CheckVersionInfo(TestRunner t)
    {
        string[] lines = ReadDataLines("versioninfo.txt");
        t.True(lines.Length == 34, $"版本信息参考数据有 34 条（v7..v40），实际 {lines.Length}");

        int wrong = 0;
        string detail = "";
        foreach (string line in lines)
        {
            var f = line.Split('\t');
            if (f.Length < 2 || !int.TryParse(f[0], out int version)) continue;
            int expected = 0;
            foreach (char c in f[1]) expected = (expected << 1) | (c == '1' ? 1 : 0);

            int actual = QrTables.VersionInfo(version);
            if (actual != expected)
            {
                wrong++;
                if (detail.Length == 0) detail = $"v{version}：本实现 {Convert.ToString(actual, 2).PadLeft(18, '0')} 对参考 {f[1]}";
            }
            if (!QrTables.TryDecodeVersionInfo(expected, out int back) || back != version)
            {
                wrong++;
                if (detail.Length == 0) detail = $"v{version}：独立实现给出的位串本实现认不出来";
            }
        }
        t.True(wrong == 0,
            "★ 34 条版本信息的 BCH(18,6) 编码与反查都与独立实现一致 ★" + (wrong == 0 ? "" : $"　{detail}"));
        t.False(QrTables.TryDecodeVersionInfo(0x12345, out _),
            "随便一个 18 位串不会被当成合法版本信息（版本信息不需要模糊匹配：它自带 12 位校验）");
    }

    // ====================================================================
    // ② 功能图形占位表 + 剩余位
    // ====================================================================

    private static void CheckFunctionMaskAndRemainder(TestRunner t)
    {
        int mismatched = 0, maskSum = 0, expectedSum = 0;
        string firstBad = "";

        for (int version = 1; version <= 40; version++)
        {
            int size = version * 4 + 17;
            var mask = QrTables.FunctionMask(version);

            int func = 0;
            for (int r = 0; r < size; r++)
                for (int c = 0; c < size; c++)
                    if (mask[r, c]) func++;

            var cell = QrEccTable.Get(version, QrTables.EcM);
            if (cell is null) { mismatched++; continue; }
            var (ecw, c1, d1, c2, d2) = cell.Value;
            int totalCodewords = c1 * d1 + c2 * d2 + (c1 + c2) * ecw;

            int dataModules = size * size - func;
            int expected = totalCodewords * 8 + QrTables.RemainderBits(version);

            maskSum += dataModules;
            expectedSum += expected;
            if (dataModules != expected)
            {
                mismatched++;
                if (firstBad.Length == 0)
                    firstBad = $"v{version}：数据模块 {dataModules} 对 应有 {expected}（总码字 {totalCodewords} + 剩余位 {QrTables.RemainderBits(version)}）";
            }
        }

        t.Eq(mismatched, 0,
            "★ 全部 40 个版本：数据模块数 == 总码字数 × 8 + 剩余位 ★"
            + "　少了这一条，「功能图形少标一格」与「漏掉剩余位」都会表现成「读出的码字数不符」，"
            + "而两者的修法完全不同（改占位表 / 改剩余位表）"
            + (mismatched == 0 ? "" : $"　第一处：{firstBad}"));
        t.Eq(maskSum, expectedSum, "两边的总和也一致（逐版本都对时这条必然成立，留作交叉核对）");

        // 剩余位那张表本身（按版本分段的常数）
        t.Eq(QrTables.RemainderBits(1), 0, "v1 没有剩余位");
        t.Eq(QrTables.RemainderBits(2), 7, "v2..v6 剩余 7 位");
        t.Eq(QrTables.RemainderBits(6), 7, "v6 仍属于 v2..v6 这一段");
        t.Eq(QrTables.RemainderBits(7), 0, "v7..v13 没有剩余位");
        t.Eq(QrTables.RemainderBits(14), 3, "v14..v20 剩余 3 位");
        t.Eq(QrTables.RemainderBits(21), 4, "v21..v27 剩余 4 位");
        t.Eq(QrTables.RemainderBits(28), 3, "v28..v34 剩余 3 位");
        t.Eq(QrTables.RemainderBits(35), 0, "v35..v40 没有剩余位");
        t.Eq(QrTables.RemainderBits(40), 0, "v40 没有剩余位");
    }

    // ====================================================================
    // ③ 真值码字：解交织 + RS 纠错
    // ====================================================================

    private static void CheckCodewords(TestRunner t)
    {
        string[] lines = ReadDataLines("codewords.txt");
        t.True(lines.Length > 0, "真值码字参考数据非空");

        string id = "";
        int version = 0, blockCount = 0;
        int ecIndex = -1;
        var dataBlocks = new List<byte[]>();
        var ecBlocks = new List<byte[]>();
        byte[]? interleaved = null;
        int cases = 0, splitWrong = 0, rsRestored = 0, rsRestoreWrong = 0, rsOverflowWrong = 0, rsCleanWrong = 0;
        string detail = "";

        void Flush()
        {
            if (id.Length == 0 || interleaved is null || dataBlocks.Count == 0) return;
            cases++;

            // ── ③a 解交织：把"交织流"拆成每块数据/纠错，必须与参考逐字节相同 ──
            if (!QrDecode.SplitRaw(interleaved, version, ecIndex, out var gotData, out var gotEc, out string why))
            {
                splitWrong++;
                if (detail.Length == 0) detail = $"{id}: 解交织失败（{why}）";
            }
            else
            {
                if (gotData.Length != dataBlocks.Count)
                {
                    splitWrong++;
                    if (detail.Length == 0) detail = $"{id}: 块数 {gotData.Length} 对参考 {dataBlocks.Count}";
                }
                else
                {
                    for (int b = 0; b < dataBlocks.Count; b++)
                    {
                        if (!gotData[b].SequenceEqual(dataBlocks[b]) || !gotEc[b].SequenceEqual(ecBlocks[b]))
                        {
                            splitWrong++;
                            if (detail.Length == 0) detail = $"{id}: 第 {b + 1} 块与参考不同";
                            break;
                        }
                    }
                }
            }

            // ── ③b RS 纠错：三种情形 ──
            int ecLen = ecBlocks[0].Length;
            int capacity = ecLen / 2;   // 能纠的符号数上限

            for (int b = 0; b < dataBlocks.Count; b++)
            {
                int n = dataBlocks[b].Length + ecLen;

                // 情形一：无错 → 原样通过，且内容不变
                // ⚠️ Correct 的第一个参数是**数据码字**、第二个是**纠错码字**，不是整条码字流
                var clean = (byte[])dataBlocks[b].Clone();
                if (!ReedSolomon.Correct(clean, ecBlocks[b]) || !clean.SequenceEqual(dataBlocks[b]))
                    rsCleanWrong++;

                if (capacity <= 0) continue;

                // 情形二：恰好 capacity 个符号错（**RS 的纠错上限**）→ 必须精确还原
                var broken = dataBlocks[b].Concat(ecBlocks[b]).ToArray();
                for (int i = 0; i < capacity; i++)
                {
                    int pos = (int)((long)i * n / capacity);
                    broken[pos] ^= (byte)(0x5A + i * 7);
                }
                var dataPart = new byte[dataBlocks[b].Length];
                Array.Copy(broken, 0, dataPart, 0, dataPart.Length);
                var eccPart = new byte[ecLen];
                Array.Copy(broken, dataPart.Length, eccPart, 0, ecLen);
                bool ok = ReedSolomon.Correct(dataPart, eccPart);
                if (!ok || !dataPart.SequenceEqual(dataBlocks[b])) rsRestoreWrong++;
                else rsRestored++;

                // 情形三：远超纠错能力（3 倍上限）→ 必须**如实报告失败**，而不是给出一段错误数据
                var flooded = dataBlocks[b].Concat(ecBlocks[b]).ToArray();
                for (int i = 0; i < Math.Min(n, capacity * 3); i++)
                {
                    int pos = (int)((long)i * n / Math.Min(n, capacity * 3));
                    flooded[pos] ^= (byte)(0xA5 - i);
                }
                var fd = new byte[dataBlocks[b].Length];
                Array.Copy(flooded, 0, fd, 0, fd.Length);
                var fe = new byte[ecLen];
                Array.Copy(flooded, fd.Length, fe, 0, ecLen);
                if (ReedSolomon.Correct(fd, fe) && !fd.SequenceEqual(dataBlocks[b])) rsOverflowWrong++;
            }

            dataBlocks.Clear();
            ecBlocks.Clear();
            interleaved = null;
            id = "";
        }

        foreach (string line in lines)
        {
            var f = line.Split('\t');
            if (f[0] == "CASE" && f.Length >= 5)
            {
                Flush();
                id = f[1];
                version = int.Parse(f[2]);
                ecIndex = f[3] switch { "L" => QrTables.EcL, "M" => QrTables.EcM, "Q" => QrTables.EcQ, "H" => QrTables.EcH, _ => -1 };
                blockCount = int.Parse(f[4]);
                continue;
            }
            if (f.Length < 2) continue;
            if (f[0] == "D") dataBlocks.Add(Convert.FromHexString(f[2]));
            else if (f[0] == "E") ecBlocks.Add(Convert.FromHexString(f[2]));
            else if (f[0] == "I") interleaved = Convert.FromHexString(f[1]);
        }
        Flush();

        t.True(cases >= 5, $"真值码字覆盖了 {cases} 个用例（含 v1/v3/v5/v7/v10/v40 多个版本与级别的分块数组合）");
        t.Eq(splitWrong, 0,
            "★ 解交织与独立实现逐字节一致 ★（交织错一位，后面每个字节都是错的，"
            + "而现象与「采样错了」一模一样 —— 这条把它单独钉住）"
            + (splitWrong == 0 ? "" : $"　{detail}"));
        t.Eq(rsCleanWrong, 0, "无错时 RS 纠错原样通过、且不改动内容");
        t.True(rsRestored > 0 && rsRestoreWrong == 0,
            $"★ 每块注入恰好「纠错上限」个符号错，全部精确还原（{rsRestored} 次）★");
        t.Eq(rsOverflowWrong, 0,
            "★ 错误远超纠错能力时如实返回失败、绝不悄悄给出一段错数据 ★"
            + "（RS 有个危险性质：错得太多时它会「自信地」给出另一个合法码字；"
            + "本实现的最后一道闸是「纠完再复核伴随式」，这条只承认「要么还原、要么报失败」）");
        _ = blockCount;
    }

    // ====================================================================
    // ④ 41 张参考图片端到端
    // ====================================================================

    private static void CheckReferenceImages(TestRunner t)
    {
        string casesPath = Path.Combine(DataDir, "cases.jsonl");
        t.True(File.Exists(casesPath), $"参考用例清单存在（{casesPath}）");
        if (!File.Exists(casesPath)) return;

        var truth = LoadMatrices();

        int total = 0, required = 0, decoded = 0, wrongText = 0, noTruthChecked = 0, gridDifferent = 0;
        int boundary = 0, boundaryDecoded = 0, boundaryWrongText = 0;
        int worstDiff = 0;
        string worstId = "";
        var failures = new List<string>();
        var versions = new SortedSet<int>();
        var levels = new SortedSet<string>();

        foreach (string line in File.ReadAllLines(casesPath))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            string id = root.GetProperty("id").GetString() ?? "?";
            string file = root.GetProperty("file").GetString() ?? "?";
            string expect = root.GetProperty("text").GetString() ?? "";
            versions.Add(root.GetProperty("version").GetInt32());
            levels.Add(root.GetProperty("ec").GetString() ?? "?");

            // required=false 的"边界用例"（透视图）：见下面各自的断言
            bool mustDecode = !root.TryGetProperty("required", out var req) || req.GetBoolean();

            total++;
            if (mustDecode) required++; else boundary++;
            string path = Path.Combine(DataDir, file);

            var image = QrImage.FromFile(path, out string readError);
            if (image is null) { failures.Add($"{id}: 读图失败（{readError}）"); continue; }

            string? text = QrDecode.Decode(image, out string why);

            if (!mustDecode)
            {
                // ★ 边界用例的契约 ★
                // 本实现**不保证**能解出这一类（原因见 QrDecode 类注释的"已知不支持"：仿射变换
                // 表达不了透视）。但对这类图必须守住一条底线：**要么解对、要么如实失败** ——
                // 绝不能"解出一个不一样的字符串"。后者会让用户存下一条完全错误的记录，
                // 比"扫不出来"危险得多。
                if (text is null)
                {
                    t.True(why.Length > 0, $"{id}: 边界用例解不出时必须给出可读原因（实际「{why}」）");
                }
                else
                {
                    boundaryDecoded++;
                    if (text != expect) { boundaryWrongText++; failures.Add($"{id}: 边界用例给出了**错误内容**"); }
                }
                continue;
            }

            if (text is null) { failures.Add($"{id}: 解不出（{why}）"); continue; }

            if (text != expect) { wrongText++; failures.Add($"{id}: 内容不对"); continue; }
            decoded++;

            // 顺带把"采样"这一步与真值矩阵比对（解码成功不代表采样全对 —— 纠错会掩盖个别错格）
            if (truth.TryGetValue(id, out var expected))
            {
                var grid = QrDecode.SampleMatrix(image, out _);
                t.True(grid is not null, $"{id}: 能在只做定位+采样的路径上也拿到矩阵（解码成功时必然成立）");
                if (grid is null) continue;

                int size = expected.GetLength(0);
                if (grid.GetLength(0) != size) { failures.Add($"{id}: 采样矩阵尺寸 {grid.GetLength(0)} 对真值 {size}"); continue; }

                int diff = 0;
                for (int r = 0; r < size; r++)
                    for (int c = 0; c < size; c++)
                        if (grid[r, c] != expected[r, c]) diff++;

                if (diff > worstDiff) { worstDiff = diff; worstId = id; }
                noTruthChecked++;
                if (diff > GridTolerance(id))
                {
                    gridDifferent++;
                    failures.Add($"{id}: 采样与真值差 {diff} 格（容忍 {GridTolerance(id)}）");
                }
            }
        }

        t.True(total >= 40, $"参考用例数量（{total}）—— 覆盖版本 {string.Join(",", versions)}，纠错级别 {string.Join(",", levels)}");
        t.Eq(decoded, required,
            $"★ {required} 张必解用例全部解出 ★" + (failures.Count == 0 ? "" : "　" + string.Join("；", failures)));
        t.Eq(wrongText, 0, "每张解出来的**原文都与参考实现写进去的完全一致**（不是「能解就算过」）");
        t.Eq(boundaryWrongText, 0,
            $"★ {boundary} 张边界用例（透视畸变）：一张都没有给出错误内容 ★"
            + $"（其中 {boundaryDecoded} 张顺手解出来了，其余如实失败）—— "
            + "「解出一个不一样的东西」比「扫不出来」危险得多：用户会存下一条完全错误的记录");
        t.Eq(gridDifferent, 0,
            $"★ 采样矩阵与真值逐位一致（{noTruthChecked} 张有真值矩阵的用例）★"
            + $"　最差一张：{worstId} 差 {worstDiff} 格（唯一容忍的是被 Lanczos 缩到 1.71 像素/模块的 shrink）");
    }

    // ====================================================================
    // ⑤ 图片来源 / 失败路径 / 文案安全
    // ====================================================================

    private static void CheckImageSources(TestRunner t)
    {
        // ── 图片文件读入的错误路径 ──
        var missing = QrImage.FromFile(Path.Combine(DataDir, "根本不存在.png"), out string missingError);
        t.True(missing is null && missingError.Length > 0, $"文件不存在时返回 null 并给出可读原因（实际：{missingError}）");

        string notImage = Path.Combine(DataDir, "cases.jsonl");
        var bad = QrImage.FromFile(notImage, out string notImageError);
        t.True(bad is null && notImageError.Length > 0, $"不是图片的文件也返回 null 而不是抛异常（实际：{notImageError}）");

        // ── 图片里没有二维码：必须"如实说没找到"，而不是给出一段噪点文本 ──
        var blank = QrImage.FromLuma(120, 120, new byte[120 * 120].Select(_ => (byte)255).ToArray());
        string? blankText = QrDecode.Decode(blank, out string blankWhy);
        t.True(blankText is null && blankWhy.Length > 0,
            $"纯白图片解不出码，并给出可读原因（实际：{blankWhy}）");

        var noise = new byte[160 * 160];
        uint seed = 20260929;
        for (int i = 0; i < noise.Length; i++)
        {
            seed = seed * 1664525 + 1013904223;
            noise[i] = (byte)(seed >> 24);
        }
        string? noiseText = QrDecode.Decode(QrImage.FromLuma(160, 160, noise), out string noiseWhy);
        t.True(noiseText is null && noiseWhy.Length > 0,
            "★ 随机噪点不会被「解」出一个字符串来 ★（假阳性会让用户存下一条完全错误的记录）");

        // ── 从图片文件识别（走 QrScan 那条完整入口，与按钮点下去时同一条路）──
        var fromFile = QrScan.FromImageFile(Path.Combine(DataDir, "otpauth_github.png"));
        t.True(fromFile.Ok, $"QrScan.FromImageFile 能从参考图片识别出内容（实际：{fromFile.Message}）");
        t.True(fromFile.Text.StartsWith("otpauth://totp/GitHub:", StringComparison.Ordinal),
            $"识别到的原文就是二维码里写的那条 otpauth 链接（实际开头：{fromFile.Text[..Math.Min(30, fromFile.Text.Length)]}）");

        var fromMissing = QrScan.FromImageFile(Path.Combine(DataDir, "不存在.png"));
        t.True(!fromMissing.Ok && fromMissing.Message.Length > 0 && fromMissing.Text.Length == 0,
            "读不到文件时 QrScan 返回失败 + 可读原因 + 空原文（面板据此写状态行，不会拿到半成品）");

        // ── 状态行文案里**绝不能出现密钥本身** ──
        string secret = "JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP";
        string summary = QrScan.Summarize(secret);
        t.False(summary.Contains(secret, StringComparison.Ordinal),
            $"★ 裸密钥的摘要**不含密钥全文** ★（实际：{summary}）—— 状态行会被截图、会被旁人看到");
        t.True(summary.Contains("…", StringComparison.Ordinal), "……而是只露首尾各 4 位（够用户核对是不是这一条）");
        t.Eq(summary.Contains("JBSW", StringComparison.Ordinal), true, "首 4 位照旧露出来（否则用户无法区分是哪一条）");

        var linkSummary = QrScan.Summarize("otpauth://totp/GitHub:alice@example.com?secret=JBSWY3DPEHPK3PXP&issuer=GitHub");
        t.False(linkSummary.Contains("JBSWY3DPEHPK3PXP", StringComparison.Ordinal),
            $"★ otpauth 链接的摘要同样不含 secret ★（实际：{linkSummary}）");
        t.True(linkSummary.Contains("GitHub", StringComparison.Ordinal), "……而是说清平台与账号（那才是用户用来核对的信息）");

        // ── QrScanOutcome 的失败语义（与 TutorialHtmlExporter.Result 同一条纪律）──
        t.False(default(QrScanOutcome).Ok,
            "★ default(QrScanOutcome).Ok == false ★（未构造 = 失败，不是成功 —— 漏写赋值分支不会伪装成成功）");
        t.True(default(QrScanOutcome).Message.Length > 0,
            "★ default 的 Message 也非空 ★（面板直接把它写进状态行；为空会变成「点了没反应」）");
        t.Eq(default(QrScanOutcome).Text, "",
            "default 的 Text 是空串而不是 null（面板会拿它去解析，null 会在下游变成空引用异常）");
        t.True(QrScanOutcome.Fail("").Message.Length > 0, "Fail 收到空原因时也会给出一句兜底文案");
        t.True(QrScanOutcome.Success("x", "").Message.Length > 0, "成功但没给文案时也有一句兜底（而不是空白状态行）");

        // ── 抓屏：只断言"契约"（成功给图 / 失败给原因），不依赖桌面上有什么 ──
        t.NoThrow(() =>
        {
            var shot = ScreenGrab.CaptureVirtualScreen(out string grabError);
            if (shot is null)
            {
                t.True(grabError.Length > 0, $"抓屏失败时必须给出可读原因（实际：{grabError}）");
            }
            else
            {
                t.True(shot.Width > 0 && shot.Height > 0,
                    $"抓屏成功时得到一张有效尺寸的图（{shot.Width}×{shot.Height}）—— 无交互桌面（CI/服务）上走的是上面那条分支");
                t.Eq(shot.Luma.Length, shot.Width * shot.Height, "灰度缓冲长度与尺寸自洽（读像素时的 stride 换算没算错）");
            }
        }, "抓屏在任何桌面环境下都不抛异常（CI 上应当如实返回失败原因）");
    }

    // ====================================================================
    // ⑥ 面板接线
    // ====================================================================

    private static void CheckPanelWiring(TestRunner t)
    {
        var host = new FakePanelHost();
        var panel = new ConfigPanel(host);
        Draw(panel, ConfigPanel.DefaultWidth, ConfigPanel.DefaultHeight);

        var scanScreen = panel.ProbeRect("ScanScreen");
        var scanImage = panel.ProbeRect("ScanImage");
        var revert = panel.ProbeRect("Revert");

        var apply = panel.ProbeRect("Apply");

        t.True(scanScreen.Width > 0f && scanScreen.Height > 0f,
            $"编辑区有「截屏扫码」按钮（x {scanScreen.Left:0.#}..{scanScreen.Right:0.#}）");
        t.True(scanImage.Width > 0f && scanImage.Height > 0f,
            $"编辑区有「导入二维码图片」按钮（x {scanImage.Left:0.#}..{scanImage.Right:0.#}）");

        // ★ 它们在操作行的**下一行**，而不是挤进同一行 ★
        // 编辑器列的可用宽度（最小窗口 840 时约 458 像素）装不下五个按钮；
        // 硬挤的后果是**最左边那个压到左边的列表列上**，既难看又会与列表的点击区重叠。
        t.Eq(scanScreen.Top, apply.Bottom + 8f, "扫码那一行紧贴在操作行下面（间距 8）");
        t.Eq(scanScreen.Bottom, scanImage.Bottom, "两个扫码按钮同一行（顶底对齐）");
        t.Eq(scanScreen.Right, apply.Right, "这一行与操作行右对齐（都贴住编辑区右边界）");
        t.Eq(scanScreen.Left - scanImage.Right, 8f, "两个扫码按钮之间是 8 像素间距");
        t.Eq(panel.ProbeRect("PasteLink").Right, apply.Left - 8f,
            "★ 既有三个按钮的位置一个都没动 ★（从剪贴板解析链接仍紧邻主操作左侧）");
        t.Eq(revert.Right, panel.ProbeRect("PasteLink").Left - 8f, "撤销编辑仍在最左（三者的次序没变）");

        // 这一行必须完整落在编辑器列里，并且待在页脚上方
        t.True(scanImage.Left >= panel.ProbeColumnLeft(),
            $"两个扫码按钮都在编辑器列内（左边界 {scanImage.Left:0.#} ≥ 编辑器列起点 {panel.ProbeColumnLeft():0.#}）"
            + " —— 溢出到列表列是这一版最容易犯的错");
        t.True(scanScreen.Bottom <= ConfigPanel.DefaultHeight - 96f,
            $"扫码那一行在页脚上方（底边 {scanScreen.Bottom:0.#} vs 页脚顶边 {ConfigPanel.DefaultHeight - 96f:0.#}）");

        // 两行按钮两两不重叠 —— 这是"加了按钮之后点错"唯一能被自动发现的地方
        string[] row = { "ScanScreen", "ScanImage", "Revert", "PasteLink", "Apply" };
        bool overlap = false;
        string overlapPair = "";
        for (int i = 0; i < row.Length; i++)
        {
            for (int j = i + 1; j < row.Length; j++)
            {
                var a = panel.ProbeRect(row[i]);
                var b = panel.ProbeRect(row[j]);
                if (a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom)
                {
                    overlap = true;
                    overlapPair = $"{row[i]}/{row[j]}";
                }
            }
        }
        t.False(overlap, $"五个按钮两两互不重叠（含新加的两个扫码按钮）{(overlap ? "　重叠的是 " + overlapPair : "")}");

        // 最窄窗口下也要完整落在窗口里
        var narrow = new ConfigPanel(host);
        Draw(narrow, (int)ConfigPanel.MinWidth, (int)ConfigPanel.MinHeight);
        var narrowScan = narrow.ProbeRect("ScanImage");
        var narrowRightMost = narrow.ProbeRect("ScanScreen");
        var narrowApply = narrow.ProbeRect("Apply");
        t.True(narrowScan.Left >= narrow.ProbeColumnLeft(),
            $"★ 最小窗口宽（{ConfigPanel.MinWidth}）时扫码那一行仍在编辑器列内（左边界 {narrowScan.Left:0.#}，列起点 {narrow.ProbeColumnLeft():0.#}）★"
            + " —— 换成「五个按钮并排」的布局时这里必然失败，这正是这条断言存在的意义");
        t.Eq(narrowRightMost.Right, narrowApply.Right, "最小宽度下这一行依然与操作行右对齐（右边界对齐的是最右那个按钮）");
        t.True(narrowScan.Bottom <= ConfigPanel.MinHeight - 96f,
            $"最小高度（{ConfigPanel.MinHeight}）下扫码那一行也没压到页脚（底边 {narrowScan.Bottom:0.#}）"
            + " —— 加一整行按钮最容易在这里出问题（垂直方向只剩约 96 像素余量）");

        // 悬停编号必须与别的控件不同（否则"亮着 A、点下去触发 B"这类错位无法被发现）
        var hoverPanel = new ConfigPanel(host);
        Draw(hoverPanel, ConfigPanel.DefaultWidth, ConfigPanel.DefaultHeight);
        var rect = hoverPanel.ProbeRect("ScanScreen");
        hoverPanel.OnMouseMove(rect.MidX, rect.MidY);
        int hoverScan = hoverPanel.ProbeHoverTarget;
        hoverPanel.OnMouseMove(hoverPanel.ProbeRect("ScanImage").MidX, hoverPanel.ProbeRect("ScanImage").MidY);
        int hoverImage = hoverPanel.ProbeHoverTarget;
        hoverPanel.OnMouseMove(hoverPanel.ProbeRect("Revert").MidX, hoverPanel.ProbeRect("Revert").MidY);
        int hoverRevert = hoverPanel.ProbeHoverTarget;
        t.True(hoverScan != 0 && hoverImage != 0, $"两个扫码按钮都能被覆盖到（悬停编号 {hoverScan} / {hoverImage}）");
        t.True(hoverScan != hoverImage && hoverScan != hoverRevert && hoverImage != hoverRevert,
            "三个编号互不相同（不会被当成同一个控件）");

        // ── 点「截屏扫码」：只调一次，并把返回的**真实结论**写进状态行 ──
        int beforeScreen = host.ScanScreenCalls;
        panel.ProbeClick(rect.MidX, rect.MidY);
        t.Eq(host.ScanScreenCalls, beforeScreen + 1, "点「截屏扫码」调用了恰好一次 ScanQrFromScreen");
        t.True(panel.ProbeStatus.StartsWith(host.ScanScreenOutcome.Message, StringComparison.Ordinal),
            $"★ 状态行以实现返回的原文开头 ★（实际「{panel.ProbeStatus}」）—— 面板不写「已识别」这类自家话术");
        t.True(panel.ProbeStatus.Contains("添加 / 应用"),
            "……后面补的只是下一步提示（识别只负责把内容填进编辑区，还得用户确认）");
        t.Eq(panel.ProbeDraftSecret, "JBSWY3DPEHPK3PXP",
            "★ 识别结果真的落进了编辑区 ★（替身返回的是 otpauth 链接，密钥被解析出来填进「密钥」框）");

        // ★ 与「从剪贴板解析链接」**逐字段一致** ★
        // 扫码与粘贴链接共用 ApplyOtpAuth，所以同一个链接经两条入口进来，编辑区状态必须完全相同。
        // 少了这条断言，「扫码那条自己另写了一遍解析」这种偏离不会被发现 ——
        // 而那正是「两条入口行为不一致、用户按哪条全看运气」的来源。
        string scannedSecret = panel.ProbeDraftSecret;
        string scannedAlias = panel.ProbeDraftAlias;
        host.Clipboard = "otpauth://totp/GitHub:alice?secret=JBSWY3DPEHPK3PXP&issuer=GitHub";
        var pasteRect = panel.ProbeRect("PasteLink");
        panel.ProbeClick(pasteRect.MidX, pasteRect.MidY);
        t.Eq(panel.ProbeDraftSecret, scannedSecret, "同一个链接：扫码入口与剪贴板入口填出的**密钥**一致");
        t.Eq(panel.ProbeDraftAlias, scannedAlias, "同一个链接：两个入口填出的**别名**也一致（走的是同一段代码）");

        // ── 点「导入二维码图片」：先要路径（用途必须是 "qr"），再交给宿主解码 ──
        var imageRect = panel.ProbeRect("ScanImage");
        string? requestedPurpose = null;
        panel.FileDialogRequested = (save, _, purpose) =>
        {
            requestedPurpose = purpose;
            return @"X:\某处\二维码.png";
        };

        int beforeImage = host.ScanImageCalls;
        panel.ProbeClick(imageRect.MidX, imageRect.MidY);
        t.Eq(requestedPurpose, "qr",
            $"★ 要文件时声明的用途是 qr ★（实际「{requestedPurpose}」）—— 窗口据此换用图片过滤器，"
            + "否则用户会被要求去挑一个 *.npsbk 备份文件");
        t.Eq(host.ScanImageCalls, beforeImage + 1, "拿到路径后调用了恰好一次 ScanQrFromImage");
        t.Eq(host.LastScanImagePath, @"X:\某处\二维码.png", "传下去的就是用户选的那个文件");
        t.True(panel.ProbeStatus.StartsWith(host.ScanImageOutcome.Message, StringComparison.Ordinal),
            $"状态行同样以真实结论开头（实际「{panel.ProbeStatus}」）");
        t.Eq(panel.ProbeDraftSecret, "JBSWY3DPEHPK3PXP", "第二条识别结果同样落进编辑区");

        // ── 用户取消选文件：不算失败，也不能白调一次解码 ──
        panel.FileDialogRequested = (_, _, _) => null;
        int beforeCancel = host.ScanImageCalls;
        panel.ProbeClick(imageRect.MidX, imageRect.MidY);
        t.Eq(host.ScanImageCalls, beforeCancel, "取消选择文件时不会去解码");
        t.True(panel.ProbeStatus.Contains("取消"), $"状态行说明是用户取消的（实际「{panel.ProbeStatus}」）");

        // ── 识别失败：状态行必须如实显示失败原文，绝不谎称成功 ──
        host.ScanScreenOutcome = QrScanOutcome.Fail("屏幕里没找到能识别的二维码（把二维码显示在屏幕上、别被别的窗口挡住）：图里没有找到二维码");
        panel.ProbeClick(rect.MidX, rect.MidY);
        t.Eq(panel.ProbeStatus, host.ScanScreenOutcome.Message, "失败文案原样进状态行（不写死「已识别」这类成功话术）");

        // ── 二维码里装的是"纯密钥"：填密钥框，并说清还差什么 ──
        host.ScanScreenOutcome = QrScanOutcome.Success("JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP", "已从屏幕识别到二维码（纯密钥）");
        panel.ProbeClick(rect.MidX, rect.MidY);
        t.Eq(panel.ProbeDraftSecret, "JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP",
            "纯密钥二维码把密钥填进「密钥」框");
        t.True(panel.ProbeStatus.Contains("平台名"),
            $"……并明确提示还要补平台名（实际「{panel.ProbeStatus}」）—— 不然用户会以为「扫完就该好了」，存下一条没有平台名的记录");
        t.False(panel.ProbeStatus.Contains("JBSWY3DPEHPK3PXP", StringComparison.Ordinal),
            "★ 状态行里没有密钥本身 ★");

        // ── 二维码里装的不是 2FA 的东西（很可能扫到了屏幕上别的码）──
        string secretBefore = panel.ProbeDraftSecret;
        host.ScanScreenOutcome = QrScanOutcome.Success("https://example.com/不是二次验证", "已从屏幕识别到二维码：一段网址");
        panel.ProbeClick(rect.MidX, rect.MidY);
        t.Eq(panel.ProbeDraftSecret, secretBefore, "不是 2FA 内容时不改动编辑区（不乱填）");
        t.True(panel.ProbeStatus.Contains("无法用来添加账户"),
            $"……并如实说明为什么不能用（实际「{panel.ProbeStatus}」）");

        // ── 岛内组件 / 详情页的任何操作都不该触发扫码（按钮不能越界抢事件）──
        var twoFactor = new FakeTwoFactorHost();
        var widget = new TwoFactorWidget(twoFactor);
        widget.DetailPage!.OnMouseDown(5f, 5f);
        widget.DetailPage!.OnMouseUp(5f, 5f);
        widget.OnRightClick();
        t.Eq(twoFactor.ScanScreenCalls, 0,
            "岛内组件与详情页的任何操作都不会触发「截屏扫码」（只有配置面板那两个按钮会）");
    }

    // ====================================================================
    // 工具
    // ====================================================================

    /// <summary>读参考数据文件里的有效行（跳过注释与空行）。</summary>
    private static string[] ReadDataLines(string name)
    {
        string path = Path.Combine(DataDir, name);
        if (!File.Exists(path)) return Array.Empty<string>();
        return File.ReadAllLines(path)
            .Where(l => l.Length > 0 && l[0] != '#')
            .ToArray();
    }

    /// <summary>读真值模块矩阵（<c>id → [row, col]</c>）。</summary>
    private static Dictionary<string, bool[,]> LoadMatrices()
    {
        var result = new Dictionary<string, bool[,]>(StringComparer.Ordinal);
        string path = Path.Combine(DataDir, "matrices.txt");
        if (!File.Exists(path)) return result;

        string? id = null;
        int size = 0, row = 0;
        bool[,]? cur = null;

        foreach (string raw in File.ReadAllLines(path))
        {
            if (raw.Length == 0 || raw[0] == '#') continue;

            var head = raw.Split('\t');
            if (head.Length == 3 && int.TryParse(head[2], out int sz))
            {
                id = head[0]; size = sz; row = 0; cur = new bool[sz, sz];
                continue;
            }

            if (cur is null || id is null || row >= size || raw.Length < size) continue;
            for (int c = 0; c < size; c++) cur[row, c] = raw[c] == '1';
            if (++row >= size) result[id] = cur;
        }
        return result;
    }

    /// <summary>
    /// 按给定尺寸把面板画一帧（理由见 TutorialTests 的同名方法：布局是懒算的，
    /// 不先画一帧，探针拿到的还是默认尺寸那一份）。
    /// </summary>
    private static void Draw(ConfigPanel panel, int width, int height)
    {
        using var surface = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(width, height));
        panel.Draw(surface.Canvas, width, height);
    }

    // ====================================================================
    // 与"真正要发出去的那个 dll"有关的断言（由 HostIntegrationTests 调用）
    // ====================================================================

    /// <summary>
    /// 在**分发包 dll** 上把解码器再验一遍。
    ///
    /// ★ 为什么必须单独来一遍 ★
    /// 本组的其它断言都用"直接编进验证工程的那份源码"。而宿主加载的是分发包 dll，
    /// 走的是另一条路（程序集身份、反射、以及"dist 里那份是不是旧的"）。
    /// 这里就用反射调一次 <c>Nps2FA.QrDecode.Decode</c>，证明**发出去的那个 dll 里真的有解码能力**，
    /// 并且它在真实图片上能给出正确结果。
    /// </summary>
    public static void CheckShippedDll(TestRunner t, Assembly pluginAssembly)
    {
        Type? decodeType = pluginAssembly.GetType("Nps2FA.QrDecode");
        t.True(decodeType is not null, "分发包 dll 里有自写的解码器 Nps2FA.QrDecode（不依赖任何第三方解码库）");

        Type? imageType = pluginAssembly.GetType("Nps2FA.QrImage");
        t.True(imageType is not null, "分发包 dll 里有 Nps2FA.QrImage（图片来源统一层）");

        Type? outcomeType = pluginAssembly.GetType("Nps2FA.QrScanOutcome");
        t.True(outcomeType is not null, "分发包 dll 里有 Nps2FA.QrScanOutcome（面板与实现之间的结果类型）");

        Type? scanType = pluginAssembly.GetType("Nps2FA.QrScan");
        t.True(scanType is not null, "分发包 dll 里有 Nps2FA.QrScan（两条入口的公共实现）");

        Type? grabType = pluginAssembly.GetType("Nps2FA.ScreenGrab");
        t.True(grabType is not null, "分发包 dll 里有 Nps2FA.ScreenGrab（纯 P/Invoke 抓屏，不引入任何新依赖）");

        if (decodeType is null || imageType is null) return;

        // 宿主侧要用到的两个能力必须真的被插件类实现（否则面板一点就抛）
        Type pluginType = pluginAssembly.GetType("Nps2FA.Nps2FAPlugin")!;
        Type? panelHost = pluginAssembly.GetType("Nps2FA.IPanelHost");
        t.True(panelHost is not null, "分发包 dll 里有 IPanelHost（面板的窄接口）");
        if (panelHost is not null)
        {
            var map = pluginType.GetInterfaceMap(panelHost);
            bool hasScreen = map.TargetMethods.Any(m => m.Name.EndsWith("ScanQrFromScreen", StringComparison.Ordinal));
            bool hasImage = map.TargetMethods.Any(m => m.Name.EndsWith("ScanQrFromImage", StringComparison.Ordinal));
            t.True(hasScreen, "插件类实现了 IPanelHost.ScanQrFromScreen（截屏扫码这条能力真的接上了）");
            t.True(hasImage, "插件类实现了 IPanelHost.ScanQrFromImage（导入图片这条能力真的接上了）");
        }

        // 真的解一张：走"反射调用 → 分发包 dll 里的解码器 → 返回原文"这条完整路径
        string png = Path.Combine(DataDir, "otpauth_github.png");
        t.True(File.Exists(png), $"参考图片可用（{png}）");
        if (!File.Exists(png)) return;

        var fromFile = imageType.GetMethod("FromFile", BindingFlags.Public | BindingFlags.Static);
        t.True(fromFile is not null, "分发包 dll 里的 QrImage.FromFile 是公开静态方法（反射可调）");
        if (fromFile is null) return;

        object?[] args = { png, "" };
        object? image = fromFile.Invoke(null, args);
        string readNote = args[1] as string ?? "";
        t.True(image is not null, $"分发包 dll 读得进 PNG（错误信息：{readNote.Length}"
            + (readNote.Length == 0 ? "（无）" : readNote) + "）");
        if (image is null) return;

        var decode = decodeType.GetMethod("Decode", BindingFlags.Public | BindingFlags.Static);
        t.True(decode is not null, "分发包 dll 里的 QrDecode.Decode 是公开静态方法");
        if (decode is null) return;

        object?[] decodeArgs = { image, "" };
        string? text = decode.Invoke(null, decodeArgs) as string;
        _ = decodeArgs[1];
        t.True(text is not null && text.StartsWith("otpauth://totp/GitHub:", StringComparison.Ordinal),
            $"★ 分发包 dll 真的把参考图片解出来了 ★（实际：{(text is null ? "（解不出）" : text[..Math.Min(40, text.Length)])}）");
    }
}
