using System.Text.Json.Serialization;

namespace Nps2FA;

/// <summary>
/// 一条 2FA 记录。
///
/// ── 关于「别名」────────────────────────────────────────────────────────
/// 用户的要求里明确要有「别名（备注）来区分多个 2FA 对应的验证平台」。所以 <see cref="Alias"/>
/// 是**用户自己起的名字**（「公司 GitHub」「小号谷歌」），它优先于平台名与账号显示；
/// 三者都有各自的作用，不互相替代：
/// <list type="bullet">
///   <item><see cref="Alias"/> —— 用户怎么认这条记录（列表与岛内组件优先显示它）；</item>
///   <item><see cref="Issuer"/> —— 平台官方名（GitHub / Google），从 otpauth 链接自动带出；</item>
///   <item><see cref="Name"/> —— 该平台上的账号（邮箱 / 用户名），同平台多账号靠它区分。</item>
/// </list>
///
/// ── 关于密钥的存储形态 ──────────────────────────────────────────────────
/// <see cref="Secret"/> 存的是 **Base32 原文**（已归一化成大写、无空格），不是解码后的字节。
/// 理由有两条：① 用户随时能对照平台页面核对；② 换算法时不必重新解码。
/// 它只会出现在加密后的密钥库里，以及用户自己打开的编辑框里 —— 从不写日志、从不进剪贴板。
/// </summary>
internal sealed class TwoFactorAccount
{
    /// <summary>稳定标识（GUID）。列表选中、拖动排序都靠它，不用下标 —— 下标会随增删而漂移。</summary>
    public string Id { get; set; } = "";

    /// <summary>用户起的别名 / 备注（列表与岛内优先显示）。</summary>
    public string Alias { get; set; } = "";

    /// <summary>平台名（GitHub / Google / Microsoft…）。</summary>
    public string Issuer { get; set; } = "";

    /// <summary>该平台上的账号（邮箱 / 用户名）。</summary>
    public string Name { get; set; } = "";

    /// <summary>该账号对应的登录密码（可选，与密钥一起经 AES-GCM 加密存在本地密钥库中，绝不写日志、不在通知里明文展示）。</summary>
    public string Password { get; set; } = "";

    /// <summary>Base32 共享密钥（已归一化）。</summary>
    public string Secret { get; set; } = "";

    public OtpAlgorithm Algorithm { get; set; } = OtpAlgorithm.Sha1;

    public OtpKind Kind { get; set; } = OtpKind.Totp;

    /// <summary>码长（Steam 固定 5，见 <see cref="Totp.SteamDigits"/>）。</summary>
    public int Digits { get; set; } = 6;

    /// <summary>时间片（秒，Steam 固定 30）。</summary>
    public int Period { get; set; } = 30;

    /// <summary>创建时间（Unix 秒）—— 列表按它做稳定的默认排序。</summary>
    public long CreatedUtc { get; set; }

    // ---- 派生显示值（不序列化：它们是纯计算，存进去只会产生「存的值和算的值不一致」的可能）----

