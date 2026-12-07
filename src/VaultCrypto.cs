using System.Security.Cryptography;
using System.Text;

namespace Nps2FA;

/// <summary>
/// 密钥库文件的**密钥来源**。同一个容器格式支持两种模式，靠头部一个字段区分。
///
/// <para>
/// <b>为什么需要两种</b>：用户的要求里有一对相反的诉求 ——
/// 「加密并换特殊格式防止用户自行打开」和「防止换设备/系统丢失密钥造成不必要的麻烦」。
/// 更强的本地保护 = 更强的设备绑定 = 换机必失效；只靠口令 = 可以迁移但要输口令。
/// 一刀切必然牺牲一头，所以分两条通道：
/// </para>
/// <list type="bullet">
///   <item><see cref="DpapiWrapped"/> —— <b>日常使用</b>。文件里的密文由一把 32 字节随机主密钥加密，
///         而主密钥本身用 DPAPI 包装后存在隔壁（<c>2fa.key</c>）。同一台机器、同一个 Windows 账户
///         下打开插件**不需要输入任何口令**；把文件拷到别处则解不开。</item>
///   <item><see cref="Passphrase"/> —— <b>导出备份 / 换设备</b>。主密钥由用户口令经
///         PBKDF2-HMAC-SHA256 派生，导出的单个文件是自包含的：换电脑、重装系统后
///         只要还记得口令就能完整恢复全部密钥。</item>
/// </list>
/// </summary>
internal enum VaultKeyMode : ushort
{
    /// <summary>密钥来自 DPAPI 包装的随机主密钥（本地自动解锁）。</summary>
    DpapiWrapped = 0,

    /// <summary>密钥来自用户口令的 PBKDF2 派生（自包含，可跨设备）。</summary>
    Passphrase = 1,
}

/// <summary>密钥库文件的头部（解密之前就能读到的部分）。</summary>
internal readonly struct VaultHeader
{
    public VaultKeyMode Mode { get; init; }
    public ushort Version { get; init; }
    public uint Iterations { get; init; }
    public byte[] Salt { get; init; }
    /// <summary>密文长度（不含头部）。</summary>
    public int CipherLength { get; init; }
}

/// <summary>
/// 密钥库的**加密容器** —— 自描述的二进制格式，绝不是一个能双击打开的 JSON。
///
/// <pre>
/// 偏移  长度  内容
///   0     8   魔数 "NPS2FAVT"（ASCII）
///   8     2   格式版本（小端，当前 1）
///  10     2   密钥来源模式（见 VaultKeyMode）
///  12     4   PBKDF2 迭代次数（模式 0 时写 0，仅作记录）
///  16    16   KDF 盐
///  32    12   AES-GCM 随机数（nonce）
///  44    16   AES-GCM 认证标签
///  60     N   密文（AES-256-GCM）
/// </pre>
///
/// ── 几个刻意的设计 ──────────────────────────────────────────────────────
/// <list type="bullet">
///   <item><b>AES-256-GCM 而不是 CBC</b>：GCM 自带认证，任何 1 bit 篡改（含头部）都会在解密时
///         被检出并抛异常，不需要再自己拼 HMAC，也不会出现「填充预言」这类问题。</item>
///   <item><b>头部前 32 字节作为 AAD</b>：把魔数、版本、模式、迭代次数、盐都绑进认证范围。
///         否则攻击者可以把模式字段从 Passphrase 改成 DpapiWrapped 来做模式混淆，或篡改迭代次数。</item>
///   <item><b>每次写入都换新盐与新 nonce</b>：GCM 的 nonce 复用会直接泄露明文异或值，
///         所以在同一把密钥下**任何一次重新加密都必须换 nonce** —— 本实现由 <see cref="Seal"/> 保证。</item>
///   <item><b>头部自带版本与模式</b>：将来换算法 / 换 KDF 时，旧文件仍能被识别并按旧规则打开，
///         而不是变成一句「文件损坏」。</item>
/// </list>
/// </summary>
internal static class VaultCrypto
{
    /// <summary>8 字节魔数。选它是因为在任何文本编辑器里都是一串明显不是文本的乱码，用户不会误以为能手工编辑。</summary>
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("NPS2FAVT");

    public const ushort CurrentVersion = 1;

    public const int MagicSize = 8;
    public const int SaltSize = 16;
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int KeySize = 32;

