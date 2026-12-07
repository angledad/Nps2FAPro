using System.Text;

namespace Nps2FA.SelfTest;

/// <summary>
/// 密钥库容器格式与本地密钥保护的验证。
///
/// ★ 这一组测试要回答的问题只有一个 ★
/// 「用户双击那个 <c>.vault</c> 文件，能不能看出里面存了哪些平台的密钥？」
/// 以及它的反面：「换台机器 / 重装系统之后，数据还在不在、能不能恢复？」
/// 前者的答案是**不能**（GCM 密文 + 任何 1 bit 篡改都会被发现）；
/// 后者靠口令备份这条独立通路保证（见 StoreTests 里的导出/导入往返）。
/// </summary>
internal static class VaultTests
{
    public static void Run(TestRunner t)
    {
        t.Group("保险库容器：密封 → 读头 → 打开");

        byte[] key = VaultCrypto.RandomBytes(VaultCrypto.KeySize);
        byte[] plaintext = Encoding.UTF8.GetBytes(
            """{"Schema":1,"Accounts":[{"Alias":"公司 GitHub","Secret":"GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ"}]}""");

        byte[] sealedFile = VaultCrypto.Seal(plaintext, key, VaultKeyMode.DpapiWrapped, 0);

        t.Eq(sealedFile.Length, VaultCrypto.HeaderSize + plaintext.Length, "总长度 = 头部 + 密文长度");
        t.True(VaultCrypto.LooksLikeVault(sealedFile), "看起来是本插件的密钥库");

        t.True(VaultCrypto.TryReadHeader(sealedFile, out var header, out string headerError),
            $"读出头部（错误：{headerError}）");
        t.Eq(header.Version, VaultCrypto.CurrentVersion, "版本 = 当前版本");
        t.Eq(header.Mode, VaultKeyMode.DpapiWrapped, "模式 = DPAPI（本机自动解锁）");
        t.Eq(header.Iterations, 0u, "DPAPI 模式不记迭代次数（用不到口令派生）");
        t.Eq(header.Salt.Length, VaultCrypto.SaltSize, "盐长度正确");
        t.Eq(header.CipherLength, plaintext.Length, "密文长度 = 明文长度（GCM 是流式加密）");

        t.True(VaultCrypto.TryOpen(sealedFile, key, out byte[] opened, out string openError),
            $"打开成功（错误：{openError}）");
        t.BytesEq(opened, plaintext, "还原出的明文逐字节一致");

        t.Group("保险库容器：密文里绝不能出现明文");

        // ★ 这是「加密并换特殊格式防止用户自行打开」这条需求的可断言证据 ★
        //   用户填的别名/平台/账号/密钥都是中文或 Base32，只要有任何一段以原样出现在文件里，
        //   就说明加密没生效（或某个字段被漏在了头部）。
        //   判据一律在**字节层面**找子串：把二进制转成字符串再找会因为非法 UTF-8 序列被替换而失真。
        t.False(ContainsBytes(sealedFile, Encoding.UTF8.GetBytes("公司 GitHub")), "别名未以明文出现");
        t.False(ContainsBytes(sealedFile, Encoding.UTF8.GetBytes("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ")), "密钥未以明文出现");
        t.False(ContainsBytes(sealedFile, Encoding.UTF8.GetBytes("Secret")), "字段名未以明文出现");
        t.False(ContainsBytes(sealedFile, Encoding.UTF8.GetBytes("Accounts")), "结构名未以明文出现");

        // 其它常见编码也不该出现（防止某个字段被以 UTF-16 / Base64 之类写进去）
        t.False(ContainsBytes(sealedFile, Encoding.Unicode.GetBytes("Secret")), "字段名未以 UTF-16 明文出现");
        t.False(ContainsBytes(sealedFile, Encoding.UTF8.GetBytes(Convert.ToBase64String(plaintext))),
            "明文未以 Base64 形式出现");
        t.True(sealedFile.Length >= VaultCrypto.HeaderSize, "文件不是空的");

        t.Group("保险库容器：任何 1 bit 篡改都必须被发现");

        // 逐段抽查：文件头（魔数/版本/模式/迭代数/盐）、nonce、认证标签、密文首尾
        int[] probes =
        {
            0,                       // 魔数首字节
            VaultCrypto.MagicSize - 1,
            9,                       // 版本号
            11,                      // 模式字段
            13,                      // 迭代次数字段
            16,                      // 盐起始
            20,                      // 盐中段
            30,                      // 盐末尾（AAD 覆盖范围）
            32,                      // nonce 起始
            38,                      // nonce 中段
            43,                      // nonce 末尾
            44,                      // 认证标签起始
            50,                      // 认证标签中段
            59,                      // 认证标签末尾
            VaultCrypto.HeaderSize,  // 密文首字节
            sealedFile.Length - 1,   // 密文末字节
        };

        foreach (int position in probes)
        {
            byte[] tampered = (byte[])sealedFile.Clone();
            tampered[position] ^= 0x01;   // 只翻最不重要的一位

            t.False(VaultCrypto.TryOpen(tampered, key, out _, out string error),
                $"第 {position} 字节翻转 1 bit 后被拒绝");
            t.True(error.Length > 0, $"第 {position} 字节的失败有可读原因");
        }

        // 用错误的密钥也必须失败（换 Windows 账户的情形）
        byte[] wrongKey = VaultCrypto.RandomBytes(VaultCrypto.KeySize);
        t.False(VaultCrypto.TryOpen(sealedFile, wrongKey, out _, out string wrongKeyError), "错误密钥被拒绝");
        t.True(wrongKeyError.Contains("密钥"), $"错误密钥的提示指向密钥（实际：{wrongKeyError}）");

        t.Group("保险库容器：拒绝非法/损坏的输入（而不是抛异常）");

        t.False(VaultCrypto.TryReadHeader(Array.Empty<byte>(), out _, out string emptyError), "空文件被拒绝");
        t.True(emptyError.Contains("太短"), $"空文件的说明提到太短（实际：{emptyError}）");

        t.False(VaultCrypto.TryReadHeader(new byte[VaultCrypto.HeaderSize - 1], out _, out _), "头部不足长度被拒绝");
        t.False(VaultCrypto.LooksLikeVault(Array.Empty<byte>()), "空文件不是密钥库");
        t.False(VaultCrypto.LooksLikeVault(VaultCrypto.RandomBytes(200)),
            "随机数据不是密钥库（即便长度足够）");
        t.False(VaultCrypto.LooksLikeVault(Encoding.UTF8.GetBytes("{\"Accounts\":[]}")), "明文 JSON 不是密钥库");

        // 魔数对但版本/模式非法
        byte[] badVersion = (byte[])sealedFile.Clone();
        badVersion[8] = 99;
        badVersion[9] = 0;
        t.False(VaultCrypto.TryReadHeader(badVersion, out _, out string versionError), "未知版本被拒绝");
        t.True(versionError.Contains("版本"), $"版本错误的说明提到版本（实际：{versionError}）");

        byte[] badMode = (byte[])sealedFile.Clone();
        badMode[10] = 7;
        badMode[11] = 0;
        t.False(VaultCrypto.TryReadHeader(badMode, out _, out string modeError), "非法模式字段被拒绝");
        t.True(modeError.Contains("模式"), $"模式错误的说明提到模式（实际：{modeError}）");

        // 截断到只剩头部：头能读出来，但打开必然失败
        byte[] headerOnly = sealedFile[..VaultCrypto.HeaderSize];
        t.True(VaultCrypto.TryReadHeader(headerOnly, out var truncatedHeader, out _), "只剩头部时头部仍可读");
        t.Eq(truncatedHeader.CipherLength, 0, "截断后密文长度为 0");
        t.False(VaultCrypto.TryOpen(headerOnly, key, out _, out _), "只剩头部时打开失败（标签对不上）");

        t.Group("保险库容器：边界尺寸");

        // 空明文（一个账户都没有的库）也要能往返
        byte[] emptySealed = VaultCrypto.Seal(Array.Empty<byte>(), key, VaultKeyMode.DpapiWrapped, 0);
        t.Eq(emptySealed.Length, VaultCrypto.HeaderSize, "空明文的文件正好一个头部长");
        t.True(VaultCrypto.TryOpen(emptySealed, key, out byte[] emptyOpened, out _), "空明文可打开");
        t.Eq(emptyOpened.Length, 0, "空明文还原成 0 字节");

        // 大一点的内容（几百条账户的规模）
        byte[] large = VaultCrypto.RandomBytes(256 * 1024);
        byte[] largeSealed = VaultCrypto.Seal(large, key, VaultKeyMode.DpapiWrapped, 0);
        t.True(VaultCrypto.TryOpen(largeSealed, key, out byte[] largeOpened, out _), "256KB 明文可打开");
        t.BytesEq(largeOpened, large, "256KB 明文逐字节一致");

        // 密钥长度非法必须**立刻报错**而不是默默生成一个打不开的文件
        t.Throws(() => VaultCrypto.Seal(plaintext, new byte[16], VaultKeyMode.DpapiWrapped, 0),
            "16 字节密钥被拒绝（AES-256 需要 32 字节）");

        t.Group("保险库容器：每次密封都换 nonce（GCM 的硬性要求）");

        byte[] first = VaultCrypto.Seal(plaintext, key, VaultKeyMode.DpapiWrapped, 0);
        byte[] second = VaultCrypto.Seal(plaintext, key, VaultKeyMode.DpapiWrapped, 0);

        t.False(first.AsSpan().SequenceEqual(second), "两次密封的结果不同");
        t.False(first.AsSpan(32, VaultCrypto.NonceSize).SequenceEqual(second.AsSpan(32, VaultCrypto.NonceSize)),
            "两次密封的 nonce 不同（复用 nonce 会直接摧毁 GCM 的安全性）");
        t.False(first.AsSpan(44, VaultCrypto.TagSize).SequenceEqual(second.AsSpan(44, VaultCrypto.TagSize)),
            "两次密封的认证标签不同");
        t.False(first.AsSpan(VaultCrypto.HeaderSize).SequenceEqual(second.AsSpan(VaultCrypto.HeaderSize)),
            "两次密封的密文不同");
        t.BytesEq(first.AsSpan(0, VaultCrypto.MagicSize).ToArray(),
            second.AsSpan(0, VaultCrypto.MagicSize).ToArray(), "但魔数一致（两次都是合法密钥库）");

        t.Group("口令派生（PBKDF2-HMAC-SHA256）");

        t.Eq(VaultCrypto.NormalizeIterations(0), (uint)VaultCrypto.DefaultIterations,
            "0 次迭代被提升为默认值（绝不允许「不迭代」）");
        t.Eq(VaultCrypto.NormalizeIterations(1), (uint)VaultCrypto.DefaultIterations,
            "1 次迭代被提升为默认值");
        t.Eq(VaultCrypto.NormalizeIterations(VaultCrypto.MinIterations), (uint)VaultCrypto.MinIterations,
            "恰好等于下限的值被保留");
        t.Eq(VaultCrypto.NormalizeIterations(9_000_000), 5_000_000u, "超大的迭代次数被夹到上限（防呆）");
        t.True(VaultCrypto.MinIterations >= 50_000, "迭代次数下限足够高（低于此值离线暴力破解代价太小）");
        t.True(VaultCrypto.MinPassphraseLength >= 8, "口令长度下限足够高");

        byte[] salt = VaultCrypto.RandomBytes(VaultCrypto.SaltSize);
        byte[] derived1 = VaultCrypto.DeriveKey("correct horse battery", salt, VaultCrypto.DefaultIterations);
        byte[] derived2 = VaultCrypto.DeriveKey("correct horse battery", salt, VaultCrypto.DefaultIterations);
        t.Eq(derived1.Length, VaultCrypto.KeySize, "派生密钥长度 = 32 字节");
        t.BytesEq(derived1, derived2, "相同口令 + 相同盐 ⇒ 相同的密钥（否则自己都解不开自己的备份）");

        byte[] otherSalt = VaultCrypto.RandomBytes(VaultCrypto.SaltSize);
        byte[] derived3 = VaultCrypto.DeriveKey("correct horse battery", otherSalt, VaultCrypto.DefaultIterations);
        t.False(derived1.AsSpan().SequenceEqual(derived3), "换一个盐 ⇒ 换一个密钥（防彩虹表）");

        byte[] derived4 = VaultCrypto.DeriveKey("correct horse battery!", salt, VaultCrypto.DefaultIterations);
        t.False(derived1.AsSpan().SequenceEqual(derived4), "口令差一个字符 ⇒ 密钥完全不同");

        // 传 0 与传默认值必须等价（否则「解密时忘了传迭代次数」会得到一个打不开的库）
        byte[] derivedZero = VaultCrypto.DeriveKey("correct horse battery", salt, 0);
        t.BytesEq(derivedZero, derived1, "迭代次数传 0 与传默认值等价");

        t.Group("口令模式：完整往返 + 错误口令");

        const string passphrase = "MySecret-Passphrase-2026";
        byte[] passSalt = VaultCrypto.RandomBytes(VaultCrypto.SaltSize);
        uint iterations = VaultCrypto.DefaultIterations;
        byte[] passKey = VaultCrypto.DeriveKey(passphrase, passSalt, iterations);

        byte[] passSealed = VaultCrypto.Seal(plaintext, passKey, VaultKeyMode.Passphrase, iterations, passSalt);

        t.True(VaultCrypto.TryReadHeader(passSealed, out var passHeader, out _), "口令模式头部可读");
        t.Eq(passHeader.Mode, VaultKeyMode.Passphrase, "模式 = 口令备份（可跨设备）");
        t.Eq(passHeader.Iterations, iterations, "迭代次数被记进文件（解密时要用同一个值）");
        t.BytesEq(passHeader.Salt, passSalt, "盐被记进文件");

        t.True(VaultCrypto.TryOpen(passSealed, passKey, out byte[] passOpened, out _), "用同一口令派生的密钥可打开");
        t.BytesEq(passOpened, plaintext, "口令模式还原出的明文一致");

        // 错误口令：必须失败，且提示要指向口令（而不是说文件坏了）
        byte[] wrongPassKey = VaultCrypto.DeriveKey("not-the-passphrase", passSalt, iterations);
        t.False(VaultCrypto.TryOpen(passSealed, wrongPassKey, out _, out string wrongPassError), "错误口令被拒绝");
        t.True(wrongPassError.Contains("口令"), $"错误口令的提示指向口令（实际：{wrongPassError}）");

        // ★ 但绝不可以说出「到底是口令错还是文件坏了」★
        //   区分开等于告诉攻击者「口令对了，只是数据被改了」—— 那就成了一个可用的预言机。
        byte[] tamperedPass = (byte[])passSealed.Clone();
        tamperedPass[VaultCrypto.HeaderSize] ^= 0xFF;
        t.False(VaultCrypto.TryOpen(tamperedPass, passKey, out _, out string tamperedPassError), "篡改的口令库被拒绝");
        t.Eq(tamperedPassError, wrongPassError, "「口令错」与「文件被改」给出**同一句**错误信息");

        t.Group("模式说明");

        string dpapiText = VaultCrypto.DescribeMode(VaultKeyMode.DpapiWrapped);
        string passText = VaultCrypto.DescribeMode(VaultKeyMode.Passphrase);
        t.True(dpapiText.Length > 0, "DPAPI 模式有说明文字");
        t.True(passText.Length > 0, "口令模式有说明文字");
        t.NotEq(dpapiText, passText, "两种模式的说明不同（用户得能分清自己用的是哪种）");
        t.True(passText.Contains("设备"), $"口令模式说明里提到跨设备（实际：{passText}）");

        t.Group("DPAPI：本机免口令解锁");

        byte[] masterKey = VaultCrypto.RandomBytes(VaultCrypto.KeySize);
        t.True(DpapiBox.TryProtect(masterKey, out byte[] protectedBlob, out string protectError),
            $"包装主密钥成功（错误：{protectError}）");
        t.True(protectedBlob.Length > masterKey.Length,
            "包装后的数据比原始密钥长（DPAPI 附加了它自己的头部）");
        t.False(protectedBlob.AsSpan().SequenceEqual(masterKey), "包装结果不等于原始密钥（密钥确实被保护了）");

        t.True(DpapiBox.TryUnprotect(protectedBlob, out byte[] unwrapped, out string unprotectError),
            $"解包成功（错误：{unprotectError}）");
        t.BytesEq(unwrapped, masterKey, "解包后与原始主密钥逐字节一致");

        // 两次包装的结果不同（DPAPI 每次会加新的随机盐），但都能解回同一个密钥
        t.True(DpapiBox.TryProtect(masterKey, out byte[] secondBlob, out _), "第二次包装成功");
        t.False(protectedBlob.AsSpan().SequenceEqual(secondBlob), "两次包装的字节不同（各自带随机盐）");
        t.True(DpapiBox.TryUnprotect(secondBlob, out byte[] secondUnwrapped, out _), "第二次包装也可解包");
        t.BytesEq(secondUnwrapped, masterKey, "第二次解包也是同一个主密钥");

        // 垃圾数据必须被拒绝而不是抛异常
        t.False(DpapiBox.TryUnprotect(Array.Empty<byte>(), out _, out string emptyBlobError), "空数据被拒绝");
        t.True(emptyBlobError.Length > 0, "空数据有可读的错误信息");
        t.False(DpapiBox.TryUnprotect(VaultCrypto.RandomBytes(64), out _, out _), "随机数据被拒绝");
        t.NoThrow(() => DpapiBox.TryUnprotect(VaultCrypto.RandomBytes(4), out _, out _), "极短数据不抛异常");

        // 改一位就解不出来了（DPAPI 自带完整性校验）
        byte[] tamperedBlob = (byte[])protectedBlob.Clone();
        tamperedBlob[^1] ^= 0x01;
        t.False(DpapiBox.TryUnprotect(tamperedBlob, out _, out _), "被改动过的包装数据无法解包");
    }

    /// <summary>在字节层面查找子串（比转成字符串可靠：中文/二进制混排时字符串解码会破坏判据）。</summary>
    private static bool ContainsBytes(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
        => needle.Length > 0 && haystack.IndexOf(needle) >= 0;
}
