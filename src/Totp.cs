using System.Security.Cryptography;
using System.Text;

namespace Nps2FA;

/// <summary>验证码算法（与 <c>otpauth</c> 协议里的 <c>algorithm</c> 参数一一对应）。</summary>
internal enum OtpAlgorithm
{
    /// <summary>HMAC-SHA1 —— 事实标准，GitHub / Google / Microsoft / 几乎所有平台默认都是它。</summary>
    Sha1 = 0,

    /// <summary>HMAC-SHA256 —— 少数平台（部分企业服务）使用。</summary>
    Sha256 = 1,

    /// <summary>HMAC-SHA512。</summary>
    Sha512 = 2,
}

/// <summary>验证码类型。</summary>
internal enum OtpKind
{
    /// <summary>标准 TOTP（RFC 6238）：<c>位数</c> 位十进制数字，按 <c>周期</c> 秒滚动。</summary>
    Totp = 0,

    /// <summary>
    /// Steam Guard：同样是「HMAC-SHA1 + 时间片」，但输出是 5 位自定义字母表的符号，
    /// 且**不是**十进制取模。见 <see cref="Totp.Compute"/>。
    /// </summary>
    Steam = 1,
}

/// <summary>
/// 一次性口令内核：Base32 解码 + RFC 6238 TOTP + Steam Guard。
///
/// ── 为什么自己实现而不引第三方库 ─────────────────────────────────────────
/// TOTP 的全部内容就是「HMAC + 动态截断 + 取模」，三十行代码；
/// 引入一个包会多一个要随插件分发的 dll、多一份版本/许可负担，而收益为零。
/// 关键是**正确性可被证明**：本文件被独立验证工程直接编译，逐条跑 RFC 6238 附录 B 的官方向量。
///
/// ── 与「现有 2FA 平台一样的逻辑」到底指什么 ──────────────────────────────
/// 指与 Google Authenticator / Microsoft Authenticator / Authy 完全一致的算法：
///   1. Base32（RFC 4648，无填充）解码共享密钥；
///   2. 以 <c>floor(unixSeconds / period)</c> 为计数器，按大端 8 字节编码；
///   3. HMAC(算法, 密钥, 计数器)；
///   4. 取 <c>hash[last] &amp; 0x0F</c> 为偏移，从该处起取 4 字节并抹掉最高位（动态截断）；
///   5. 对 <c>10^digits</c> 取模、左侧补零（位数由平台决定，常见 6 位）。
/// 只要这五步一致，任何平台（GitHub / Google / 微软 / 阿里云 / 腾讯云…）生成的码就一定与本插件相同。
/// </summary>
internal static class Totp
{
    /// <summary>RFC 4648 标准 Base32 字母表（无填充）。</summary>
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>Steam Guard 使用的 26 个符号（刻意去掉了容易混淆的 0/1/A/E/I/L/O/S/U 等）。</summary>
    private const string SteamAlphabet = "23456789BCDFGHJKMNPQRTVWXY";

    /// <summary>Steam Guard 的码长（固定 5 位）。</summary>
    public const int SteamDigits = 5;

    /// <summary>Steam Guard 的时间片固定 30 秒（Steam 不接受其它周期）。</summary>
    public const int SteamPeriod = 30;

    /// <summary>平台侧允许的位数取值（RFC 6238 允许 6~8；6 与 8 覆盖了现实中全部情况）。</summary>
    public static readonly int[] AllowedDigits = { 6, 8 };

    /// <summary>平台侧允许的周期取值（秒）。</summary>
    public static readonly int[] AllowedPeriods = { 30, 60 };

    // ====================================================================
    // Base32
    // ====================================================================

