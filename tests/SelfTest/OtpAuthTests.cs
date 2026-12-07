using System.Text;

namespace Nps2FA.SelfTest;

/// <summary>
/// <c>otpauth://</c> 链接解析的验证。
///
/// ★ 为什么要为一个「解析器」单开一组 ★
/// 用户添加密钥最可靠的方式就是从平台网页复制那串链接（32 位 Base32 手输错一位，
/// 症状是「验证码永远不对」且完全看不出原因）。所以这条通路一旦解析错了，
/// 用户拿到的是一个**看起来正常、用起来永远失败**的条目 —— 比直接报错难查得多。
/// 因此这里把「正确解出」和「该拒绝时明确拒绝」两类都逐条钉住。
/// </summary>
internal static class OtpAuthTests
{
    /// <summary>GitHub 真实格式的链接（label 是 <c>Issuer:account</c>，账号里的 @ 被百分号编码）。</summary>
    private const string GitHubLink =
        "otpauth://totp/GitHub:alice%40example.com"
        + "?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&issuer=GitHub&algorithm=SHA1&digits=6&period=30";

    public static void Run(TestRunner t)
    {
        t.Group("otpauth：GitHub 格式的链接");

        var github = OtpAuthUri.Parse(GitHubLink);
        t.True(github.Ok, $"解析成功（错误：{github.Error}）");
        t.Eq(github.Kind, OtpKind.Totp, "类型 = TOTP");
        t.Eq(github.Issuer, "GitHub", "平台名 = GitHub");
        t.Eq(github.Account, "alice@example.com", "账号里的 %40 还原成 @");
        t.Eq(github.Secret, "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", "密钥");
        t.Eq(github.Algorithm, OtpAlgorithm.Sha1, "算法 = SHA1");
        t.Eq(github.Digits, 6, "位数 = 6");
        t.Eq(github.Period, 30, "周期 = 30 秒");
        t.True(github.Describe().Contains("GitHub") && github.Describe().Contains("alice@example.com"),
            "摘要里同时出现平台名与账号");

        // 解出来的密钥必须真能算出与官方一致的那种码。
        // ⚠️ 位数要用 8：RFC 6238 附录 B 的向量是 8 位那种；这条链接写的是 6 位，
        //    所以只借它的「密钥 + 算法 + 周期」，位数单独指定。
        t.True(Totp.TryDecodeBase32(github.Secret, out byte[] key, out _), "解出的密钥可解码");
        t.Eq(Totp.Compute(key, github.Algorithm, github.Kind, 8, github.Period, 59),
            "94287082", "用解析出的密钥/算法/周期算 T=59 得 RFC 6238 官方值");
        t.Eq(Totp.Compute(key, github.Algorithm, github.Kind, 6, github.Period, 59),
            "287082", "同一条链接按它自己声明的 6 位算，就是官方值的后 6 位");

        t.Group("otpauth：各种真实变体");

        // ① 大小写不敏感的 scheme（有的工具导出成全大写）
        var upper = OtpAuthUri.Parse(GitHubLink.Replace("otpauth://", "OTPAUTH://"));
        t.True(upper.Ok, "OTPAUTH:// 大写前缀同样可解析");

        // ② label 里带平台名、query 里没有 issuer → 平台名从 label 取
        var fromLabel = OtpAuthUri.Parse(
            "otpauth://totp/Google:bob%40gmail.com?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ");
        t.True(fromLabel.Ok, $"无 issuer 参数时可解析（错误：{fromLabel.Error}）");
        t.Eq(fromLabel.Issuer, "Google", "平台名从 label 的冒号前取到");
        t.Eq(fromLabel.Account, "bob@gmail.com", "账号从 label 的冒号后取到");
        t.Eq(fromLabel.Digits, 6, "缺省位数 = 6");
        t.Eq(fromLabel.Period, 30, "缺省周期 = 30");
        t.Eq(fromLabel.Algorithm, OtpAlgorithm.Sha1, "缺省算法 = SHA1");

        // ③ label 只有账号没有冒号
        var noIssuer = OtpAuthUri.Parse(
            "otpauth://totp/bob%40gmail.com?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ");
        t.Eq(noIssuer.Account, "bob@gmail.com", "label 无冒号时整段都是账号");
        t.Eq(noIssuer.Issuer, "", "label 无冒号且无 issuer 参数时平台名为空");

        // ④ 算法/位数/周期的大小写与取值
        var sha256 = OtpAuthUri.Parse(
            "otpauth://totp/Microsoft:bob?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&algorithm=sha256&digits=8&period=60");
        t.True(sha256.Ok, "sha256 小写可解析");
        t.Eq(sha256.Algorithm, OtpAlgorithm.Sha256, "算法 = SHA256");
        t.Eq(sha256.Digits, 8, "位数 = 8");
        t.Eq(sha256.Period, 60, "周期 = 60 秒");

        // ⑤ Steam 类型（注意 Steam 的规格是硬性的，解析结果必须已经被纠正）
        var steam = OtpAuthUri.Parse(
            "otpauth://steam/Steam:alice?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&digits=6&period=60");
        t.True(steam.Ok, "steam 类型可解析");
        t.Eq(steam.Kind, OtpKind.Steam, "类型 = Steam");
        t.Eq(steam.Digits, Totp.SteamDigits, "Steam 强制 5 位（忽略链接里的 6）");
        t.Eq(steam.Period, Totp.SteamPeriod, "Steam 强制 30 秒（忽略链接里的 60）");

        // ⑥ 带空格分组的密钥（有的平台就这么显示）
        var grouped = OtpAuthUri.Parse(
            "otpauth://totp/ACME:u?secret=gezd gnbv gy3t qojq gezd gnbv gy3t qojq");
        t.True(grouped.Ok, "带空格分组的密钥可解析");
        t.Eq(grouped.Secret, "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", "分组密钥被归一化");

        // ⑦ 平台名与账号里的中文（UTF-8 百分号编码）
        var chinese = OtpAuthUri.Parse(
            "otpauth://totp/%E8%85%BE%E8%AE%AF%E4%BA%91:%E5%B0%8F%E6%98%8E"
            + "?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&issuer=%E8%85%BE%E8%AE%AF%E4%BA%91");
        t.True(chinese.Ok, "含中文的链接可解析");
        t.Eq(chinese.Issuer, "腾讯云", "UTF-8 百分号编码的中文平台名被正确还原");
        t.Eq(chinese.Account, "小明", "UTF-8 百分号编码的中文账号被正确还原");

        // ⑧ '+' 当空格（与浏览器一致）
        var plus = OtpAuthUri.Parse(
            "otpauth://totp/My+Service:alice?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ");
        t.Eq(plus.Issuer, "My Service", "'+' 还原成空格");

        // ⑨ 孤立的 '%' 与坏字节：不能抛异常，且字符要原样透传
        t.NoThrow(() => OtpAuthUri.Parse(
            "otpauth://totp/Bad%Service:alice%zz?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ"),
            "含孤立 % 与坏十六进制的链接不抛异常");
        var bad = OtpAuthUri.Parse(
            "otpauth://totp/Bad%Service:alice%zz?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ");
        t.True(bad.Ok, "坏字节不影响其余字段的解析");
        t.Eq(bad.Issuer, "Bad%Service", "孤立的 % 原样保留（不吞掉、不抛异常）");
        t.Eq(bad.Account, "alice%zz", "坏的 %zz 原样保留");

        // ⑩ 参数名大小写不敏感、重复参数取第一个
        var mixedCase = OtpAuthUri.Parse(
            "otpauth://totp/A:b?SECRET=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&Digits=8");
        t.True(mixedCase.Ok, "参数名大写 SECRET 可识别");
        t.Eq(mixedCase.Digits, 8, "参数名混合大小写 Digits 可识别");

        var duplicate = OtpAuthUri.Parse(
            "otpauth://totp/A:b?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&digits=8&digits=6");
        t.Eq(duplicate.Digits, 8, "重复参数取第一个（不是最后一个）");

        t.Group("otpauth：该拒绝时必须明确拒绝");

        // HOTP：只支持 TOTP，必须说清是哪一种不支持，而不是笼统失败
        var hotp = OtpAuthUri.Parse("otpauth://hotp/A:b?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&counter=1");
        t.False(hotp.Ok, "hotp 被拒绝");
        t.True(hotp.Error.Contains("HOTP"), $"错误信息点明是 HOTP（实际：{hotp.Error}）");

        // Google Authenticator 批量导出：给出可照做的指引
        var migration = OtpAuthUri.Parse("otpauth-migration://offline?data=CjEKCkFjbWU...");
        t.False(migration.Ok, "otpauth-migration:// 被拒绝");
        t.True(migration.Error.Contains("批量"), $"错误信息说明了是批量导出格式（实际：{migration.Error}）");

        t.False(OtpAuthUri.Parse("https://example.com/?secret=ABC").Ok, "非 otpauth 链接被拒绝");
        t.False(OtpAuthUri.Parse("").Ok, "空串被拒绝");
        t.False(OtpAuthUri.Parse(null).Ok, "null 被拒绝");

        var noSlash = OtpAuthUri.Parse("otpauth://totp?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ");
        t.False(noSlash.Ok, "缺「类型/标签」部分的链接被拒绝");
        t.True(noSlash.Error.Contains("格式"), $"给出格式相关的错误（实际：{noSlash.Error}）");

        var noSecret = OtpAuthUri.Parse("otpauth://totp/GitHub:alice?issuer=GitHub");
        t.False(noSecret.Ok, "缺 secret 的链接被拒绝");
        t.True(noSecret.Error.Contains("secret"), $"错误信息点明缺 secret（实际：{noSecret.Error}）");

        var badSecret = OtpAuthUri.Parse("otpauth://totp/A:b?secret=ABC1DEFG");
        t.False(badSecret.Ok, "含非法字符的密钥被拒绝");
        t.True(badSecret.Error.Contains('1'), $"错误信息指出非法字符（实际：{badSecret.Error}）");

        var shortSecret = OtpAuthUri.Parse("otpauth://totp/A:b?secret=MZXW6");
        t.False(shortSecret.Ok, "过短的密钥被拒绝");

        var badAlgorithm = OtpAuthUri.Parse(
            "otpauth://totp/A:b?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&algorithm=MD5");
        t.False(badAlgorithm.Ok, "不支持的算法被拒绝（不静默当作 SHA1）");
        t.True(badAlgorithm.Error.Contains("MD5"), $"错误信息含实际算法名（实际：{badAlgorithm.Error}）");

        var badDigits = OtpAuthUri.Parse(
            "otpauth://totp/A:b?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&digits=99");
        t.False(badDigits.Ok, "越界 digits 被拒绝");

        var badPeriod = OtpAuthUri.Parse(
            "otpauth://totp/A:b?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&period=0");
        t.False(badPeriod.Ok, "非正 period 被拒绝");

        var unknownType = OtpAuthUri.Parse("otpauth://whatever/A:b?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ");
        t.False(unknownType.Ok, "未知类型被拒绝");
        t.True(unknownType.Error.Contains("whatever"), $"错误信息含实际类型（实际：{unknownType.Error}）");

        // 越界的位数虽然被拒绝，但合法范围内的非标准值（如 7）应当被纠成 6 而不是报错
        var sevenDigits = OtpAuthUri.Parse(
            "otpauth://totp/A:b?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&digits=7");
        t.True(sevenDigits.Ok, "digits=7 在协议允许范围内，被接受");
        t.Eq(sevenDigits.Digits, 6, "digits=7 被纠正成 6（避免算出平台无法验证的码）");

        t.Group("otpauth：Build → Parse 往返");

        var account = new TwoFactorAccount
        {
            Issuer = "GitHub",
            Name = "alice@example.com",
            Secret = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ",
            Algorithm = OtpAlgorithm.Sha1,
            Digits = 6,
            Period = 30,
        };
        account.Normalize();

        string built = OtpAuthUri.Build(account);
        var roundTrip = OtpAuthUri.Parse(built);
        t.True(roundTrip.Ok, $"生成的链接可被自己解析（{built}）");
        t.Eq(roundTrip.Issuer, account.Issuer, "往返后平台名一致");
        t.Eq(roundTrip.Account, account.Name, "往返后账号一致");
        t.Eq(roundTrip.Secret, account.Secret, "往返后密钥一致");
        t.Eq(roundTrip.Algorithm, account.Algorithm, "往返后算法一致");
        t.Eq(roundTrip.Digits, account.Digits, "往返后位数一致");
        t.Eq(roundTrip.Period, account.Period, "往返后周期一致");

        // 中文平台 / 中文账号的往返：这是百分号编码最容易出错的地方
        var chineseAccount = new TwoFactorAccount
        {
            Issuer = "腾讯云",
            Name = "小明@公司",
            Secret = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ",
            Digits = 8,
            Period = 60,
            Algorithm = OtpAlgorithm.Sha256,
        };
        chineseAccount.Normalize();

        var chineseTrip = OtpAuthUri.Parse(OtpAuthUri.Build(chineseAccount));
        t.True(chineseTrip.Ok, "中文平台/账号的链接可解析");
        t.Eq(chineseTrip.Issuer, "腾讯云", "往返后中文平台名一致");
        t.Eq(chineseTrip.Account, "小明@公司", "往返后中文账号（含 @）一致");
        t.Eq(chineseTrip.Digits, 8, "往返后 8 位一致");
        t.Eq(chineseTrip.Period, 60, "往返后 60 秒一致");
        t.Eq(chineseTrip.Algorithm, OtpAlgorithm.Sha256, "往返后 SHA256 一致");

        // Steam 的往返
        var steamAccount = new TwoFactorAccount
        {
            Issuer = "Steam",
            Name = "alice",
            Secret = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ",
            Kind = OtpKind.Steam,
        };
        steamAccount.Normalize();
        var steamTrip = OtpAuthUri.Parse(OtpAuthUri.Build(steamAccount));
        t.Eq(steamTrip.Kind, OtpKind.Steam, "往返后仍是 Steam 类型");
        t.Eq(steamTrip.Digits, Totp.SteamDigits, "往返后仍是 5 位");

        t.Group("otpauth：粘贴判据（LooksLikeOtpAuth）");

        t.True(OtpAuthUri.LooksLikeOtpAuth(GitHubLink), "otpauth:// 链接被判为链接");
        t.True(OtpAuthUri.LooksLikeOtpAuth("OTPAUTH://TOTP/A:b?secret=X"), "大写前缀也判为链接");
        t.True(OtpAuthUri.LooksLikeOtpAuth("otpauth-migration://offline?data=X"), "批量导出链接被判为链接");

        // ★ 关键的一条：裸密钥绝不能被当成链接 ★
        //   否则用户往密钥框里粘贴 32 位 Base32 时会走「解析链接」这条错路，报一句莫名其妙的错。
        t.False(OtpAuthUri.LooksLikeOtpAuth("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ"), "裸 Base32 密钥不判为链接");
        t.False(OtpAuthUri.LooksLikeOtpAuth("   "), "空白不判为链接");
        t.False(OtpAuthUri.LooksLikeOtpAuth(null), "null 不判为链接");
        t.False(OtpAuthUri.LooksLikeOtpAuth("https://github.com"), "普通网址不判为链接");

        // 带首尾空白的链接（从网页复制的常见形态）也能识别，并且能解析
        t.True(OtpAuthUri.LooksLikeOtpAuth("  " + GitHubLink + "\r\n"), "带首尾空白/换行的链接仍可识别");
        t.True(OtpAuthUri.Parse("  " + GitHubLink + "\r\n").Ok, "带首尾空白/换行的链接可解析");

        // 编码器本身：非 ASCII 必须逐字节百分号编码（UTF-8），不能漏
        string encoded = OtpAuthUri.Build(chineseAccount);
        t.True(encoded.StartsWith("otpauth://totp/%E8%85%BE%E8%AE%AF%E4%BA%91:", StringComparison.Ordinal),
            $"中文平台名被编码成 UTF-8 百分号形式（实际：{encoded[..Math.Min(60, encoded.Length)]}…）");
        t.True(Encoding.UTF8.GetByteCount(encoded) > 0, "生成的链接是可用的 UTF-8 文本");
    }
}
