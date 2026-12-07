using System.Text;

namespace Nps2FA;

/// <summary>
/// <c>otpauth://</c> 链接解析结果。
/// </summary>
internal sealed class OtpAuthParseResult
{
    public bool Ok { get; init; }
    public string Error { get; init; } = "";

    public OtpKind Kind { get; init; } = OtpKind.Totp;
    public string Issuer { get; init; } = "";
    public string Account { get; init; } = "";
    public string Secret { get; init; } = "";
    public OtpAlgorithm Algorithm { get; init; } = OtpAlgorithm.Sha1;
    public int Digits { get; init; } = 6;
    public int Period { get; init; } = 30;

    /// <summary>给用户看的一句话摘要（「已识别：GitHub · 账号 xxx · 6 位 / 30 秒」）。</summary>
    public string Describe()
    {
        string platform = string.IsNullOrEmpty(Issuer) ? "（未标注平台）" : Issuer;
        string who = string.IsNullOrEmpty(Account) ? "" : $" · {Account}";
        string digits = Kind == OtpKind.Steam ? "Steam 5 位" : $"{Digits} 位";
        return $"已识别：{platform}{who} · {digits} / {Period} 秒 / {Totp.AlgorithmName(Algorithm)}";
    }
}

/// <summary>
/// <c>otpauth://</c> 链接的解析与生成。
///
/// ── 为什么必须支持它（而不是只让用户手填密钥）────────────────────────────
/// 用户在平台网站上看到的「设置二次验证」页面，除了显示一长串密钥，通常还有一个二维码。
/// 那个二维码里装的就是这个链接 —— 用户扫不了码（因为我们在窗口里），但可以**复制链接文本**。
/// 该链接一次性带全了平台名、账号、算法、位数、周期，比让用户对着二维码旁边的密钥手输可靠得多
/// （手输 32 位 Base32 串错一位，结果就是「验证码永远不对」且完全看不出原因）。
///
/// ── 为什么不借 <c>System.Web.HttpUtility</c> ─────────────────────────────
/// 百分号解码只有二十行，而引入它会把「这个插件能不能在精简运行时上加载」变成一个额外变量。
/// 自己写一份还能顺带把语义定死：<c>+</c> 当作空格（与浏览器一致）、<c>%</c> 后面不是两位十六进制
/// 时**原样保留**而不是抛异常（用户从某些界面复制出来的链接确实可能带坏字节，
/// 那种情况下宁可把字符透传下去，也不该让整次粘贴失败）。
/// </summary>
internal static class OtpAuthUri
{
    /// <summary>链接前缀（大小写不敏感；有的工具会写成 <c>OTPAUTH://</c>）。</summary>
    private const string Scheme = "otpauth://";

    /// <summary>Google Authenticator 的批量导出协议前缀 —— 单独识别出来是为了给一句有用的提示。</summary>
    private const string MigrationScheme = "otpauth-migration://";