    /// <summary>头部总长（含魔数、版本、模式、迭代次数、盐、nonce、tag）。</summary>
    public const int HeaderSize = 60;

    /// <summary>
    /// AAD 覆盖的头部前缀长度：魔数 + 版本 + 模式 + 迭代次数 + 盐 = 32 字节。
    /// （nonce 与 tag 由 GCM 自身保证完整性，不需要再进 AAD。）
    /// </summary>
    private const int AadSize = 32;

    /// <summary>PBKDF2 默认迭代次数。2026 年的机器上约 0.1~0.2 秒，肉眼可接受、离线爆破成本足够高。</summary>
    public const int DefaultIterations = 210_000;

    /// <summary>接受的最低迭代次数（防止被手改成 1 从而形同虚设）。</summary>
    public const int MinIterations = 50_000;

    /// <summary>短于这个长度的口令直接拒绝 —— 备份文件是要离开本机的，口令必须撑得住一次离线爆破。</summary>
    public const int MinPassphraseLength = 8;

    // ====================================================================
    // 随机数
    // ====================================================================

    public static byte[] RandomBytes(int count)
    {
        var buffer = new byte[count];
        RandomNumberGenerator.Fill(buffer);
        return buffer;
    }

    // ====================================================================
    // 口令派生
    // ====================================================================

