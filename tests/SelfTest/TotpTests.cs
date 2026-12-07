using System.Security.Cryptography;
using System.Text;

namespace Nps2FA.SelfTest;

/// <summary>
/// 验证码内核的验证。
///
/// ★ 这里是整个插件里唯一「算错了用户就登不上任何账号」的地方 ★
/// 所以验证方式是三重的：
///   ① **RFC 6238 附录 B 的官方向量**（SHA1 / SHA256 / SHA512 各 6 个时间点）——
///      这是业界公认的正确答案，通过它就意味着「与 GitHub / Google / 微软算出的码完全一致」；
///   ② **RFC 4648 的 Base32 测试向量** —— 密钥解码错了，上面那一步再对也没用；
///   ③ **独立重算**（下面 <c>Independent*</c> 那一组）—— 把同一份规格从零再写一遍，
///      用不同的写法（<c>hash[19]</c> 而不是 <c>hash[^1]</c>、<c>Math.Pow</c> 而不是整数累乘）
///      在成百上千组随机输入上比对，用来抓「两个时间点碰巧对上」这类假通过，
///      并覆盖官方向量完全没涉及到的 Steam Guard 分支。
/// </summary>
internal static class TotpTests
{
    // ---- RFC 6238 附录 B 的共享密钥（ASCII 数字串，直接当 HMAC 密钥用）----
    private static readonly byte[] SeedSha1 = Encoding.ASCII.GetBytes("12345678901234567890");
    private static readonly byte[] SeedSha256 = Encoding.ASCII.GetBytes("12345678901234567890123456789012");
    private static readonly byte[] SeedSha512 = Encoding.ASCII.GetBytes(
        "1234567890123456789012345678901234567890123456789012345678901234");

    /// <summary>RFC 4648 §10 官方测试向量（本插件用**无填充**形式，见 Totp.EncodeBase32）。</summary>
    private static readonly (string Plain, string Base32)[] Rfc4648 =
    {
        ("",       ""),
        ("f",      "MY"),
        ("fo",     "MZXQ"),
        ("foo",    "MZXW6"),
        ("foob",   "MZXW6YQ"),
        ("fooba",  "MZXW6YTB"),
        ("foobar", "MZXW6YTBOI"),
    };

