using System;
using System.Collections.Generic;

namespace Nps2FA;

/// <summary>
/// QR 码解码需要的**标准表与域运算**（ISO/IEC 18004）。
///
/// ★ 为什么单独一个文件 ★
/// 这里全是"照标准抄"的东西：格雷域 GF(256) 的指数/对数表、对齐图形坐标、格式信息与版本信息的
/// BCH 校验、掩码公式、功能图形占位表。它们与"从图片里找二维码"是两件完全不同的事 ——
/// 分开之后，验证工程可以把"表抄错了"和"定位算法写错了"**一眼分开**：
/// 前者表现为"所有用例都解不出"，后者表现为"部分用例解不出"。
///
/// ★ 表的来源与校验 ★
/// <list type="bullet">
///   <item>GF(256)、BCH、掩码公式、对齐坐标：**按定义算出来**（不是抄数字），
///         再由验证工程与一份独立实现的输出逐元素比对；</item>
///   <item>Reed-Solomon 分块结构：**不可能靠公式算**（那是标准里给的表），
///         所以放在 <see cref="QrEccTable"/>，并且是**由工具从独立实现直接导出**的，不是手抄。</item>
/// </list>
/// 独立实现 = Python 的 <c>qrcode</c> 库；参考数据 = <c>tests/SelfTest/data/qr/*.txt</c>。
/// </summary>
internal static class QrTables
{
    // ====================================================================
    // 纠错级别
    // ====================================================================

    /// <summary>纠错级别索引 —— **必须与 <see cref="QrEccTable"/> 的行内顺序一致**（L, M, Q, H）。</summary>
    public const int EcL = 0;
    public const int EcM = 1;
    public const int EcQ = 2;
    public const int EcH = 3;

    /// <summary>级别名（索引 → 名字），用于日志与断言。</summary>
    private static readonly string[] EcNames = { "L", "M", "Q", "H" };

    public static string EcName(int ecIndex)
        => ecIndex >= 0 && ecIndex < EcNames.Length ? EcNames[ecIndex] : "?";

    /// <summary>
    /// 格式信息里表示纠错级别的那 2 位。
    ///
    /// ⚠️ **与上面的索引不是一回事**，这是最容易混的地方：
    /// 索引 0/1/2/3 = L/M/Q/H（<see cref="QrEccTable"/> 的行内顺序），
    /// 而格式信息里的 2 位编码是 L=01、M=00、Q=11、H=10。
    /// 两者都用"0..3"表示，一旦互相代用，症状是"掩码和级别整体错位"，
    /// 而错位后的组合里仍有合法的格式信息 —— 于是会**静默解出垃圾**或报纠错失败。
    /// </summary>
    public static int FormatBitsOfEcIndex(int ecIndex) => ecIndex switch
    {
        EcL => 0b01,
        EcM => 0b00,
        EcQ => 0b11,
        EcH => 0b10,
        _ => -1,
    };

    /// <summary>上表的反函数。返回 -1 表示不是合法的 2 位编码。</summary>
    public static int EcIndexOfFormatBits(int formatBits) => formatBits switch
    {
        0b01 => EcL,
        0b00 => EcM,
        0b11 => EcQ,
        0b10 => EcH,
        _ => -1,
    };

    // ====================================================================
    // GF(256)：QR 的 Reed-Solomon 用的有限域
    // ====================================================================

    /// <summary>本原多项式 x^8 + x^4 + x^3 + x^2 + 1（0x11D），QR 规定的唯一选择。</summary>
    private const int Primitive = 0x11D;

    private static readonly byte[] Exp = new byte[512];
    private static readonly byte[] Log = new byte[256];

    static QrTables()
    {
        // 建 exp/log 表：x 取遍所有非零元，2 是本原元。
        int x = 1;
        for (int i = 0; i < 255; i++)
        {
            Exp[i] = (byte)x;
            Log[x] = (byte)i;
            x <<= 1;
            if ((x & 0x100) != 0) x ^= Primitive;
        }
        // 表延长一倍，乘法里就能直接写 Exp[Log[a] + Log[b]] 而不用取模 255。
        for (int i = 255; i < 512; i++) Exp[i] = Exp[i - 255];
        // Log[0] 在数学上无定义，留 0；GfMul 会先挡掉 0 的情况。
    }