    /// <summary>严格 UTF-8 解码器（遇到非法序列抛异常，由调用方决定怎么降级，见 <see cref="FlushPercentBytes"/>）。</summary>
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>判断一段文本看起来像不像 otpauth 链接（用来决定「粘贴到密钥框时要不要自动解析」）。</summary>
    public static bool LooksLikeOtpAuth(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string trimmed = text.Trim();
        return trimmed.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith(MigrationScheme, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>解析链接。任何一步失败都返回 <c>Ok = false</c> + 一句能照做的错误信息。</summary>
    public static OtpAuthParseResult Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Fail("链接为空");

        string text = raw.Trim();

        if (text.StartsWith(MigrationScheme, StringComparison.OrdinalIgnoreCase))
            return Fail("这是 Google Authenticator 的批量导出链接（otpauth-migration://），本插件不支持该批量格式；"
                        + "请在原 App 里逐个查看并复制单独的 otpauth:// 链接或密钥");

        if (!text.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
            return Fail("不是 otpauth:// 链接");

        string rest = text[Scheme.Length..];

        int slash = rest.IndexOf('/');
        if (slash <= 0)
            return Fail("链接格式不对：缺少「类型/标签」部分");

        string type = rest[..slash].Trim().ToLowerInvariant();
        string tail = rest[(slash + 1)..];

        OtpKind kind;
        switch (type)
        {
            case "totp": kind = OtpKind.Totp; break;
            case "steam": kind = OtpKind.Steam; break;
            case "hotp":
                return Fail("这是基于计数器的 HOTP（otpauth://hotp/…），本插件只支持基于时间的 TOTP；"
                            + "绝大多数平台（GitHub / Google / 微软…）用的都是 TOTP，请确认你复制的是哪一条");
            default:
                return Fail($"不支持的链接类型「{type}」（只支持 totp / steam）");
        }

        int question = tail.IndexOf('?');
        string label = question >= 0 ? tail[..question] : tail;
        string query = question >= 0 ? tail[(question + 1)..] : "";

        var parameters = ParseQuery(query);

        if (!parameters.TryGetValue("secret", out var secret) || string.IsNullOrWhiteSpace(secret))
            return Fail("链接里没有 secret 参数（密钥）");

        secret = Totp.NormalizeSecret(secret);
        if (!Totp.TryDecodeBase32(secret, out _, out string secretError))
            return Fail(secretError);

        // 标签形如 "Issuer:account" 或只有 "account"。按第一个冒号切分（账号里通常不含冒号）。
        label = Decode(label);
        string issuer = parameters.TryGetValue("issuer", out var iss) ? Decode(iss) : "";
        string account = label;

        int colon = label.IndexOf(':');
        if (colon >= 0)
        {
            string labelIssuer = label[..colon].Trim();
            account = label[(colon + 1)..].Trim();
            if (string.IsNullOrEmpty(issuer)) issuer = labelIssuer;
        }

        if (!Totp.TryParseAlgorithm(parameters.TryGetValue("algorithm", out var alg) ? alg : null, out var algorithm))
            return Fail($"不支持的算法「{parameters["algorithm"]}」（只支持 SHA1 / SHA256 / SHA512）");

        int digits = 6;
        if (parameters.TryGetValue("digits", out var digitsText) && !string.IsNullOrWhiteSpace(digitsText))
        {
            if (!int.TryParse(digitsText, out digits) || digits is < 4 or > 10)
                return Fail($"digits 参数非法（{digitsText}）");
        }

        int period = 30;
        if (parameters.TryGetValue("period", out var periodText) && !string.IsNullOrWhiteSpace(periodText))
        {
            if (!int.TryParse(periodText, out period) || period <= 0)
                return Fail($"period 参数非法（{periodText}）");
        }

        if (kind == OtpKind.Steam)
        {
            // Steam 的链接有时写成 otpauth://totp/Steam:xxx?issuer=Steam，靠 issuer 判断；
            // 这里只在显式 steam 类型时强制，避免误判正常的 TOTP。
            digits = Totp.SteamDigits;
            period = Totp.SteamPeriod;
        }
        else
        {
            digits = Totp.NormalizeDigits(digits);
            period = Totp.Period(OtpKind.Totp, period);
        }

        return new OtpAuthParseResult
        {
            Ok = true,
            Kind = kind,
            Issuer = issuer.Trim(),
            Account = account.Trim(),
            Secret = secret,
            Algorithm = algorithm,
            Digits = digits,
            Period = period,
        };
    }

    /// <summary>
    /// 生成链接（自检用：解析 → 生成 → 再解析必须回到同一组参数）。
    /// 生产代码里不提供「复制链接」入口 —— 那会把密钥明文写进剪贴板，等于把保险库的墙拆了。
    /// </summary>
    public static string Build(TwoFactorAccount account)
    {
        string label = string.IsNullOrEmpty(account.Issuer)
            ? Encode(account.Name)
            : $"{Encode(account.Issuer)}:{Encode(account.Name)}";

        var query = new List<string> { "secret=" + account.Secret };
        if (!string.IsNullOrEmpty(account.Issuer)) query.Add("issuer=" + Encode(account.Issuer));
        query.Add("algorithm=" + Totp.AlgorithmName(account.Algorithm));
        query.Add("digits=" + account.Digits);
        query.Add("period=" + account.Period);

        string type = account.Kind == OtpKind.Steam ? "steam" : "totp";
        return $"{Scheme}{type}/{label}?" + string.Join("&", query);
    }

    // ====================================================================
    // 内部工具
    // ====================================================================

    private static OtpAuthParseResult Fail(string message) => new() { Ok = false, Error = message };

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            string key = Decode(pair[..eq]).Trim();
            string value = Decode(pair[(eq + 1)..]);
            // 同名参数只取第一个（重复参数在浏览器场景下语义模糊，取第一个最不意外）
            if (!map.ContainsKey(key)) map[key] = value;
        }
        return map;
    }