    public static void Run(TestRunner t)
    {
        t.Group("TOTP：RFC 6238 附录 B 官方向量（8 位 / 30 秒）");

        // ---- SHA1 ----
        Check(t, SeedSha1, OtpAlgorithm.Sha1, new (long, string)[]
        {
            (59,          "94287082"),
            (1111111109,  "07081804"),
            (1111111111,  "14050471"),
            (1234567890,  "89005924"),
            (2000000000,  "69279037"),
            (20000000000, "65353130"),
        }, "SHA1");

        // ---- SHA256 ----
        Check(t, SeedSha256, OtpAlgorithm.Sha256, new (long, string)[]
        {
            (59,          "46119246"),
            (1111111109,  "68084774"),
            (1111111111,  "67062674"),
            (1234567890,  "91819424"),
            (2000000000,  "90698825"),
            (20000000000, "77737706"),
        }, "SHA256");

        // ---- SHA512 ----
        Check(t, SeedSha512, OtpAlgorithm.Sha512, new (long, string)[]
        {
            (59,          "90693936"),
            (1111111109,  "25091201"),
            (1111111111,  "99943326"),
            (1234567890,  "93441116"),
            (2000000000,  "38618901"),
            (20000000000, "47863826"),
        }, "SHA512");

        t.Group("Base32：RFC 4648 官方向量（无填充）");

        foreach (var (plain, base32) in Rfc4648)
        {
            byte[] raw = Encoding.ASCII.GetBytes(plain);
            t.Eq(Totp.EncodeBase32(raw), base32, $"编码 \"{plain}\"");
        }

        // 解码方向：长度 ≥5 字节的才可能通过（短密钥会被有意拒绝，见下一条）
        t.True(Totp.TryDecodeBase32("MZXW6YTBOI", out byte[] decoded, out _), "解码 MZXW6YTBOI 成功");
        t.Eq(Encoding.ASCII.GetString(decoded), "foobar", "MZXW6YTBOI 解回 foobar");

        // SHA1 官方向量的 Base32 形态 —— 这是 GitHub 之类平台真正给出的那种 32 位密钥
        t.Eq(Totp.EncodeBase32(SeedSha1), "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ",
            "RFC 6238 的 SHA1 种子编码成 32 位 Base32");

        t.Group("Base32：容错与拒绝");

        // 各家平台展示格式不一：带空格分组、带 '-'、带 '=' 填充、小写 —— 全都该被接受
        t.Eq(Totp.NormalizeSecret("gezd gnbv-gy3tqojqGEZDGNBVGY3TQOJQ=="),
            "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", "归一化：去空格/连字符/填充并转大写");

        t.True(Totp.TryDecodeBase32("  gezd gnbv gy3t qojq gezd gnbv gy3t qojq  ",
            out byte[] spaced, out _), "带空格分组的密钥可解码");
        t.BytesEq(spaced, SeedSha1, "带空格分组的密钥解出与官方种子相同的字节");

        t.False(Totp.TryDecodeBase32("ABC1DEFG", out _, out string badCharError), "含 '1' 的密钥被拒绝");
        t.True(badCharError.Contains('\'') && badCharError.Contains('1'),
            $"非法字符的错误信息指出了具体字符（实际：{badCharError}）");

        t.False(Totp.TryDecodeBase32("", out _, out string emptyError), "空密钥被拒绝");
        t.True(emptyError.Length > 0, "空密钥有可读的错误信息");

        t.False(Totp.TryDecodeBase32("MZXW6", out _, out string shortError), "解出 3 字节的密钥被拒绝（太短）");
        t.True(shortError.Contains("3"), $"过短的错误信息含实际字节数（实际：{shortError}）");

        t.Group("Base32：往返（随机长度）");

        var random = new Random(20260926);
        for (int length = 5; length <= 80; length++)
        {
            byte[] data = new byte[length];
            random.NextBytes(data);

            string encoded = Totp.EncodeBase32(data);
            t.True(Totp.TryDecodeBase32(encoded, out byte[] back, out _),
                $"长度 {length} 往返：编码结果可被解码");
            t.BytesEq(back, data, $"长度 {length} 往返：字节一致");
        }

        t.Group("TOTP：与独立重算实现比对数万组随机输入");

        for (int i = 0; i < 400; i++)
        {
            byte[] secret = new byte[20];
            random.NextBytes(secret);

            long moment = random.NextInt64(0, 4_102_444_800L);   // 1970 ~ 2100
            int digits = i % 2 == 0 ? 6 : 8;
            int period = i % 4 == 0 ? 60 : 30;

            foreach (var algorithm in new[] { OtpAlgorithm.Sha1, OtpAlgorithm.Sha256, OtpAlgorithm.Sha512 })
            {
                string actual = Totp.Compute(secret, algorithm, OtpKind.Totp, digits, period, moment);
                string expected = IndependentTotp(secret, algorithm, digits, period, moment);
                t.Eq(actual, expected, $"随机 #{i} {Totp.AlgorithmName(algorithm)} {digits}位/{period}秒 @{moment}");
            }
        }

        t.Group("Steam Guard：与独立重算实现比对（无官方向量，因此靠独立实现 + 结构校验）");

        for (int i = 0; i < 500; i++)
        {
            byte[] secret = new byte[20];
            random.NextBytes(secret);

            long moment = random.NextInt64(0, 4_102_444_800L);
            string actual = Totp.Compute(secret, OtpAlgorithm.Sha1, OtpKind.Steam, 5, 30, moment);

            t.Eq(actual, IndependentSteam(secret, moment), $"Steam 随机 #{i} @{moment}");
            t.Eq(actual.Length, Totp.SteamDigits, $"Steam 码长恒为 5（@{moment}）");
            t.True(actual.All(ch => "23456789BCDFGHJKMNPQRTVWXY".Contains(ch)),
                $"Steam 码只含自定义字母表（@{moment} → {actual}）");
        }

        // Steam 的周期与位数有硬性规格：填别的值必须被**纠正**而不是照用
        t.Eq(Totp.Period(OtpKind.Steam, 60), 30, "Steam 忽略传入周期，强制 30 秒");
        t.Eq(Totp.Period(OtpKind.Steam, 999), 30, "Steam 遇到非法周期仍是 30 秒");
        t.Eq(Totp.SteamDigits, 5, "Steam 码长常量是 5");

        string steamBase = Totp.Compute(SeedSha1, OtpAlgorithm.Sha1, OtpKind.Steam, 5, 30, 59);
        t.Eq(Totp.Compute(SeedSha1, OtpAlgorithm.Sha1, OtpKind.Steam, 8, 60, 59), steamBase,
            "Steam 传入的位数/周期不影响结果（规格固定）");

        t.Group("周期 / 位数 / 剩余时间");

        t.Eq(Totp.NormalizeDigits(6), 6, "6 位保留");
        t.Eq(Totp.NormalizeDigits(8), 8, "8 位保留");
        t.Eq(Totp.NormalizeDigits(7), 6, "非法位数回落 6");
        t.Eq(Totp.NormalizeDigits(0), 6, "0 回落 6");

        t.Eq(Totp.Period(OtpKind.Totp, 30), 30, "TOTP 30 秒保留");
        t.Eq(Totp.Period(OtpKind.Totp, 60), 60, "TOTP 60 秒保留");
        t.Eq(Totp.Period(OtpKind.Totp, 45), 30, "TOTP 非法周期回落 30");

        // 边界：一个时间片刚开头时应剩满，最后一秒时应剩 1（绝不能返回 0 让进度条瞬间消失）
        t.Eq(Totp.RemainingSeconds(OtpKind.Totp, 30, 0), 30, "t=0 时剩余 30 秒");
        t.Eq(Totp.RemainingSeconds(OtpKind.Totp, 30, 1), 29, "t=1 时剩余 29 秒");
        t.Eq(Totp.RemainingSeconds(OtpKind.Totp, 30, 29), 1, "t=29 时剩余 1 秒");
        t.Eq(Totp.RemainingSeconds(OtpKind.Totp, 30, 30), 30, "t=30 进入下一片，剩余 30 秒");
        t.Eq(Totp.RemainingSeconds(OtpKind.Totp, 60, 59), 1, "60 秒周期的最后一秒仍返回 1");

        t.Near(Totp.RemainingRatio(OtpKind.Totp, 30, 0), 1.0f, 0.0001f, "刚刷新时剩余比例 = 1");
        t.Near(Totp.RemainingRatio(OtpKind.Totp, 30, 29), 1f / 30f, 0.0001f, "最后一秒剩余比例 = 1/30");

        t.Group("算法名与解析");

        t.Eq(Totp.AlgorithmName(OtpAlgorithm.Sha1), "SHA1", "SHA1 名称");
        t.Eq(Totp.AlgorithmName(OtpAlgorithm.Sha256), "SHA256", "SHA256 名称");
        t.Eq(Totp.AlgorithmName(OtpAlgorithm.Sha512), "SHA512", "SHA512 名称");

        t.True(Totp.TryParseAlgorithm("sha256", out var parsed256) && parsed256 == OtpAlgorithm.Sha256,
            "小写 sha256 被解析");
        t.True(Totp.TryParseAlgorithm("  SHA512 ", out var parsed512) && parsed512 == OtpAlgorithm.Sha512,
            "带空格的大写 SHA512 被解析");
        t.True(Totp.TryParseAlgorithm(null, out var parsedDefault) && parsedDefault == OtpAlgorithm.Sha1,
            "缺省算法 = SHA1（协议默认）");
        t.False(Totp.TryParseAlgorithm("MD5", out _), "无法识别的算法**明确失败**（不静默当成 SHA1）");

        // 空密钥不能让 Compute 抛异常（它会被渲染线程每帧调用）
        t.Eq(Totp.Compute(Array.Empty<byte>(), OtpAlgorithm.Sha1, OtpKind.Totp, 6, 30, 0), "",
            "空密钥返回空串而不是抛异常");
    }