    /// <summary>
    /// 把用户粘贴进来的密钥归一化成标准 Base32 串：去掉空格 / 连字符 / 填充符、统一大写。
    ///
    /// 为什么要容错：各家平台的密钥展示格式五花八门 —— GitHub 给的是 32 位大写串，
    /// 有的平台按 4 位一组加空格，有的把 <c>=</c> 填充也带上（QR 码内容里常见）。
    /// 用户复制粘贴时带上这些是常态，不该因此报「密钥非法」。
    /// </summary>
    public static string NormalizeSecret(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";

        var buffer = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (ch is ' ' or '\t' or '\r' or '\n' or '-' or '_' or '=') continue;   // 分隔与填充一律丢弃
            char upper = char.ToUpperInvariant(ch);
            buffer.Append(upper);
        }
        return buffer.ToString();
    }

    /// <summary>
    /// 把 Base32 文本解码成 HMAC 密钥字节。
    ///
    /// 失败时给出**能直接照做的**错误信息（指出第一个非法字符是什么），
    /// 而不是笼统的「密钥无效」—— 用户面对的往往是「把别名也复制进来了」这类具体问题。
    /// </summary>
    public static bool TryDecodeBase32(string? raw, out byte[] bytes, out string error)
    {
        bytes = Array.Empty<byte>();
        string text = NormalizeSecret(raw);

        if (text.Length == 0)
        {
            error = "密钥为空";
            return false;
        }

        int bitBuffer = 0;
        int bitCount = 0;
        var output = new List<byte>(text.Length * 5 / 8 + 1);

        for (int i = 0; i < text.Length; i++)
        {
            int index = Base32Alphabet.IndexOf(text[i]);
            if (index < 0)
            {
                error = $"密钥里有非法字符 '{raw![Math.Min(i, raw.Length - 1)]}'（Base32 只允许 A-Z 与 2-7）";
                return false;
            }

            bitBuffer = (bitBuffer << 5) | index;
            bitCount += 5;

            if (bitCount >= 8)
            {
                bitCount -= 8;
                output.Add((byte)((bitBuffer >> bitCount) & 0xFF));
            }
        }

        // 剩余不足 8 位是 Base32 的正常情况（每 8 个字符编码 5 字节），直接丢弃即可 ——
        // 这里刻意**不**因为「有残余位」报错，否则合法的 32 位 GitHub 密钥会被判非法。
        bytes = output.ToArray();

        if (bytes.Length == 0)
        {
            error = "密钥太短，解码后没有任何内容";
            return false;
        }

        // 5 字节 = 40 bit，足以构成 HMAC 密钥；低于此几乎一定是用户少粘了一段。
        if (bytes.Length < 5)
        {
            error = $"密钥太短（解码后仅 {bytes.Length} 字节），请确认是否漏粘了一段";
            return false;
        }

        error = "";
        return true;
    }

    /// <summary>把字节编码回 Base32（无填充）。仅用于自检与调试输出。</summary>
    public static string EncodeBase32(ReadOnlySpan<byte> data)
    {
        var output = new StringBuilder((data.Length * 8 + 4) / 5);
        int bitBuffer = 0;
        int bitCount = 0;

        foreach (var b in data)
        {
            bitBuffer = (bitBuffer << 8) | b;
            bitCount += 8;
            while (bitCount >= 5)
            {
                bitCount -= 5;
                output.Append(Base32Alphabet[(bitBuffer >> bitCount) & 0x1F]);
            }
        }

        if (bitCount > 0) output.Append(Base32Alphabet[(bitBuffer << (5 - bitCount)) & 0x1F]);
        return output.ToString();
    }

    // ====================================================================
    // 一次性口令
    // ====================================================================

    /// <summary>
    /// 计算某个时刻的一次性口令。
    ///
    /// <paramref name="unixSeconds"/> 由调用方传入（而不是内部取当前时间），
    /// 这样测试可以对 RFC 6238 的官方时间点逐条断言 —— 时间不可注入是这类算法最难验证的根源。
    /// </summary>
    public static string Compute(byte[] secret, OtpAlgorithm algorithm, OtpKind kind, int digits,
        int period, long unixSeconds)
    {
        if (secret.Length == 0) return "";

        period = Period(kind, period);
        long counter = unixSeconds / period;          // Unix 时间为正数，整数除法即 floor
        var message = new byte[8];
        for (int i = 7; i >= 0; i--)
        {
            message[i] = (byte)(counter & 0xFF);
            counter >>= 8;
        }

        byte[] hash = ComputeHmac(secret, algorithm, message);
        int offset = hash[^1] & 0x0F;

        // 动态截断：4 字节、抹掉最高位（避免被当成负数）
        int binary = ((hash[offset] & 0x7F) << 24)
                     | ((hash[offset + 1] & 0xFF) << 16)
                     | ((hash[offset + 2] & 0xFF) << 8)
                     | (hash[offset + 3] & 0xFF);

        if (kind == OtpKind.Steam) return SteamCode(binary);

        digits = NormalizeDigits(digits);
        int modulus = Pow10(digits);
        return (binary % modulus).ToString().PadLeft(digits, '0');
    }

    /// <summary>
    /// Steam Guard 的 5 位码：把 31 位的动态截断值**反复对 26 取模**，
    /// 每次取一位自定义字母表里的符号，然后整除 26 继续 —— 这是 Steam 客户端的行为。
    /// 它不是十进制取模，所以普通 TOTP 库算不出 Steam 的码。
    /// </summary>
    private static string SteamCode(int binary)
    {
        var output = new char[SteamDigits];
        int value = binary;
        for (int i = 0; i < SteamDigits; i++)
        {
            output[i] = SteamAlphabet[value % SteamAlphabet.Length];
            value /= SteamAlphabet.Length;
        }
        return new string(output);
    }

    private static byte[] ComputeHmac(byte[] key, OtpAlgorithm algorithm, byte[] message) => algorithm switch
    {
        OtpAlgorithm.Sha256 => HMACSHA256.HashData(key, message),
        OtpAlgorithm.Sha512 => HMACSHA512.HashData(key, message),
        _ => HMACSHA1.HashData(key, message),
    };

    /// <summary>该验证码还剩多少秒过期（Steam 固定 30 秒周期）。</summary>
    public static int RemainingSeconds(OtpKind kind, int period, long unixSeconds)
    {
        int p = Period(kind, period);
        long elapsed = unixSeconds - (unixSeconds / p) * p;
        int remaining = (int)(p - elapsed);
        return Math.Clamp(remaining, 1, p);
    }

    /// <summary>剩余比例 0~1（1 = 刚刷新，0 = 即将过期）。详情页用它画进度条。</summary>
    public static float RemainingRatio(OtpKind kind, int period, long unixSeconds)
    {
        int p = Period(kind, period);
        return RemainingSeconds(kind, period, unixSeconds) / (float)p;
    }

    /// <summary>当前 Unix 秒数。集中一处，方便全插件口径一致。</summary>
    public static long NowUnixSeconds() => ClockForTesting?.Invoke() ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>
    /// 时钟替身 —— **仅供独立验证工程使用**，生产路径永远是 <c>null</c>。
    ///
    /// ★ 为什么需要这个接缝 ★
    /// 详情页每一行都画了「剩余秒数」和一条按剩余比例伸缩的进度条（岛上的验证码格同理），
    /// 它们全由 <see cref="NowUnixSeconds"/> 决定 —— 也就是**每秒都在变**。
    /// 而验证工程里有一批「两帧必须逐字节相同」的断言，渲染 460×306 甚至 2000×351 的画布
    /// 要几十到几百毫秒；只要跨过一个整秒边界，两帧就会**合法地**不同 ——
    /// 那是**假失败**（实测踩到过一次：同一条断言别的时候都是通过的）。
    ///
    /// 把时钟钉死之后，「两帧相同」才真的在验证「同样的状态渲染出同样的画面」，
    /// 而不是在赌「这两次渲染没跨过秒边界」。顺带也让「复制到的码 == 期望的码」这类断言
    /// 不会撞上「刚好在这一刻滚到下一组码」。
    ///
    /// ⚠️ 它只能让时间**停住**，不能模拟「时间流逝」。需要多个时间点的用例
    /// 仍然应当显式传 <c>unixSeconds</c>（见 <c>TotpTests</c> / <c>OtpAuthTests</c>）。
    ///
    /// （写成属性而不是字段：字段在本程序集里从没被赋值，会招来 CS0649 警告 ——
    ///   而给字段补个 <c>= null</c> 只是把警告糊掉，属性本来就该是「外部可设置的口子」。）
    /// </summary>
    internal static Func<long>? ClockForTesting { get; set; }

    /// <summary>把用户填的周期夹到合法值；Steam 强制 30 秒（Steam 只认 30 秒，填别的会被服务器拒绝）。</summary>
    public static int Period(OtpKind kind, int period)
    {
        if (kind == OtpKind.Steam) return SteamPeriod;
        return period is 30 or 60 ? period : 30;
    }

    /// <summary>把用户填的位数夹到合法值；Steam 强制 5 位。</summary>
    public static int NormalizeDigits(int digits)
    {
        if (digits is 6 or 8) return digits;
        return 6;
    }

    private static int Pow10(int digits)
    {
        int value = 1;
        for (int i = 0; i < digits; i++) value *= 10;
        return value;
    }

    /// <summary>算法名（展示与 otpauth 参数用）。</summary>
    public static string AlgorithmName(OtpAlgorithm algorithm) => algorithm switch
    {
        OtpAlgorithm.Sha256 => "SHA256",
        OtpAlgorithm.Sha512 => "SHA512",
        _ => "SHA1",
    };

    /// <summary>从 otpauth 的 <c>algorithm</c> 参数解析算法；无法识别时返回 false（而不是静默当作 SHA1）。</summary>
    public static bool TryParseAlgorithm(string? text, out OtpAlgorithm algorithm)
    {
        algorithm = OtpAlgorithm.Sha1;
        if (string.IsNullOrWhiteSpace(text)) return true;   // 参数缺省 = SHA1（协议默认值）

        switch (text.Trim().ToUpperInvariant())
        {
            case "SHA1": algorithm = OtpAlgorithm.Sha1; return true;
            case "SHA256": algorithm = OtpAlgorithm.Sha256; return true;
            case "SHA512": algorithm = OtpAlgorithm.Sha512; return true;
            default: return false;
        }
    }
}