    /// <summary>
    /// 由口令派生 32 字节密钥（PBKDF2-HMAC-SHA256）。
    /// <paramref name="iterations"/> 传 0 时用默认值 —— 解密时必须传文件头里记下的那个值，
    /// 否则同一口令会派生出不同的密钥。
    /// </summary>
    public static byte[] DeriveKey(string passphrase, byte[] salt, uint iterations)
    {
        uint rounds = iterations == 0 ? DefaultIterations : NormalizeIterations(iterations);
        return Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase ?? ""),
            salt,
            (int)rounds,
            HashAlgorithmName.SHA256,
            KeySize);
    }

    /// <summary>把迭代次数夹进合法区间（上下限都防呆）。</summary>
    public static uint NormalizeIterations(uint iterations)
        => iterations < MinIterations ? (uint)DefaultIterations : Math.Min(iterations, 5_000_000u);

    // ====================================================================
    // 密封 / 打开
    // ====================================================================

    /// <summary>
    /// 把明文密封成完整的文件字节（头部 + 密文）。
    ///
    /// <paramref name="salt"/> 传 null 时自动生成一个随机盐。**每次调用都会生成全新的 nonce**，
    /// 这是 GCM 的硬性要求，不可省略、不可复用。
    /// </summary>
    public static byte[] Seal(byte[] plaintext, byte[] key, VaultKeyMode mode, uint iterations, byte[]? salt = null)
    {
        if (key.Length != KeySize)
            throw new ArgumentException($"密钥必须是 {KeySize} 字节，实际 {key.Length} 字节", nameof(key));

        salt ??= RandomBytes(SaltSize);
        if (salt.Length != SaltSize)
            throw new ArgumentException($"盐必须是 {SaltSize} 字节", nameof(salt));

        uint storedIterations = mode == VaultKeyMode.Passphrase ? NormalizeIterations(iterations) : 0u;
        var nonce = RandomBytes(NonceSize);

        var file = new byte[HeaderSize + plaintext.Length];
        WriteHeader(file, mode, storedIterations, salt, nonce);

        var cipher = new byte[plaintext.Length];
        var tag = new byte[TagSize];
        using (var aes = new AesGcm(key, TagSize))
        {
            aes.Encrypt(nonce, plaintext, cipher, tag, file.AsSpan(0, AadSize).ToArray());
        }

        tag.CopyTo(file, HeaderSize - TagSize);
        cipher.CopyTo(file, HeaderSize);
        return file;
    }

    /// <summary>
    /// 读出头部。**只做格式校验，不做任何解密** —— 界面需要在知道口令之前就先判断
    /// 「这个文件是不是我们的、是哪种模式」，才能给出正确的提示。
    /// </summary>
    public static bool TryReadHeader(ReadOnlySpan<byte> file, out VaultHeader header, out string error)
    {
        header = default;
        error = "";

        if (file.Length < HeaderSize)
        {
            error = $"文件太短（{file.Length} 字节，至少需要 {HeaderSize} 字节）";
            return false;
        }

        for (int i = 0; i < MagicSize; i++)
        {
            if (file[i] != Magic[i])
            {
                error = "不是本插件的密钥库文件（文件头标识不匹配）";
                return false;
            }
        }

        ushort version = ReadUInt16(file, 8);
        if (version != CurrentVersion)
        {
            error = $"密钥库格式版本为 {version}，本插件只认识 {CurrentVersion}（可能来自更新版本的插件）";
            return false;
        }

        ushort rawMode = ReadUInt16(file, 10);
        if (rawMode != (ushort)VaultKeyMode.DpapiWrapped && rawMode != (ushort)VaultKeyMode.Passphrase)
        {
            error = $"密钥来源模式字段非法（{rawMode}）";
            return false;
        }

        header = new VaultHeader
        {
            Version = version,
            Mode = (VaultKeyMode)rawMode,
            Iterations = ReadUInt32(file, 12),
            Salt = file.Slice(16, SaltSize).ToArray(),
            CipherLength = file.Length - HeaderSize,
        };
        return true;
    }

    /// <summary>
    /// 用给定的密钥打开文件。<b>任何 1 bit 篡改都会在这里失败</b>（GCM 认证失败），
    /// 包括对头部字段的篡改 —— 因为头部前 32 字节在 AAD 里。
    /// </summary>
    public static bool TryOpen(ReadOnlySpan<byte> file, byte[] key, out byte[] plaintext, out string error)
    {
        plaintext = Array.Empty<byte>();

        if (!TryReadHeader(file, out var header, out error)) return false;

        if (key.Length != KeySize)
        {
            error = $"密钥长度非法（{key.Length} 字节）";
            return false;
        }

        var nonce = file.Slice(32, NonceSize).ToArray();
        var tag = file.Slice(44, TagSize).ToArray();
        var cipher = file.Slice(HeaderSize).ToArray();
        var output = new byte[cipher.Length];

        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, cipher, tag, output, file.Slice(0, AadSize).ToArray());
        }
        catch (CryptographicException)
        {
            // 两种原因共用这条异常：密钥不对（口令错 / 换了账户），或文件被改过。
            // 不区分是有意的 —— 区分开等于告诉攻击者「密钥对了只是数据坏了」。
            error = header.Mode == VaultKeyMode.Passphrase
                ? "解密失败：口令不正确，或文件已被修改"
                : "解密失败：密钥不匹配（可能是换了 Windows 账户），或文件已被修改";
            return false;
        }
        catch (Exception ex)
        {
            error = $"解密异常：{ex.Message}";
            return false;
        }

        plaintext = output;
        return true;
    }

    /// <summary>只判断「这个文件是不是本插件的密钥库」（用于界面上的友好提示，不做解密）。</summary>
    public static bool LooksLikeVault(ReadOnlySpan<byte> file)
    {
        if (file.Length < MagicSize) return false;
        for (int i = 0; i < MagicSize; i++)
            if (file[i] != Magic[i]) return false;
        return true;
    }

    /// <summary>模式的中文说明（界面 / 日志用，保证与真正生效的模式同源）。</summary>
    public static string DescribeMode(VaultKeyMode mode)
        => mode == VaultKeyMode.Passphrase ? "口令备份（可跨设备）" : "本机自动解锁（DPAPI 绑定当前账户）";

    // ====================================================================
    // 内部工具
    // ====================================================================

    private static void WriteHeader(byte[] file, VaultKeyMode mode, uint iterations, byte[] salt, byte[] nonce)
    {
        Magic.CopyTo(file, 0);
        WriteUInt16(file, 8, CurrentVersion);
        WriteUInt16(file, 10, (ushort)mode);
        WriteUInt32(file, 12, iterations);
        salt.CopyTo(file, 16);
        nonce.CopyTo(file, 32);
        // 44..60 是认证标签，由 Seal 在加密完成后回填
    }

    private static void WriteUInt16(byte[] buffer, int offset, ushort value)
    {
        buffer[offset] = (byte)(value & 0xFF);
        buffer[offset + 1] = (byte)(value >> 8);
    }

    private static void WriteUInt32(byte[] buffer, int offset, uint value)
    {
        for (int i = 0; i < 4; i++) buffer[offset + i] = (byte)(value >> (8 * i));
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> buffer, int offset)
        => (ushort)(buffer[offset] | (buffer[offset + 1] << 8));

    private static uint ReadUInt32(ReadOnlySpan<byte> buffer, int offset)
        => (uint)(buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16) | (buffer[offset + 3] << 24));
}