    /// <summary>列表 / 岛内组件显示的主标题：别名优先，其次是平台，再其次是账号。</summary>
    [JsonIgnore]
    public string Title
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Alias)) return Alias.Trim();
            if (!string.IsNullOrWhiteSpace(Issuer)) return Issuer.Trim();
            if (!string.IsNullOrWhiteSpace(Name)) return Name.Trim();
            return "未命名";
        }
    }

    /// <summary>副标题：优先「平台 · 账号」，与主标题重复的部分自动省略。</summary>
    [JsonIgnore]
    public string Subtitle
    {
        get
        {
            string title = Title;
            var parts = new List<string>(2);

            if (!string.IsNullOrWhiteSpace(Issuer) && !string.Equals(Issuer.Trim(), title, StringComparison.Ordinal))
                parts.Add(Issuer.Trim());

            if (!string.IsNullOrWhiteSpace(Name) && !string.Equals(Name.Trim(), title, StringComparison.Ordinal))
                parts.Add(Name.Trim());

            if (parts.Count == 0) return DescribeAlgorithm();
            return string.Join(" · ", parts) + " · " + DescribeAlgorithm();
        }
    }

    /// <summary>「6 位 / 30 秒 / SHA1」这种算法摘要（Steam 单独说明；无密钥时显示「未绑定 2FA」）。</summary>
    public string DescribeAlgorithm()
        => string.IsNullOrWhiteSpace(Secret)
            ? "未绑定 2FA"
            : Kind == OtpKind.Steam
                ? "Steam Guard · 5 位 / 30 秒"
                : $"{Digits} 位 / {Period} 秒 / {Totp.AlgorithmName(Algorithm)}";

    /// <summary>
    /// 校验这条记录能不能用来生成验证码。返回空串表示没问题，否则是给用户看的具体原因。
    ///
    /// 只校验「能不能算出码」这件事 —— 别名/账号可以为空（用户可能就想要一条无备注的记录），
    /// 但密钥必须能被解码。这是「保存前拦住错误」与「不要拿不必要的规则烦用户」之间的分界。
    /// </summary>
    public string Validate()
    {
        if (string.IsNullOrWhiteSpace(Secret)) return "密钥不能为空";
        if (!Totp.TryDecodeBase32(Secret, out _, out string error)) return error;
        return "";
    }

    /// <summary>
    /// 生成该时刻的验证码。任何异常都吞掉并返回空串 ——
    /// 这个方法会被**渲染线程每帧调用**，一次抛异常就会让宿主熔断整个组件/详情页。
    /// 数据错导致算不出码，应当表现为「这一行显示 ———」，而不是整个面板消失。
    /// </summary>
    public string CodeAt(long unixSeconds)
    {
        try
        {
            if (!Totp.TryDecodeBase32(Secret, out var key, out _)) return "";
            return Totp.Compute(key, Algorithm, Kind, Digits, Period, unixSeconds);
        }
        catch
        {
            return "";
        }
    }

    /// <summary>该时刻还剩多少秒换码。</summary>
    public int RemainingSecondsAt(long unixSeconds)
        => Totp.RemainingSeconds(Kind, Period, unixSeconds);

    /// <summary>
    /// 归一化并补齐所有字段。用户输入 / 链接解析之后都过一遍，保证入库的数据是自洽的
    /// （例如：Steam 一定 5 位 30 秒、位数只能是 6 或 8、密钥一定是大写无空格的 Base32）。
    /// </summary>
    public void Normalize()
    {
        if (string.IsNullOrEmpty(Id)) Id = Guid.NewGuid().ToString("N");
        Alias = (Alias ?? "").Trim();
        Issuer = (Issuer ?? "").Trim();
        Name = (Name ?? "").Trim();
        Password = (Password ?? "").Trim();
        Secret = Totp.NormalizeSecret(Secret);

        if (Kind == OtpKind.Steam)
        {
            Digits = Totp.SteamDigits;
            Period = Totp.SteamPeriod;
            Algorithm = OtpAlgorithm.Sha1;   // Steam 只认 SHA1
        }
        else
        {
            Digits = Totp.NormalizeDigits(Digits);
            Period = Totp.Period(OtpKind.Totp, Period);
        }

        if (CreatedUtc <= 0) CreatedUtc = Totp.NowUnixSeconds();
    }

    /// <summary>深拷贝（编辑用草稿，避免用户改了一半就影响到正在显示的列表）。</summary>
    public TwoFactorAccount Clone() => new()
    {
        Id = Id,
        Alias = Alias,
        Issuer = Issuer,
        Name = Name,
        Password = Password,
        Secret = Secret,
        Algorithm = Algorithm,
        Kind = Kind,
        Digits = Digits,
        Period = Period,
        CreatedUtc = CreatedUtc,
    };

    /// <summary>
    /// 去重键：同平台 + 同账号 + 同密钥视为同一条。
    /// 「导入备份」用它避免把同一批记录叠加两遍（用户在原机器与新机器上都点过保存时很容易发生）。
    /// </summary>
    [JsonIgnore]
    public string DedupeKey => $"{Issuer.Trim().ToUpperInvariant()}|{Name.Trim().ToUpperInvariant()}|{Secret}";
}