    private static string Decode(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";

        // 没有需要解码的字符时直接返回（绝大多数情况），省掉一次 StringBuilder 分配
        if (value.IndexOf('%') < 0 && value.IndexOf('+') < 0) return value;

        var builder = new StringBuilder(value.Length);

        // ★ 为什么要把百分号字节先攒起来、而不是「一个 %XX 就是一个字符」★
        //   百分号编码的是**字节**，不是字符。中文平台给出的链接里 issuer 是 UTF-8 的百分号编码
        //   （%E8%85%BE%E8%AE%AF%E4%BA%91 = 「腾讯云」），逐字节当字符会解成 9 个乱码字符 ——
        //   而「平台名显示成乱码」这种事用户根本无从排查。
        //   所以攒够一段连续字节就按 UTF-8 整体还原一次。
        var pendingBytes = new List<byte>(8);

        for (int i = 0; i < value.Length; i++)
        {
            char ch = value[i];

            if (ch == '%' && i + 2 < value.Length
                && TryHex(value[i + 1], out int high) && TryHex(value[i + 2], out int low))
            {
                pendingBytes.Add((byte)((high << 4) | low));
                i += 2;
                continue;
            }

            // 遇到字面字符：先把攒着的字节还原出来，再接上这个字符
            FlushPercentBytes(pendingBytes, builder);

            // '+' 表示空格（与浏览器 / application-x-www-form-urlencoded 一致）
            builder.Append(ch == '+' ? ' ' : ch);

            // 孤立的 '%' 或坏字节：原样透传，不抛异常（宁可把字符透下去，也不该让整次粘贴失败）
        }

        FlushPercentBytes(pendingBytes, builder);
        return builder.ToString();
    }

    /// <summary>
    /// 把攒下的百分号字节按 UTF-8 还原并追加；不是合法 UTF-8 时退回「逐字节 Latin-1 透传」。
    ///
    /// ★ 为什么退回而不是替换成 U+FFFD ★ 用户可能从某个界面复制出一个字节级损坏的链接，
    /// 这时把原字节如实透传下去，用户还能看出「这里是原来那个字符」，而一律替换成
    /// 「�」会让整段信息不可读，也无法判断到底是哪一位坏了。
    /// </summary>
    private static void FlushPercentBytes(List<byte> pending, StringBuilder builder)
    {
        if (pending.Count == 0) return;

        try
        {
            builder.Append(StrictUtf8.GetString(pending.ToArray()));
        }
        catch (DecoderFallbackException)
        {
            foreach (var b in pending) builder.Append((char)b);
        }

        pending.Clear();
    }

    /// <summary>百分号编码。保留 URL 里安全的字符，其余（含中文、<c>:</c>、<c>@</c>）逐字节编码。</summary>
    private static string Encode(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";

        const string safe = "-_.~";
        var builder = new StringBuilder(value.Length);
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            char ch = (char)b;
            if (char.IsAsciiLetterOrDigit(ch) || safe.IndexOf(ch) >= 0) builder.Append(ch);
            else builder.Append('%').Append(b.ToString("X2"));
        }
        return builder.ToString();
    }

    private static bool TryHex(char ch, out int value)
    {
        if (ch is >= '0' and <= '9') { value = ch - '0'; return true; }
        if (ch is >= 'a' and <= 'f') { value = ch - 'a' + 10; return true; }
        if (ch is >= 'A' and <= 'F') { value = ch - 'A' + 10; return true; }
        value = 0;
        return false;
    }
}