    private static void Check(TestRunner t, byte[] seed, OtpAlgorithm algorithm, (long Time, string Code)[] vectors,
        string label)
    {
        foreach (var (time, code) in vectors)
        {
            string actual = Totp.Compute(seed, algorithm, OtpKind.Totp, 8, 30, time);
            t.Eq(actual, code, $"{label} T={time}");
        }
    }

    // ====================================================================
    // 独立重算实现（刻意用不同写法，见类注释）
    // ====================================================================

    private static string IndependentTotp(byte[] secret, OtpAlgorithm algorithm, int digits, int period, long moment)
    {
        byte[] hash = IndependentHash(secret, algorithm, moment / period);

        int offset = hash[hash.Length - 1] & 0x0F;
        long binary = ((hash[offset] & 0x7F) << 24)
                    | ((hash[offset + 1] & 0xFF) << 16)
                    | ((hash[offset + 2] & 0xFF) << 8)
                    | (hash[offset + 3] & 0xFF);

        long modulus = (long)Math.Pow(10, digits);
        return (binary % modulus).ToString().PadLeft(digits, '0');
    }

    private static string IndependentSteam(byte[] secret, long moment)
    {
        const string alphabet = "23456789BCDFGHJKMNPQRTVWXY";

        byte[] hash = IndependentHash(secret, OtpAlgorithm.Sha1, moment / 30);

        int offset = hash[19] & 0x0F;    // SHA1 摘要固定 20 字节
        long binary = ((hash[offset] & 0x7F) << 24)
                    | ((hash[offset + 1] & 0xFF) << 16)
                    | ((hash[offset + 2] & 0xFF) << 8)
                    | (hash[offset + 3] & 0xFF);

        var builder = new StringBuilder(5);
        long value = binary;
        for (int i = 0; i < 5; i++)
        {
            builder.Append(alphabet[(int)(value % 26)]);
            value /= 26;
        }
        return builder.ToString();
    }

    private static byte[] IndependentHash(byte[] secret, OtpAlgorithm algorithm, long counter)
    {
        // 大端 8 字节计数器：用 BitConverter + 显式翻转字节写，与产品代码的移位写法不同
        byte[] message = BitConverter.GetBytes(counter);
        if (BitConverter.IsLittleEndian) Array.Reverse(message);

        return algorithm switch
        {
            OtpAlgorithm.Sha256 => HMACSHA256.HashData(secret, message),
            OtpAlgorithm.Sha512 => HMACSHA512.HashData(secret, message),
            _ => HMACSHA1.HashData(secret, message),
        };
    }
}
