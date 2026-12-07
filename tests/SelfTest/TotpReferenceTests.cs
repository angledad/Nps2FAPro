namespace Nps2FA.SelfTest;

/// <summary>
/// 「验证码到底对不对」—— 与**独立参照实现**交叉验证。
///
/// ── 为什么自家跑通 RFC 向量还不够 ────────────────────────────────────────
/// <c>TotpTests</c> 已经逐条跑了 RFC 6238 附录 B 的官方向量，但那些向量有一个共同点：
/// 种子都是 ASCII <c>"1234567890…"</c>，时间点也全是「整秒的整数」。而用户真正会遇到的是
/// 「**从 GitHub 页面上复制下来的那 32 位 Base32 串**」—— 它走的正是我们自己的
/// <see cref="Totp.TryDecodeBase32"/>（位缓冲 + 移位那套），而官方向量对这条路径的覆盖是间接的。
/// 更要紧的是：一份实现自己跑通自己的测试，只能证明**自洽**。要证明「与 Google Authenticator
/// 算出来的码一样」，必须换一套**写法完全不同的实现**去算同一批答案。
///
/// ── 这批期望值是怎么来的 ────────────────────────────────────────────────
/// 由 <c>.workbuddy/tmp/totp_reference.py</c> 生成 —— 一份不依赖任何第三方库的 Python 实现：
/// 它把 Base32 解成**整串二进制位串再切片**（插件是「位缓冲 + 移位」），TOTP 部分用
/// <c>hmac</c> + <c>struct.unpack("&gt;I")</c> + <c>&amp; 0x7FFFFFFF</c> 动态截断。
/// 该脚本在输出下表**之前先自证**：用 RFC 6238 附录 B 的官方向量
/// （SHA1 / SHA256 / SHA512 各 6 个时间点，含 20000000000 这种跨 32 位计数器的点）
/// 逐条断言 —— 全部通过才继续打印。所以下表的数字来自一个**已被官方标准验证过的独立实现**。
///
/// ── 表里的密钥为什么长这样 ──────────────────────────────────────────────
/// <c>MFRGGZDFMZTWQ2LKNNWG23TPOBYXE43U</c> 是典型的 32 位无填充 Base32（GitHub 就是给这种），
/// 另外几条是**同一条密钥**用真实世界里各路平台/教程的写法写出来的：小写、四位一组加空格、
/// 连字符分组、下划线分组。它们必须算出**完全相同**的码 —— 否则用户从别的 App 导出的密钥
/// 一粘进来就会「验证码永远不对」，而且完全看不出原因。
/// </summary>
internal static class TotpReferenceTests
{
    /// <summary>参照实现使用的时间点（覆盖小值、跨 32 位计数器、以及 2025 年附近的真实时刻）。</summary>
    internal static readonly long[] Times =
    {
        59L, 1111111109L, 1111111111L, 1234567890L, 2000000000L, 1758800000L, 1758800031L, 1893456000L,
    };

    /// <summary>
    /// GitHub 风格的 32 位 Base32 密钥 —— 后面几组用例（配置面板的端到端）也拿它当样本，
    /// 所以放成 <c>internal</c> 而不是各处再抄一份（抄出来的那份迟早与这份不一致）。
    /// </summary>
    internal const string GitHubSecret = "MFRGGZDFMZTWQ2LKNNWG23TPOBYXE43U";

    /// <summary>GitHub 风格密钥的 8 个参照答案（6 位 / 30 秒 / SHA1）。</summary>
    internal static readonly string[] GitHubSecretCodes =
    {
        "241063", "466905", "080672", "702849", "278167", "333751", "291145", "762579",
    };

