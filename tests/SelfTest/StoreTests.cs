using System.Text;
using System.Text.Json;

namespace Nps2FA.SelfTest;

/// <summary>
/// 存储层的端到端验证 —— **真的读写磁盘**，只把数据目录换成了临时目录
/// （通过 <see cref="PluginPaths.DataDirEnvVar"/>，见 <c>Program.Main</c>）。
///
/// ★ 这一组是「用户最怕的那件事」的防线 ★
/// 「换设备 / 重装系统后密钥还在不在」和「保存到一半断电会不会全丢」这两条，
/// 只有真的走一遍文件系统才谈得上验证过。所以这里的每一步都是
/// 「写盘 → 重新 new 一个 AccountStore → 从磁盘读回来 → 逐字段比对」，
/// 而不是在同一份内存对象上自说自话。
/// </summary>
internal static class StoreTests
{
    public static void Run(TestRunner t, string dataDir)
    {
        t.Group("数据位置：必须落在指定的（临时）目录，而不是用户的真实数据目录");

        t.Eq(PluginPaths.Folder, dataDir, "数据目录 = 环境变量指定的临时目录");
        t.Eq(Path.GetDirectoryName(PluginPaths.VaultFile), dataDir, "密钥库文件在数据目录下");
        t.Eq(Path.GetFileName(PluginPaths.VaultFile), "2fa.vault", "密钥库文件名固定");
        t.Eq(Path.GetFileName(PluginPaths.KeyFile), "2fa.key", "主密钥文件名固定");
        t.Eq(Path.GetExtension(PluginPaths.VaultFile), ".vault",
            "密钥库不用 .json/.txt 后缀（① 一眼看出不能双击打开；② 宿主的影子拷贝白名单不含它）");
        t.True(PluginPaths.DescribeLocation().Contains(dataDir), "位置说明里含真实目录");

        t.Group("全新用户：空密钥库");

        var empty = new AccountStore();
        empty.Load();
        t.Eq(empty.State, VaultState.Empty, "状态 = 还没有密钥库");
        t.Eq(empty.Count, 0, "账户数 = 0");
        t.True(empty.Status.Length > 0, "有一句给用户看的说明");
        t.False(File.Exists(PluginPaths.VaultFile), "此时还没有产生文件（不该为了空库写一个空文件）");
        t.True(empty.DescribeForDiagnostics().Length > 0, "诊断文本可生成");

        t.Group("保存两条记录 → 从磁盘读回");

        var github = new TwoFactorAccount
        {
            Alias = "公司 GitHub",
            Issuer = "GitHub",
            Name = "alice@example.com",
            Secret = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ",
            Algorithm = OtpAlgorithm.Sha1,
            Digits = 6,
            Period = 30,
        };

        var steam = new TwoFactorAccount
        {
            Alias = "Steam 小号",
            Issuer = "Steam",
            Name = "alice_steam",
            Secret = "MZXW6YTBOI======",
            Kind = OtpKind.Steam,
            // 刻意填错的规格：Steam 必须被纠正成 5 位 / 30 秒 / SHA1
            Digits = 6,
            Period = 60,
            Algorithm = OtpAlgorithm.Sha512,
        };

        var prefs = new PluginPrefs
        {
            IslandShowCode = false,
            MaskCodes = true,
            NotifyOnCopy = false,
            SelectedAccountId = github.Id,
        };

        // 记录不是凭空造的：面板里加完一条就已经有 Id 了（ApplyDraft 会 Normalize）。
        // 这里补上是为了让「记住上次选中」这条偏好能被真的断言。
        github.Id = Guid.NewGuid().ToString("N");
        steam.Id = Guid.NewGuid().ToString("N");
        prefs.SelectedAccountId = github.Id;

        var writer = new AccountStore();
        writer.Load();
        t.True(writer.Commit(new[] { github, steam }, prefs, out string commitError),
            $"保存成功（错误：{commitError}）");
        t.True(File.Exists(PluginPaths.VaultFile), "密钥库文件已生成");
        t.True(File.Exists(PluginPaths.KeyFile), "主密钥文件已生成");
        t.False(File.Exists(PluginPaths.VaultBackupFile), "第一次保存没有上一版，因此没有 .bak");
        t.Eq(writer.Count, 2, "内存里现在是 2 条");

        byte[] firstVaultBytes = File.ReadAllBytes(PluginPaths.VaultFile);
        t.True(VaultCrypto.LooksLikeVault(firstVaultBytes), "落盘的是本插件的密钥库格式（不是裸 JSON）");

        // ---- 换一个实例从磁盘读回（模拟「下次启动」）----
        var reader = new AccountStore();
        reader.Load();
        t.Eq(reader.State, VaultState.Ready, $"状态 = 可用（说明：{reader.Status}）");
        t.Eq(reader.Count, 2, "从磁盘读回 2 条");

        var reloaded = reader.Snapshot();
        t.Eq(reloaded.Length, 2, "快照长度 = 2");
        t.Eq(reloaded[0].Alias, "公司 GitHub", "第 1 条别名（中文）一致");
        t.Eq(reloaded[0].Issuer, "GitHub", "第 1 条平台一致");
        t.Eq(reloaded[0].Name, "alice@example.com", "第 1 条账号一致");
        t.Eq(reloaded[0].Secret, "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", "第 1 条密钥一致");
        t.Eq(reloaded[0].Algorithm, OtpAlgorithm.Sha1, "第 1 条算法一致");
        t.Eq(reloaded[0].Digits, 6, "第 1 条位数一致");
        t.Eq(reloaded[0].Period, 30, "第 1 条周期一致");
        t.Eq(reloaded[0].Kind, OtpKind.Totp, "第 1 条类型一致");
        t.True(reloaded[0].Id.Length > 0, "第 1 条被补上了 Id");
        t.True(reloaded[0].CreatedUtc > 0, "第 1 条被补上了创建时间");

        t.Eq(reloaded[1].Alias, "Steam 小号", "第 2 条别名一致");
        t.Eq(reloaded[1].Kind, OtpKind.Steam, "第 2 条类型 = Steam");
        t.Eq(reloaded[1].Digits, Totp.SteamDigits, "第 2 条的 6 位被纠正成 5 位");
        t.Eq(reloaded[1].Period, Totp.SteamPeriod, "第 2 条的 60 秒被纠正成 30 秒");
        t.Eq(reloaded[1].Algorithm, OtpAlgorithm.Sha1, "第 2 条的 SHA512 被纠正成 SHA1");
        t.Eq(reloaded[1].Secret, "MZXW6YTBOI", "第 2 条密钥的 '=' 填充被去掉");

        // 顺序必须保持（列表是用户自己排的）
        t.Eq(reloaded[0].Issuer, "GitHub", "读取后第 1 条仍是 GitHub（顺序被保持）");

        // ---- 偏好也要一起回来 ----
        var reloadedPrefs = reader.PrefsSnapshot();
        t.False(reloadedPrefs.IslandShowCode, "偏好：岛内不直接显示验证码");
        t.True(reloadedPrefs.MaskCodes, "偏好：隐私遮码开启");
        t.False(reloadedPrefs.NotifyOnCopy, "偏好：复制后不提醒");
        t.Eq(reloadedPrefs.SelectedAccountId, github.Id, "偏好：上次选中的账户被记住");

        t.Group("落盘数据的内部形态：枚举按**名字**存，不是按数字");

        // ★ 为什么这条重要 ★ 枚举按数字存的话，将来往 OtpAlgorithm 中间插入一个成员，
        //   旧文件里的 "1" 就会被解释成另一种算法 —— 用户的验证码会静默算错。
        //   这里把密文真的解开来看一眼，确认存的是名字。
        t.True(DpapiBox.TryUnprotect(File.ReadAllBytes(PluginPaths.KeyFile), out byte[] masterKey, out _),
            "主密钥可解包（证明它就是 DPAPI 绑当前账户）");
        t.Eq(masterKey.Length, VaultCrypto.KeySize, "主密钥 32 字节");
        t.True(VaultCrypto.TryOpen(firstVaultBytes, masterKey, out byte[] plaintext, out _), "用主密钥可打开密钥库");

        string json = Encoding.UTF8.GetString(plaintext);
        t.True(json.Contains("\"Kind\":\"Steam\""), $"枚举存的是名字（Kind）：{Excerpt(json, "Kind")}");
        t.True(json.Contains("\"Algorithm\":\"Sha1\""), $"枚举存的是名字（Algorithm）：{Excerpt(json, "Algorithm")}");
        t.True(json.Contains("\"Schema\":1"), "文档里带 schema 版本号（将来加字段时旧版本能降级而不是判损坏）");

        // 逐字段解析比「字符串里找一找」可靠：System.Text.Json 默认会把中文转成 \uXXXX 转义，
        // 用 Contains("公司 GitHub") 去判会得到假失败，而那种失败没有任何意义。
        using (var document = JsonDocument.Parse(json))
        {
            var root = document.RootElement;
            t.Eq(root.GetProperty("Schema").GetInt32(), 1, "解析出的 Schema = 1");
            t.Eq(root.GetProperty("Prefs").GetProperty("MaskCodes").GetBoolean(), true,
                "解析出的偏好 MaskCodes = true");

            var accounts = root.GetProperty("Accounts");
            t.Eq(accounts.GetArrayLength(), 2, "解析出的账户数 = 2");
            t.Eq(accounts[0].GetProperty("Alias").GetString(), "公司 GitHub", "解析出的别名（中文）一致");
            t.Eq(accounts[0].GetProperty("Secret").GetString(), "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ",
                "解析出的密钥一致");
            t.Eq(accounts[1].GetProperty("Kind").GetString(), "Steam", "枚举以字符串形式存储");
            t.Eq(accounts[1].GetProperty("CreatedUtc").GetInt64() > 0, true, "创建时间被补上");
        }

        t.Group("第二次保存：留下滚动备份");

        var second = writer.Snapshot();
        second[0].Alias = "公司 GitHub（改过）";
        t.True(writer.Commit(second, writer.PrefsSnapshot(), out string secondError),
            $"第二次保存成功（错误：{secondError}）");
        t.True(File.Exists(PluginPaths.VaultBackupFile), "第二次保存留下了 .bak");

        byte[] backupBytes = File.ReadAllBytes(PluginPaths.VaultBackupFile);
        t.BytesEq(backupBytes, firstVaultBytes, ".bak 就是上一版的内容（可回滚）");

        byte[] secondVaultBytes = File.ReadAllBytes(PluginPaths.VaultFile);
        t.False(secondVaultBytes.AsSpan().SequenceEqual(firstVaultBytes), "新的密钥库内容与上一版不同");

        t.False(File.Exists(PluginPaths.VaultFile + ".tmp"), "临时文件已被清理（没有留下 .tmp 垃圾）");
        t.False(File.Exists(PluginPaths.VaultBackupFile + ".tmp"), "备份的临时文件也被清理了");

        var afterSecond = new AccountStore();
        afterSecond.Load();
        t.Eq(afterSecond.Snapshot()[0].Alias, "公司 GitHub（改过）", "读回的是最新一版");

        t.Group("损坏与丢失：三种「需要人工处理」的状态");

        // ① 密钥文件被删（换机/重装后常见：只剩 .vault）→ 绝不能顺手生成新密钥
        string keyPath = PluginPaths.KeyFile;
        byte[] savedKey = File.ReadAllBytes(keyPath);
        File.Delete(keyPath);

        var missingKey = new AccountStore();
        missingKey.Load();
        t.Eq(missingKey.State, VaultState.MissingKey, "密钥文件丢失 → 状态 = MissingKey");
        t.True(missingKey.Status.Contains("导入备份"), $"说明里给出了下一步（实际：{missingKey.Status}）");
        t.False(File.Exists(keyPath), "**没有**顺手生成一把新密钥把库彻底毁掉");

        File.WriteAllBytes(keyPath, savedKey);   // 复原

        // ② 密钥文件内容被破坏（等同换了 Windows 账户）
        File.WriteAllBytes(keyPath, VaultCrypto.RandomBytes(64));
        var badKey = new AccountStore();
        badKey.Load();
        t.Eq(badKey.State, VaultState.MissingKey, "密钥文件不可解 → 状态 = MissingKey");
        t.True(badKey.Status.Contains("导入备份"), $"说明里给出了下一步（实际：{badKey.Status}）");

        File.WriteAllBytes(keyPath, savedKey);

        // ③ 密钥库本身被改坏 → Damaged，且**不删不改**原文件（用户还能自己去找回）
        byte[] savedVault = File.ReadAllBytes(PluginPaths.VaultFile);
        byte[] tamperedVault = (byte[])savedVault.Clone();
        tamperedVault[VaultCrypto.HeaderSize + 3] ^= 0x40;
        File.WriteAllBytes(PluginPaths.VaultFile, tamperedVault);

        var damaged = new AccountStore();
        damaged.Load();
        t.Eq(damaged.State, VaultState.Damaged, "被改动的密钥库 → 状态 = Damaged");
        t.True(damaged.Status.Length > 0, "有可读的说明");
        t.True(File.Exists(PluginPaths.VaultFile), "损坏的文件被保留（绝不擅自删除用户数据）");
        t.BytesEq(File.ReadAllBytes(PluginPaths.VaultFile), tamperedVault, "损坏的文件内容一个字节都没被我们改动");

        // ④ 头部都不认识的文件（例如用户把别的文件改名成 2fa.vault）
        File.WriteAllBytes(PluginPaths.VaultFile, Encoding.UTF8.GetBytes("{\"Accounts\":[]}"));
        var notOurFile = new AccountStore();
        notOurFile.Load();
        t.Eq(notOurFile.State, VaultState.Damaged, "不是本插件的文件 → Damaged");
        t.True(notOurFile.Status.Contains("无法识别"), $"说明指出是「无法识别」（实际：{notOurFile.Status}）");

        // ---- 用 .bak 回滚 ----
        File.Copy(PluginPaths.VaultBackupFile, PluginPaths.VaultFile, overwrite: true);
        byte[] vaultV1Bytes = File.ReadAllBytes(PluginPaths.VaultFile);
        var rolledBack = new AccountStore();
        rolledBack.Load();
        t.Eq(rolledBack.State, VaultState.Ready, "用 .bak 覆盖后恢复可用");
        t.Eq(rolledBack.Count, 2, "回滚后仍是 2 条");
        t.Eq(rolledBack.Snapshot()[0].Alias, "公司 GitHub", "回滚到了上一版的别名");

        t.Group("导出 / 导入备份：跨设备的唯一通路");

        string backupPath = Path.Combine(dataDir, "export", "my-2fa-backup.npsbk");
        const string passphrase = "Transfer-Me-2026!";

        t.False(rolledBack.ExportBackup(backupPath, "short", out string shortPassError),
            "口令太短时导出被拒绝（备份会离开本机，短口令撑不住离线暴力破解）");
        t.True(shortPassError.Contains("口令"), $"拒绝理由提到口令（实际：{shortPassError}）");
        t.False(File.Exists(backupPath), "被拒绝时没有产生文件");

        t.True(rolledBack.ExportBackup(backupPath, passphrase, out string exportError),
            $"导出成功（错误：{exportError}）");
        t.True(File.Exists(backupPath), "备份文件已生成");

        byte[] backupFile = File.ReadAllBytes(backupPath);
        t.True(VaultCrypto.LooksLikeVault(backupFile), "备份用的是同一种容器格式（一个格式，少一处出错的地方）");
        t.True(VaultCrypto.TryReadHeader(backupFile, out var backupHeader, out _), "备份头部可读");
        t.Eq(backupHeader.Mode, VaultKeyMode.Passphrase, "备份是口令模式（不是 DPAPI —— 否则换机器打不开）");
        t.Eq(backupHeader.Iterations, (uint)VaultCrypto.DefaultIterations, "备份里记下了 PBKDF2 迭代次数");
        t.False(ContainsBytes(backupFile, Encoding.UTF8.GetBytes("公司 GitHub")), "备份里的别名不是明文");

        t.Group("模拟新设备：把备份放到数据目录，看它能不能自己认出来");

        // 真实的「换设备」动作就是把曾经导出的 .npsbk 拷过去、改成密钥库的文件名。
        // 这一步必须表现为「需要口令」，而不是「文件损坏」—— 后者会让用户以为备份没救。
        byte[] vaultBeforeMigration = File.ReadAllBytes(PluginPaths.VaultFile);
        byte[] keyBeforeMigration = File.ReadAllBytes(PluginPaths.KeyFile);
        File.Copy(backupPath, PluginPaths.VaultFile, overwrite: true);

        var newDevice = new AccountStore();
        newDevice.Load();
        t.Eq(newDevice.State, VaultState.NeedPassphrase,
            $"口令备份被认出来是「需要口令」（实际：{newDevice.State} / {newDevice.Status}）");
        t.True(newDevice.Status.Contains("口令"), $"说明里要求输入口令（实际：{newDevice.Status}）");
        t.Eq(newDevice.Count, 0, "还没解锁时账户列表是空的（不泄露任何东西）");

        t.False(newDevice.UnlockWithPassphrase("wrong-passphrase", out string unlockError),
            "错误口令解锁失败");
        t.True(unlockError.Length > 0, "错误口令有可读提示");
        t.Eq(newDevice.State, VaultState.NeedPassphrase, "失败后状态不变（还能再试）");
        t.Eq(newDevice.Count, 0, "失败后依然没有数据");

        t.True(newDevice.UnlockWithPassphrase(passphrase, out string unlockOkError),
            $"正确口令解锁成功（错误：{unlockOkError}）");
        t.Eq(newDevice.State, VaultState.Ready, "解锁后状态 = 可用");
        t.Eq(newDevice.Count, 2, "解锁后拿到全部 2 条");
        t.Eq(newDevice.Snapshot()[1].Kind, OtpKind.Steam, "Steam 那条的类型也完好");
        t.Eq(newDevice.Snapshot()[0].Secret, "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", "密钥完好");

        byte[] migratedBytes = File.ReadAllBytes(PluginPaths.VaultFile);
        t.True(VaultCrypto.TryReadHeader(migratedBytes, out var migratedHeader, out _), "转存后的密钥库头部可读");
        t.Eq(migratedHeader.Mode, VaultKeyMode.DpapiWrapped, "转存后的模式 = DPAPI（本机自动解锁）");

        // ★ 这一条是最关键的回归 ★
        //   解锁时转存用的是一把**新派生**的密钥；如果它没被写进 2fa.key，
        //   下一次启动就会拿着旧密钥去开新库 —— 用户看到「文件损坏」，而数据其实完好无损。
        var afterUnlock = new AccountStore();
        afterUnlock.Load();
        t.Eq(afterUnlock.State, VaultState.Ready,
            $"重新打开时不再需要口令、也不报损坏（实际：{afterUnlock.State} / {afterUnlock.Status}）");
        t.Eq(afterUnlock.Count, 2, "重新打开后数据完好");
        t.Eq(afterUnlock.Snapshot()[0].Alias, "公司 GitHub", "重新打开后别名完好");

        // 恢复成迁移前的状态，后面的用例继续在这个基础上做。
        // ⚠️ 主密钥也要一起恢复 —— 解锁流程会用派生密钥覆写 2fa.key，
        //    只恢复 .vault 会得到「库和钥匙不配对」，那是另一回事了。
        File.WriteAllBytes(PluginPaths.VaultFile, vaultBeforeMigration);
        File.WriteAllBytes(PluginPaths.KeyFile, keyBeforeMigration);
        var restored = new AccountStore();
        restored.Load();
        t.Eq(restored.State, VaultState.Ready, "恢复现场成功");
        t.Eq(restored.Count, 2, "恢复现场后仍是 2 条");

        t.Group("导入备份：合并而非覆盖，且重复项被跳过");

        var target = new AccountStore();
        target.Load();
        t.Eq(target.Count, 2, "目标库已有 2 条");

        t.False(target.ImportBackup(backupPath, "wrong", out string importWrongError, out _, out _),
            "错误口令导入失败");
        t.True(importWrongError.Length > 0, "错误口令有可读提示");

        t.True(target.ImportBackup(backupPath, passphrase, out string importError, out int added1, out int skipped1),
            $"导入成功（错误：{importError}）");
        t.Eq(added1, 0, "完全重复的备份：新增 0 条");
        t.Eq(skipped1, 2, "完全重复的备份：跳过 2 条（不会把同一批记录叠加两遍）");
        t.Eq(target.Count, 2, "导入后总数仍是 2（合并语义）");

        // 造一份「有 1 条新记录」的备份：改掉密钥让去重键不同
        var extra = new TwoFactorAccount
        {
            Alias = "微软 工作",
            Issuer = "Microsoft",
            Name = "bob@contoso.com",
            Secret = "MZXW6YTBOI======",
        };
        var exporter = new AccountStore();
        exporter.Load();
        t.True(exporter.Commit(new[] { extra }, new PluginPrefs(), out _), "另造一份含 1 条记录的库");
        string extraBackupPath = Path.Combine(dataDir, "export", "extra.npsbk");
        t.True(exporter.ExportBackup(extraBackupPath, passphrase, out _), "导出这份库");

        t.True(target.ImportBackup(extraBackupPath, passphrase, out _, out int added2, out int skipped2),
            "导入另一份备份");
        t.Eq(added2, 1, "新增 1 条");
        t.Eq(skipped2, 0, "没有重复项");
        t.Eq(target.Count, 3, "合并后共 3 条");

        var merged = new AccountStore();
        merged.Load();
        t.Eq(merged.Count, 3, "合并结果已落盘（重新打开仍是 3 条）");

        t.False(string.IsNullOrEmpty(merged.Snapshot().First(a => a.Issuer == "Microsoft").Id),
            "合并进来的记录也有 Id");

        t.Group("导入：文件不存在 / 非法文件的处理");

        t.False(target.ImportBackup(Path.Combine(dataDir, "no-such-file.npsbk"), passphrase, out string noFileError, out _, out _),
            "不存在的备份文件被拒绝");
        t.True(noFileError.Contains("不存在"), $"理由说明文件不存在（实际：{noFileError}）");

        string junkPath = Path.Combine(dataDir, "junk.npsbk");
        File.WriteAllText(junkPath, "这不是备份文件");
        t.False(target.ImportBackup(junkPath, passphrase, out string junkError, out _, out _), "非法文件被拒绝");
        t.True(junkError.Length > 0, "非法文件有可读提示");

        t.Group("偏好：RememberSelected 与就地修改");

        var prefStore = new AccountStore();
        prefStore.Load();
        string someId = prefStore.Snapshot()[0].Id;
        prefStore.RememberSelected(someId);
        t.Eq(prefStore.PrefsSnapshot().SelectedAccountId, someId, "选中的账户被记住");
        t.Eq(prefStore.Find(someId)?.Id, someId, "按 Id 能取到该条");
        t.True(prefStore.Find("no-such-id") is null, "取不存在的 Id 返回 null 而不是抛异常");
        t.True(prefStore.Find(null) is null, "null Id 返回 null");
        t.True(prefStore.Find("") is null, "空 Id 返回 null");

        // 快照必须是深拷贝：渲染线程拿到的东西不能被后续修改影响
        var snapshotA = prefStore.Snapshot();
        snapshotA[0].Alias = "被外部改掉了";
        t.NotEq(prefStore.Snapshot()[0].Alias, "被外部改掉了", "快照是深拷贝（改快照不影响内部状态）");
        t.NotEq(prefStore.Snapshot()[0].Secret, "被外部改掉了", "密钥同样不受影响");

        t.Group("记录自身的派生显示值与校验");

        var named = new TwoFactorAccount { Alias = "我的备注", Issuer = "GitHub", Name = "alice" };
        t.Eq(named.Title, "我的备注", "有别名时标题 = 别名");
        named.Alias = "";
        t.Eq(named.Title, "GitHub", "没别名时标题 = 平台");
        named.Issuer = "";
        t.Eq(named.Title, "alice", "只有账号时标题 = 账号");
        named.Name = "";
        t.Eq(named.Title, "未命名", "什么都没有时标题 = 未命名（绝不给用户一个空白的列表项）");

        var described = new TwoFactorAccount { Digits = 6, Period = 30, Algorithm = OtpAlgorithm.Sha256 };
        t.Eq(described.DescribeAlgorithm(), "6 位 / 30 秒 / SHA256", "算法摘要（TOTP）");
        described.Kind = OtpKind.Steam;
        t.Eq(described.DescribeAlgorithm(), "Steam Guard · 5 位 / 30 秒", "算法摘要（Steam）");

        var valid = new TwoFactorAccount { Secret = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ" };
        t.Eq(valid.Validate(), "", "合法密钥校验通过");
        var invalid = new TwoFactorAccount { Secret = "ABC1" };
        t.True(invalid.Validate().Length > 0, "非法密钥校验失败并给出原因");
        t.True(new TwoFactorAccount().Validate().Length > 0, "空密钥校验失败");

        // 去重键：同平台 + 同账号 + 同密钥视为同一条
        var dedupeA = new TwoFactorAccount { Issuer = "GitHub", Name = "Alice", Secret = "AAAA" };
        var dedupeB = new TwoFactorAccount { Issuer = "github", Name = "alice", Secret = "AAAA" };
        t.Eq(dedupeA.DedupeKey, dedupeB.DedupeKey, "去重键对大小写不敏感");
        t.NotEq(dedupeA.DedupeKey, new TwoFactorAccount { Issuer = "GitHub", Name = "bob", Secret = "AAAA" }.DedupeKey,
            "账号不同则去重键不同");

        // 算不出码时返回空串（而不是抛异常 —— 它会被渲染线程每帧调用）
        t.Eq(new TwoFactorAccount { Secret = "!!!" }.CodeAt(59), "", "非法密钥算码返回空串");
        t.NoThrow(() => new TwoFactorAccount().CodeAt(59), "空记录算码不抛异常");
    }

    private static string Excerpt(string json, string key)
    {
        int index = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
        if (index < 0 || index + 40 > json.Length) return "(未找到)";
        return json.Substring(index, 40);
    }

    private static bool ContainsBytes(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
        => needle.Length > 0 && haystack.IndexOf(needle) >= 0;
}