    /// <summary>GF(256) 乘法。</summary>
    public static byte GfMul(byte a, byte b)
        => a == 0 || b == 0 ? (byte)0 : Exp[Log[a] + Log[b]];

    /// <summary>GF(256) 除法（<paramref name="b"/> 必须非零）。</summary>
    public static byte GfDiv(byte a, byte b) => a == 0 ? (byte)0 : Exp[(Log[a] - Log[b] + 255) % 255];

    /// <summary>GF(256) 的 α 的幂（<paramref name="power"/> 可为负）。</summary>
    public static byte GfAlphaPow(int power)
    {
        int p = ((power % 255) + 255) % 255;
        return Exp[p];
    }

    // ====================================================================
    // 对齐图形（alignment pattern）中心坐标
    // ====================================================================

    /// <summary>
    /// 某个版本的对齐图形中心坐标（升序），v1 没有对齐图形（返回空数组）。
    ///
    /// ★ 按公式算，不抄 40 行表 ★
    /// 坐标不是标准里逐版本列出的"任意数字"，而是由一条固定构造规则生成的
    /// （首项恒为 6，末项恒为 size-7，中间等距）。按公式算 + 与独立实现比对 40 行，
    /// 比抄 40 行数字更不容易错。
    /// </summary>
    public static int[] AlignmentPositions(int version)
    {
        if (version <= 1) return Array.Empty<int>();

        int numAlign = version / 7 + 2;
        // v32 是标准里唯一需要特例的版本（等距步长按公式算出来与规定值不符）。
        int step = version == 32 ? 26 : (version * 4 + numAlign * 2 + 1) / (numAlign * 2 - 2) * 2;

        var pos = new int[numAlign];
        pos[0] = 6;
        for (int i = numAlign - 1, p = version * 4 + 10; i >= 1; i--, p -= step) pos[i] = p;
        return pos;
    }

    // ====================================================================
    // 格式信息：BCH(15,5)，生成多项式 0x537，结果再异或 0x5412
    // ====================================================================

    private const int G15 = 0x537;
    private const int G15Mask = 0x5412;
    private const int G18 = 0x1F25;

    /// <summary>整数里最高位的位置 +1（0 的位长为 0）。</summary>
    private static int BitLength(int v)
    {
        int n = 0;
        while (v != 0) { n++; v >>= 1; }
        return n;
    }

    /// <summary>用生成多项式做二进制取余（BCH 的编码过程就是这个）。</summary>
    private static int BchRemainder(int value, int generator)
    {
        int d = value;
        int gl = BitLength(generator);
        while (BitLength(d) >= gl) d ^= generator << (BitLength(d) - gl);
        return d;
    }

    /// <summary>
    /// 5 位数据（纠错级别 2 位 &lt;&lt; 3 | 掩码 3 位）→ 15 位格式信息整数。
    /// 位序与解码侧一致：第 i 位（<c>(bits &gt;&gt; i) &amp; 1</c>）放在矩阵的第 i 个格式信息槽位。
    /// </summary>
    public static int FormatInfo(int data5)
        => ((data5 << 10) | BchRemainder(data5 << 10, G15)) ^ G15Mask;

    /// <summary>6 位版本号 → 18 位版本信息整数（BCH(18,6)，无掩码）。</summary>
    public static int VersionInfo(int version)
        => (version << 12) | BchRemainder(version << 12, G18);

    /// <summary>一条合法的格式信息（整数 + 它代表的级别与掩码）。</summary>
    public readonly struct FormatEntry
    {
        public readonly int Bits;
        public readonly int EcIndex;
        public readonly int Mask;
        public FormatEntry(int bits, int ecIndex, int mask) { Bits = bits; EcIndex = ecIndex; Mask = mask; }
    }