    public static void Run(TestRunner t)
    {
        t.Group("验证码：与独立参照实现交叉验证（另一套写法算出的同一批答案）");

        // ---- ① 同一批时间点，6 位 / 30 秒 / SHA1 ----
        Check(t, "GitHub 风格 32 位密钥", "MFRGGZDFMZTWQ2LKNNWG23TPOBYXE43U",
            6, 30, OtpAlgorithm.Sha1, GitHubSecretCodes);

        // ---- ② 同一条密钥的四种「现实写法」必须给出同一批答案 ----
        //    这是「用户按平台页面上的样子粘进来」这条路径的守门断言。
        foreach (var (note, raw) in new[]
                 {
                     ("小写 + 四位一组空格", "mfrg gzdf mztw q2lk nnwg 23tp obyx e43u"),
                     ("大写 + 连字符分组", "MFRG-GZDF-MZTW-Q2LK-NNWG-23TP-OBYX-E43U"),
                     ("小写 + 下划线分组", "mfrg_gzdf_mztw_q2lk_nnwg_23tp_obyx_e43u"),
                     ("分组 + 首尾空白", "  MFRG GZDF MZTW Q2LK NNWG 23TP OBYX E43U  "),
                 })
        {
            Check(t, note, raw, 6, 30, OtpAlgorithm.Sha1, GitHubSecretCodes);
        }

        // ---- ③ 其它规格：60 秒周期 / 8 位码长 / SHA256 / SHA512 ----
        Check(t, "60 秒周期", "MFRGGZDFMZTWQ2LKNNWG23TPOBYXE43U", 6, 60, OtpAlgorithm.Sha1, new[]
        {
            "953265", "840664", "840664", "710220", "546978", "073530", "073530", "218271",
        });

        Check(t, "8 位码长", "MFRGGZDFMZTWQ2LKNNWG23TPOBYXE43U", 8, 30, OtpAlgorithm.Sha1, new[]
        {
            "64241063", "16466905", "06080672", "12702849", "77278167", "88333751", "76291145", "91762579",
        });

        Check(t, "SHA256", "MFRGGZDFMZTWQ2LKNNWG23TPOBYXE43U", 8, 30, OtpAlgorithm.Sha256, new[]
        {
            "34418780", "09786413", "45687137", "49730100", "84999466", "44003828", "35284196", "87240801",
        });

        Check(t, "SHA512", "MFRGGZDFMZTWQ2LKNNWG23TPOBYXE43U", 8, 30, OtpAlgorithm.Sha512, new[]
        {
            "84529287", "73417826", "00509680", "62818899", "40305884", "56453398", "97839939", "15599353",
        });

        // ---- ④ 与 RFC 6238 官方向量的第二个种子（16 位密钥）----
        //    GitHub 之外还有大量平台给的是 16 位密钥（Google 的演示密钥就是），
        //    单独钉一条，避免「只对 32 位密钥正确」。
        Check(t, "Google 演示密钥（16 位）", "JBSWY3DPEHPK3PXP", 6, 30, OtpAlgorithm.Sha1, new[]
        {
            "996554", "071271", "358462", "742275", "890699", "280820", "709974", "098407",
        });

        // ---- ⑤ 分组显示的码必须能被平台接受 ----
        //    岛上与提醒里显示的是分过组的「123 456」；平台侧只认连续的 6 位。
        //    这一条钉住「显示用分组、复制用原文」这个分工没有被改坏。
        t.Group("验证码：显示格式与可提交格式的分工");
        t.Eq(IslandDraw.FormatCode("123456", OtpKind.Totp), "123 456",
            "岛上 / 提醒里显示的是分过组的码（便于人眼核对）");
        t.Eq(IslandDraw.FormatCode("12345678", OtpKind.Totp), "1234 5678", "8 位码按 4+4 分组");
        t.Eq(IslandDraw.FormatCode("23456", OtpKind.Steam), "23456", "Steam 的 5 位码不分段");

        // 「点一行复制到的必须是能直接提交的原文」：复制走的是 CodeAt 的原始返回值（不带空格），
        // 显示才走 FormatCode。这里用同一批参照答案反证一次。
        var account = MakeAccount("MFRGGZDFMZTWQ2LKNNWG23TPOBYXE43U");
        t.Eq(account.CodeAt(1758800000L), GitHubSecretCodes[5],
            "存进账户对象之后算出的码与参照实现一致（复制给用户的就应该是它，不带空格）");
        t.False(account.CodeAt(1758800000L).Contains(' '),
            "复制出去的码里没有空格（有的平台会把空格当非法字符直接拒绝）");
    }

    /// <summary>造一条 GitHub 风格的账户（走与生产完全相同的归一化路径）。</summary>
    private static TwoFactorAccount MakeAccount(string secret)
    {
        var account = new TwoFactorAccount { Secret = secret };
        account.Normalize();
        return account;
    }

    /// <summary>把一条参照向量的 8 个时间点逐条比一遍。</summary>
    private static void Check(TestRunner t, string note, string secret, int digits, int period,
        OtpAlgorithm algorithm, string[] expected)
    {
        t.Eq(expected.Length, Times.Length, $"参照向量「{note}」的答案个数与时间点个数一致（防止改时间表时漏改答案）");

        bool decoded = Totp.TryDecodeBase32(secret, out byte[] key, out string error);
        t.True(decoded, $"参照向量「{note}」的密钥能被插件解码（{error}）");
        if (!decoded) return;

        for (int i = 0; i < Times.Length && i < expected.Length; i++)
        {
            string got = Totp.Compute(key, algorithm, OtpKind.Totp, digits, period, Times[i]);
            t.Eq(got, expected[i], $"独立参照：「{note}」@ t={Times[i]}");
        }
    }
}