    private static readonly FormatEntry[] Formats = BuildFormats();

    private static FormatEntry[] BuildFormats()
    {
        var list = new List<FormatEntry>(32);
        for (int ec = 0; ec < 4; ec++)
        {
            for (int mask = 0; mask < 8; mask++)
            {
                int data = (FormatBitsOfEcIndex(ec) << 3) | mask;
                list.Add(new FormatEntry(FormatInfo(data), ec, mask));
            }
        }
        return list.ToArray();
    }

    /// <summary>全部 32 条合法格式信息（供验证工程与独立实现逐条比对）。</summary>
    public static IReadOnlyList<FormatEntry> AllFormats => Formats;

    /// <summary>
    /// 把读到的 15 位去纠错：在所有合法格式信息里找汉明距离最近的一条。
    ///
    /// ★ 为什么要纠错而不是精确匹配 ★
    /// 格式信息是 BCH(15,5)，能纠 3 位错 —— 这正是它存在的意义：采样时偶发几个模块读错，
    /// 不该导致整张码解不出来。**但也正是这里藏着"解出垃圾"的风险**：
    /// 若不加"距离 ≤ 3 才算命中"这道闸，随便一个 15 位串都会匹配到某个合法组合，
    /// 于是级别/掩码被猜错，后面拿到的是一堆看似合法、实则错位的码字 ——
    /// 最终只表现为"纠错失败"，而真正的原因早就被掩盖了。
    /// </summary>
    public static bool TryDecodeFormat(int bits, out int ecIndex, out int mask, out int distance)
    {
        ecIndex = -1;
        mask = -1;
        distance = int.MaxValue;
        foreach (var f in Formats)
        {
            int d = PopCount(f.Bits ^ bits);
            if (d < distance) { distance = d; ecIndex = f.EcIndex; mask = f.Mask; }
        }
        return distance <= 3;
    }

    /// <summary>版本信息（v7+）是否合法：只接受精确匹配的 34 个之一（它本身就带 12 位校验，无需模糊匹配）。</summary>
    public static bool TryDecodeVersionInfo(int bits, out int version)
    {
        version = -1;
        for (int v = 7; v <= 40; v++)
        {
            if (VersionInfo(v) == bits) { version = v; return true; }
        }
        return false;
    }

    public static int PopCount(int v)
    {
        int n = 0;
        while (v != 0) { n += v & 1; v >>= 1; }
        return n;
    }

    // ====================================================================
    // 掩码
    // ====================================================================

    /// <summary>
    /// 第 <paramref name="mask"/> 号掩码在 (row, col) 处是否要翻转。
    /// 8 个公式直接对应标准 §8.8 表 10 —— 这里是**定义**，不是可选的实现细节，逐字照抄是对的。
    /// </summary>
    public static bool MaskBit(int mask, int row, int col) => mask switch
    {
        0 => ((row + col) & 1) == 0,
        1 => (row & 1) == 0,
        2 => col % 3 == 0,
        3 => (row + col) % 3 == 0,
        4 => (row / 2 + col / 3) % 2 == 0,
        5 => (row * col) % 2 + (row * col) % 3 == 0,
        6 => ((row * col) % 2 + (row * col) % 3) % 2 == 0,
        7 => ((row * col) % 3 + (row + col) % 2) % 2 == 0,
        _ => false,
    };

    // ====================================================================
    // 剩余位（remainder bits）
    // ====================================================================

    /// <summary>
    /// 某个版本的**剩余位**数量（ISO/IEC 18004 表 1）。
    ///
    /// ★ 这是什么、为什么必须有 ★
    /// 模块总数不一定刚好等于「总码字数 × 8」。多出来的那几个模块叫剩余位，
    /// 它们在锯齿序里**紧随码字之后**，按标准填 0（浅色）。
    ///
    /// 少了这张表，解码时会把这些模块也当成数据位读进来，于是"读出的码字数"比应该的多 1 个，
    /// 报出来的是「码字数不符」。而这个数字是**按版本分段的常数**，不是能算出来的：
    /// <code>
    ///   v1        : 0        v2..v6   : 7
    ///   v7..v13   : 0        v14..v20 : 3
    ///   v21..v27  : 4        v28..v34 : 3
    ///   v35..v40  : 0
    /// </code>
    /// （这个分段正是"模块总数 - 功能图形数 - 8×总码字数"的余数，验证工程里有一条断言把
    /// 三者绑在一起核对 —— 见 <c>QrTests</c>。本轮就是靠它才发现漏了这张表。）
    /// </summary>
    public static int RemainderBits(int version) => version switch
    {
        <= 1 => 0,
        <= 6 => 7,
        <= 13 => 0,
        <= 20 => 3,
        <= 27 => 4,
        <= 34 => 3,
        _ => 0,
    };

    // ====================================================================
    // 功能图形占位表
    // ====================================================================

    /// <summary>
    /// 标出哪些模块**属于功能图形**（定位图形、分隔符、时序图形、对齐图形、格式信息、版本信息、暗模块），
    /// 也就是"不承载数据"的位置。
    ///
    /// ★ 为什么这张表必须与"数据摆放顺序"严格互补 ★
    /// 解码时的读码路径是"按锯齿序走遍所有非功能模块"。少标一个 → 多读一个比特，
    /// 后面所有码字**整体移位**，纠错必然失败；多标一个 → 少读一个比特，同样全错。
    /// 两种错误的表现完全一样（"所有用例都解不出"），所以这张表要一次写对，
    /// 并且由验证工程用"采样出的矩阵逐位等于真值矩阵"反过来确认它。
    ///
    /// 索引：[row, col]，true = 功能模块。
    /// </summary>
    public static bool[,] FunctionMask(int version)
    {
        int size = version * 4 + 17;
        var mask = new bool[size, size];

        void Fill(int r0, int c0, int r1, int c1)
        {
            for (int r = Math.Max(0, r0); r <= Math.Min(size - 1, r1); r++)
                for (int c = Math.Max(0, c0); c <= Math.Min(size - 1, c1); c++)
                    mask[r, c] = true;
        }

        // ① 三个定位图形 + 它们的分隔符（各 8×8）
        Fill(0, 0, 7, 7);                       // 左上
        Fill(0, size - 8, 7, size - 1);         // 右上
        Fill(size - 8, 0, size - 1, 7);         // 左下

        // ② 对齐图形：所有坐标组合，**除了**与三个定位图形重叠的那三个角
        int[] pos = AlignmentPositions(version);
        if (pos.Length > 0)
        {
            int first = pos[0];
            int last = pos[pos.Length - 1];
            foreach (int r in pos)
            {
                foreach (int c in pos)
                {
                    bool overlapsFinder = (r == first && c == first)
                                       || (r == first && c == last)
                                       || (r == last && c == first);
                    if (overlapsFinder) continue;
                    Fill(r - 2, c - 2, r + 2, c + 2);
                }
            }
        }

        // ③ 时序图形（第 6 行 / 第 6 列，两个定位图形之间）
        Fill(6, 8, 6, size - 9);
        Fill(8, 6, size - 9, 6);

        // ④ 格式信息（两处）与暗模块
        Fill(8, 0, 8, 8);                       // 左上横条（含第 6 列，无害 —— 那里本是时序图形）
        Fill(0, 8, 8, 8);                       // 左上竖条
        Fill(8, size - 8, 8, size - 1);         // 左下横条
        Fill(size - 7, 8, size - 1, 8);         // 右上竖条
        mask[size - 8, 8] = true;               // 固定的暗模块

        // ⑤ 版本信息（仅 v7+，两处 3×6）
        if (version >= 7)
        {
            Fill(0, size - 11, 5, size - 9);
            Fill(size - 11, 0, size - 9, 5);
        }

        return mask;
    }
}
