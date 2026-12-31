using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nps2FA;

/// <summary>密钥库打开状态。界面按它决定显示什么、以及要不要请用户输口令。</summary>
internal enum VaultState
{
    /// <summary>还没有密钥库文件（新用户 / 已被移除）。保存时会自动创建。</summary>
    Empty,

    /// <summary>已成功解锁，账户可用。</summary>
    Ready,

    /// <summary>密钥库在，但 <c>2fa.key</c> 不见了 —— 本机再也解不开，只能导入备份。</summary>
    MissingKey,

    /// <summary>密钥库来自「导出备份」（口令模式），需要用户输入口令才能解锁。</summary>
    NeedPassphrase,

    /// <summary>文件损坏或不是本插件的文件。</summary>
    Damaged,
}

/// <summary>插件偏好（非敏感，但一起放进加密库，保证「一个文件就是全部状态」）。</summary>
internal sealed class PluginPrefs
{
    /// <summary>岛内组件是否直接显示验证码（关掉只显示别名，更隐蔽）。</summary>
    public bool IslandShowCode { get; set; } = true;

    /// <summary>隐私模式：所有地方显示的验证码用圆点遮盖，点一下才短暂显示。</summary>
    public bool MaskCodes { get; set; }

    /// <summary>复制验证码后是否弹一条灵动岛提醒。</summary>
    public bool NotifyOnCopy { get; set; } = true;

    /// <summary>用户上一次选中的账户（详情页默认高亮它）。</summary>
    public string SelectedAccountId { get; set; } = "";

    /// <summary>
    /// 岛内组件（收起态）只在鼠标悬浮其上时才明文显示验证码，平时用遮码样式（用户 2026-10-05 要求）。
    /// 关掉 = 平时常显。优先级低于「岛内显示」与「隐私遮码」两个开关 —— 那两个要求遮码时，悬浮也不明文。
    /// </summary>
    public bool HoverToShowCode { get; set; } = true;

    /// <summary>
    /// 「上岛」的记录 Id 集合（逗号分隔，用户 2026-10-05 要求在配置菜单里选哪些平台出现在岛上）。
    /// <list type="bullet">
    ///   <item>空 —— 旧行为：显示 <see cref="SelectedAccountId"/> 指向的那条（没有则列表第一条），
    ///         老用户升级后岛上显示不变；</item>
    ///   <item>恰好一条 —— 只显示勾选的那一条；</item>
    ///   <item>多条 —— 按列表顺序每 <see cref="IslandRotateSeconds"/> 秒轮换一条。</item>
    /// </list>
    /// </summary>
    public string IslandAccountIds { get; set; } = "";

    /// <summary>多条上岛时每条停留的秒数。常量而不是偏好：轮播节奏没有「因人而异」的必要，少一项设置就少一分理解成本。</summary>
    public const int IslandRotateSeconds = 5;

    public PluginPrefs Clone() => new()
    {
        IslandShowCode = IslandShowCode,
        MaskCodes = MaskCodes,
        NotifyOnCopy = NotifyOnCopy,
        SelectedAccountId = SelectedAccountId,
        HoverToShowCode = HoverToShowCode,
        IslandAccountIds = IslandAccountIds,
    };
}

/// <summary>
/// 密钥库的**明文结构**（只在内存与加密正文里以 JSON 形式存在）。
/// 单独的类而不是直接序列化 <c>List&lt;TwoFactorAccount&gt;</c>，是为了让格式自带版本号 ——
/// 将来加字段时旧版本能识别并降级，而不是把整个文件判成损坏。
/// </summary>
internal sealed class VaultDocument
{
    public const int CurrentSchema = 1;

    public int Schema { get; set; } = CurrentSchema;
    public PluginPrefs Prefs { get; set; } = new();
    public List<TwoFactorAccount> Accounts { get; set; } = new();
}

/// <summary>
/// 账户存储：内存里的唯一真源 + 密钥库文件的读写与迁移。
///
/// ── 线程模型 ────────────────────────────────────────────────────────────
/// 读取方有三个完全不同的线程：渲染线程（岛内组件每帧读）、UI 线程（配置窗口、详情页点击）、
/// 宿主后台线程（定时刷新）。写入方只有 UI 线程（用户点保存）。
/// 因此内部一律用一把 <c>_gate</c> 锁保护集合，并且对外只交**不可变的快照数组 / 深拷贝**，
/// 绝不让调用方拿到内部 List 的引用 —— 那是最容易出现「渲染线程边读边被改」的地方。
///
/// ── 一把主密钥、两种用途 ────────────────────────────────────────────────
/// 日常读写用 DPAPI 包装的随机主密钥（<c>2fa.key</c>），用户无感；
/// 「导出备份」时用口令派生的另一把密钥重新加密整个文件（自包含、可跨设备）。
/// 两者的容器格式完全相同（见 <see cref="VaultCrypto"/>），靠头部字段区分。
/// </summary>
internal sealed class AccountStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        // 枚举存**名字**而不是数字：将来调整枚举成员的顺序时，旧文件不会被解释成另一种算法
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly object _gate = new();

    private List<TwoFactorAccount> _accounts = new();
    private PluginPrefs _prefs = new();

    /// <summary>DPAPI 模式下的主密钥（32 字节）。为 null 表示尚未取得。</summary>
    private byte[]? _masterKey;

    public VaultState State { get; private set; } = VaultState.Empty;

    /// <summary>最近一次操作的结果说明（界面状态栏直接显示，保证与真实状态同源）。</summary>
    public string Status { get; private set; } = "尚未加载";

    /// <summary>数据实际存放位置（含「为什么不在插件目录」的情况说明）。</summary>
    public static string LocationDescription => PluginPaths.DescribeLocation();

    public static string VaultFilePath => PluginPaths.VaultFile;

    // ====================================================================
    // 读取
    // ====================================================================

    /// <summary>
    /// 从磁盘加载。**不抛异常** —— 加载失败必须表现为一个可解释的状态（以及一句下一步该做什么），
    /// 而不是让插件初始化崩掉（插件初始化抛异常在宿主里等于「加载失败」，用户看不到原因）。
    /// </summary>
    public void Load()
    {
        try
        {
            LoadCore();
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                State = VaultState.Damaged;
                Status = $"读取密钥库失败：{ex.Message}";
            }
        }
    }

    private void LoadCore()
    {
        string path = PluginPaths.VaultFile;

        if (!File.Exists(path))
        {
            lock (_gate)
            {
                State = VaultState.Empty;
                Status = "还没有密钥库，先去「配置」里添加第一条 2FA 吧";
            }
            return;
        }

        byte[] file = File.ReadAllBytes(path);

        if (!VaultCrypto.TryReadHeader(file, out var header, out string headerError))
        {
            // 文件在、但头都不认识：可能是被别的东西覆盖过，也可能被手工改坏。
            // 这时**不**动它（不删不改），让用户能自己去回收站/备份找回。
            lock (_gate)
            {
                State = VaultState.Damaged;
                Status = $"密钥库文件无法识别：{headerError}（文件位置：{path}）";
            }
            return;
        }

        if (header.Mode == VaultKeyMode.Passphrase)
        {
            // 用户把「导出备份」的 .npsbk 直接改名放成了 2fa.vault，或者从别的机器拷来了备份。
            // 这时需要口令 —— 交给界面去问（见 UnlockWithPassphrase），不在这里擅自失败。
            lock (_gate)
            {
                State = VaultState.NeedPassphrase;
                Status = "检测到口令备份格式的密钥库，需要输入备份口令才能解锁";
            }
            return;
        }

        if (!EnsureMasterKey(out string keyError))
        {
            lock (_gate)
            {
                State = VaultState.MissingKey;
                Status = keyError;
            }
            return;
        }

        if (!VaultCrypto.TryOpen(file, _masterKey!, out byte[] plaintext, out string openError))
        {
            lock (_gate)
            {
                State = VaultState.Damaged;
                Status = $"{openError}（文件位置：{path}）";
            }
            return;
        }

        ApplyDocument(plaintext);
    }

    /// <summary>
    /// 用口令解锁（口令模式的密钥库 / 直接拷来的导出备份）。
    /// </summary>
    public bool UnlockWithPassphrase(string passphrase, out string error)
    {
        error = "";
        try
        {
            string path = PluginPaths.VaultFile;
            if (!File.Exists(path)) { error = "密钥库文件不存在"; return false; }

            byte[] file = File.ReadAllBytes(path);
            if (!VaultCrypto.TryReadHeader(file, out var header, out string headerError))
            {
                error = headerError;
                return false;
            }

            byte[] key = VaultCrypto.DeriveKey(passphrase, header.Salt, header.Iterations);
            if (!VaultCrypto.TryOpen(file, key, out byte[] plaintext, out string openError))
            {
                error = openError;
                return false;
            }

            ApplyDocument(plaintext);

            // 解锁成功 = 用户能证明他自己就是数据主人。此时把它**转成本机模式**重存一遍，
            // 否则每次启动都要输口令，而这台机器本来就是他的。
            _masterKey = key;

            // ⚠️ 转存用的是一把**由口令派生出来的新密钥**，必须把它也落到 2fa.key 里。
            //    不落盘的后果非常隐蔽：数据其实完好，但下次启动时从 2fa.key 读到的还是旧那把，
            //    解不开 → 用户看到「文件损坏」，而真正的毛病是我们没记住自己的钥匙。
            if (!PersistMasterKey(key, out string keyWriteError))
            {
                lock (_gate)
                    Status = $"已用口令解锁，但本机密钥保存失败：{keyWriteError}（下次打开可能仍需输入口令）";
                return true;   // 数据此刻已经可用，不因为写密钥失败就把它判成解锁失败
            }

            if (Save(out string saveError))
            {
                lock (_gate) Status = "已用口令解锁，并已转为本机自动解锁";
            }
            else
            {
                lock (_gate) Status = $"已用口令解锁，但转存本机模式失败：{saveError}";
            }
            return true;
        }
        catch (Exception ex)
        {
            error = $"解锁异常：{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 用 DPAPI 包住主密钥并写进 <c>2fa.key</c>。
    ///
    /// 两条路径都要用它：① 全新用户生成随机主密钥；② **用口令解锁后**转存成本机模式的派生密钥。
    /// 抽成一处是为了让「两种情况的密钥都要落盘」这条规则只有一个实现 —— 第 ② 条曾经被漏掉，
    /// 症状是「用备份恢复成功、能用一次，下次打开就报文件损坏」。
    /// </summary>
    private static bool PersistMasterKey(byte[] key, out string error)
    {
        error = "";
        try
        {
            if (!DpapiBox.TryProtect(key, out byte[] wrapped, out string protectError))
            {
                error = protectError;
                return false;
            }

            // 主密钥**不做**滚动备份：它和密钥库是一体的，备份旧密钥没有任何意义
            WriteAtomically(PluginPaths.KeyFile, wrapped, backup: null);
            return true;
        }
        catch (Exception ex)
        {
            error = $"写入主密钥失败：{ex.Message}";
            return false;
        }
    }

    private void ApplyDocument(byte[] plaintext)
    {
        var document = JsonSerializer.Deserialize<VaultDocument>(plaintext, JsonOptions) ?? new VaultDocument();
        document.Accounts ??= new List<TwoFactorAccount>();
        document.Prefs ??= new PluginPrefs();

        foreach (var account in document.Accounts) account.Normalize();

        lock (_gate)
        {
            _accounts = document.Accounts;
            _prefs = document.Prefs;
            State = VaultState.Ready;
            Status = _accounts.Count == 0
                ? "密钥库已就绪（还没有账户）"
                : $"密钥库已就绪，共 {_accounts.Count} 条记录";
        }
    }

    // ====================================================================
    // 写入
    // ====================================================================

    /// <summary>
    /// 保存。**先写临时文件、再原子替换**，并且每次替换前把上一版留成 <c>2fa.vault.bak</c>。
    ///
    /// 为什么必须这样做：写文件到一半断电 / 进程被杀，得到一个半截文件就意味着
    /// **所有** 2FA 密钥同时不可恢复 —— 这是本插件能犯的最严重的错误。
    /// 原子替换保证「要么是旧版本、要么是新版本」，永远不存在中间态。
    /// </summary>
    public bool Save(out string error)
    {
        error = "";
        try
        {
            if (!EnsureMasterKey(out string keyError))
            {
                error = keyError;
                return false;
            }

            byte[] plaintext;
            lock (_gate)
            {
                var document = new VaultDocument
                {
                    Schema = VaultDocument.CurrentSchema,
                    Prefs = _prefs.Clone(),
                    Accounts = _accounts.Select(a => a.Clone()).ToList(),
                };
                plaintext = JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
            }

            byte[] sealedFile = VaultCrypto.Seal(plaintext, _masterKey!, VaultKeyMode.DpapiWrapped, 0);
            WriteAtomically(PluginPaths.VaultFile, sealedFile, PluginPaths.VaultBackupFile);

            lock (_gate)
            {
                State = VaultState.Ready;
                Status = _accounts.Count == 0
                    ? "已保存（当前没有账户）"
                    : $"已保存 {_accounts.Count} 条记录 → {PluginPaths.VaultFile}";
            }
            return true;
        }
        catch (Exception ex)
        {
            error = $"保存失败：{ex.Message}";
            lock (_gate) Status = error;
            return false;
        }
    }

    /// <summary>
    /// 用当前有的数据覆盖内存内容并立刻落盘（配置窗口点「保存」走这条路）。
    /// </summary>
    public bool Commit(IEnumerable<TwoFactorAccount> accounts, PluginPrefs prefs, out string error)
    {
        var normalized = accounts.Select(a =>
        {
            var copy = a.Clone();
            copy.Normalize();
            return copy;
        }).ToList();

        lock (_gate)
        {
            _accounts = normalized;
            _prefs = prefs.Clone();
        }

        return Save(out error);
    }

    // ====================================================================
    // 备份导出 / 导入
    // ====================================================================

    /// <summary>
    /// 导出一个**自包含**的加密备份文件（口令模式）。
    ///
    /// 这是「换设备 / 重装系统不丢密钥」的唯一通路：导出的单个文件里已经包含了
    /// 全部账户 + 偏好，走到哪台机器上只要有口令就能完整恢复。
    /// </summary>
    public bool ExportBackup(string targetPath, string passphrase, out string error)
    {
        if (!ExportBackupBytes(passphrase, out byte[] sealedFile, out error, out int count))
            return false;

        try
        {
            string? dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            WriteAtomically(targetPath, sealedFile, backup: null);

            lock (_gate) Status = $"已导出 {count} 条记录的加密备份 → {targetPath}";
            return true;
        }
        catch (Exception ex)
        {
            error = $"导出失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>生成自包含的口令加密备份字节流（本地导出与 WebDAV 端到端加密上传共用）。</summary>
    public bool ExportBackupBytes(string passphrase, out byte[] sealedFile, out string error, out int count)
    {
        sealedFile = Array.Empty<byte>();
        error = "";
        count = 0;

        try
        {
            if (passphrase is null || passphrase.Length < VaultCrypto.MinPassphraseLength)
            {
                error = $"备份口令至少 {VaultCrypto.MinPassphraseLength} 位（备份文件会离开本机，口令太短撑不住离线破解）";
                return false;
            }

            byte[] plaintext;
            lock (_gate)
            {
                if (_accounts.Count == 0)
                {
                    error = "当前没有任何账户，无需导出";
                    return false;
                }

                count = _accounts.Count;
                var document = new VaultDocument
                {
                    Schema = VaultDocument.CurrentSchema,
                    Prefs = _prefs.Clone(),
                    Accounts = _accounts.Select(a => a.Clone()).ToList(),
                };
                plaintext = JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
            }

            var salt = VaultCrypto.RandomBytes(VaultCrypto.SaltSize);
            byte[] key = VaultCrypto.DeriveKey(passphrase, salt, VaultCrypto.DefaultIterations);
            sealedFile = VaultCrypto.Seal(plaintext, key, VaultKeyMode.Passphrase, VaultCrypto.DefaultIterations, salt);
            return true;
        }
        catch (Exception ex)
        {
            error = $"加密导出失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 从备份文件导入，**与现有账户合并**（按平台+账号+密钥去重）。
    ///
    /// 选合并而不是覆盖，是因为最常见的导入场景是「新机器上已经加了一两条、再导入完整备份」，
    /// 覆盖会把刚加的那两条吃掉。去重键保证重复导入同一份备份不会翻倍。
    /// </summary>
    public bool ImportBackup(string sourcePath, string passphrase, out string error, out int added, out int skipped)
    {
        error = "";
        added = 0;
        skipped = 0;

        try
        {
            if (!File.Exists(sourcePath)) { error = "备份文件不存在"; return false; }
            byte[] file = File.ReadAllBytes(sourcePath);
            return ImportBackupBytes(file, passphrase, out error, out added, out _, out skipped);
        }
        catch (Exception ex)
        {
            error = $"导入失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 从加密备份字节流解密并**智能合并**到当前密钥库（本地导入与 WebDAV 拉取合并共用）。
    /// 命中同一条记录（同 <c>DedupeKey</c>）且本地缺少 Password / Alias / Issuer 时自动补全。
    /// </summary>
    public bool ImportBackupBytes(byte[] file, string passphrase, out string error,
        out int added, out int updated, out int skipped)
    {
        error = "";
        added = 0;
        updated = 0;
        skipped = 0;

        try
        {
            if (!VaultCrypto.TryReadHeader(file, out var header, out string headerError))
            {
                error = headerError;
                return false;
            }

            byte[] key;
            if (header.Mode == VaultKeyMode.Passphrase)
            {
                if (string.IsNullOrEmpty(passphrase))
                {
                    error = "该备份需要口令";
                    return false;
                }
                key = VaultCrypto.DeriveKey(passphrase, header.Salt, header.Iterations);
            }
            else
            {
                if (!EnsureMasterKey(out string keyError))
                {
                    error = $"{keyError}；如果这份文件来自另一台电脑，请改用「导出备份」生成的口令备份文件";
                    return false;
                }
                key = _masterKey!;
            }

            if (!VaultCrypto.TryOpen(file, key, out byte[] plaintext, out string openError))
            {
                error = openError;
                return false;
            }

            var incoming = JsonSerializer.Deserialize<VaultDocument>(plaintext, JsonOptions) ?? new VaultDocument();
            incoming.Accounts ??= new List<TwoFactorAccount>();

            lock (_gate)
            {
                var byKey = new Dictionary<string, TwoFactorAccount>(StringComparer.Ordinal);
                foreach (var existing in _accounts)
                {
                    if (!byKey.ContainsKey(existing.DedupeKey))
                        byKey[existing.DedupeKey] = existing;
                }

                foreach (var account in incoming.Accounts)
                {
                    account.Normalize();
                    if (string.IsNullOrEmpty(account.Id)) account.Id = Guid.NewGuid().ToString("N");

                    if (byKey.TryGetValue(account.DedupeKey, out var current))
                    {
                        bool filled = false;
                        if (string.IsNullOrWhiteSpace(current.Password) && !string.IsNullOrWhiteSpace(account.Password))
                        {
                            current.Password = account.Password;
                            filled = true;
                        }
                        if (string.IsNullOrWhiteSpace(current.Alias) && !string.IsNullOrWhiteSpace(account.Alias))
                        {
                            current.Alias = account.Alias;
                            filled = true;
                        }
                        if (string.IsNullOrWhiteSpace(current.Issuer) && !string.IsNullOrWhiteSpace(account.Issuer))
                        {
                            current.Issuer = account.Issuer;
                            filled = true;
                        }

                        if (filled) updated++;
                        else skipped++;
                        continue;
                    }

                    byKey[account.DedupeKey] = account;
                    _accounts.Add(account);
                    added++;
                }
            }

            if (added > 0 || updated > 0)
            {
                if (!Save(out string saveError))
                {
                    error = $"导入的内存数据已就绪，但保存失败：{saveError}";
                    return false;
                }
            }

            lock (_gate)
            {
                Status = updated > 0
                    ? $"导入完成：新增 {added} 条，补全 {updated} 条，跳过重复 {skipped} 条"
                    : $"导入完成：新增 {added} 条，跳过重复 {skipped} 条";
            }
            return true;
        }
        catch (Exception ex)
        {
            error = $"导入失败：{ex.Message}";
            return false;
        }
    }

    // ====================================================================
    // 内存访问
    // ====================================================================

    /// <summary>账户快照（深拷贝数组）。渲染线程每帧调用，因此**不返回内部引用**。</summary>
    public TwoFactorAccount[] Snapshot()
    {
        lock (_gate)
            return _accounts.Select(a => a.Clone()).ToArray();
    }

    /// <summary>偏好快照（值拷贝）。</summary>
    public PluginPrefs PrefsSnapshot()
    {
        lock (_gate) return _prefs.Clone();
    }

    /// <summary>设置「上次选中的账户」（持久化，但**不立刻落盘** —— 由下一次保存一并写入）。</summary>
    public void RememberSelected(string accountId)
    {
        lock (_gate)
        {
            if (_prefs.SelectedAccountId == accountId) return;
            _prefs.SelectedAccountId = accountId ?? "";
        }
    }

    public int Count
    {
        get { lock (_gate) return _accounts.Count; }
    }

    /// <summary>按 Id 取一条（找不到返回 null）。详情页点击复制时用。</summary>
    public TwoFactorAccount? Find(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        lock (_gate)
        {
            var match = _accounts.FirstOrDefault(a => a.Id == id);
            return match?.Clone();
        }
    }

    // ====================================================================
    // 主密钥
    // ====================================================================

    /// <summary>
    /// 取得（必要时创建）DPAPI 包装的主密钥。
    /// 返回 false 时 <paramref name="error"/> 是一句能直接展示给用户、并且说清了下一步的话。
    /// </summary>
    private bool EnsureMasterKey(out string error)
    {
        error = "";
        if (_masterKey != null) return true;

        try
        {
            string keyPath = PluginPaths.KeyFile;

            if (File.Exists(keyPath))
            {
                byte[] wrapped = File.ReadAllBytes(keyPath);
                if (!DpapiBox.TryUnprotect(wrapped, out byte[] key, out string dpapiError))
                {
                    error = $"{dpapiError}。若这是换机/重装系统后第一次打开，请用「导入备份」恢复；"
                            + $"也可以删除 {keyPath} 后重新添加（会丢失原有密钥）";
                    return false;
                }

                if (key.Length != VaultCrypto.KeySize)
                {
                    error = $"密钥文件内容非法（长度 {key.Length}，应为 {VaultCrypto.KeySize}）";
                    return false;
                }

                _masterKey = key;
                return true;
            }

            // 密钥文件不在、但密钥库在：绝不能「顺手生成一把新密钥」——
            // 那会让下面解密必然失败，用户看到的是「文件损坏」，而真正的原因是我们把密钥换了。
            if (File.Exists(PluginPaths.VaultFile))
            {
                error = "密钥文件 2fa.key 丢失，且密钥库已存在 —— 本机无法再解锁，请用「导入备份」恢复，"
                        + "或删除密钥库文件后重新添加全部密钥";
                return false;
            }

            // 全新用户：生成一把随机主密钥，用 DPAPI 包起来存好
            var fresh = VaultCrypto.RandomBytes(VaultCrypto.KeySize);
            if (!PersistMasterKey(fresh, out string protectError))
            {
                error = protectError;
                return false;
            }

            _masterKey = fresh;
            return true;
        }
        catch (Exception ex)
        {
            error = $"准备主密钥失败：{ex.Message}";
            return false;
        }
    }

    // ====================================================================
    // 文件写入
    // ====================================================================

    /// <summary>
    /// 原子写：先写同目录下的 <c>.tmp</c>，落盘后再替换目标文件。
    /// <paramref name="backup"/> 非空时先把旧文件留一份（滚动备份，只留一份）。
    /// </summary>
    private static void WriteAtomically(string targetPath, byte[] content, string? backup)
    {
        string dir = Path.GetDirectoryName(targetPath) ?? ".";
        Directory.CreateDirectory(dir);

        string tempPath = Path.Combine(dir, Path.GetFileName(targetPath) + ".tmp");

        using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(content, 0, content.Length);
            stream.Flush(flushToDisk: true);
        }

        if (backup != null && File.Exists(targetPath))
        {
            try
            {
                // 用 Replace：一步完成「留备份 + 换新文件」，比 Copy 再 Move 少一个丢数据的窗口
                File.Replace(tempPath, targetPath, backup, ignoreMetadataErrors: true);
                return;
            }
            catch (Exception)
            {
                // 某些文件系统（跨卷、部分网络盘）不支持 Replace —— 退回手动流程
                try { File.Copy(targetPath, backup, overwrite: true); } catch { /* 备份失败不该阻止保存 */ }
            }
        }

        File.Move(tempPath, targetPath, overwrite: true);
    }

    /// <summary>把当前内存内容转成可读的调试文本（仅在用户主动要求时才产生，绝不自动落盘）。</summary>
    public string DescribeForDiagnostics()
    {
        var builder = new StringBuilder();
        lock (_gate)
        {
            builder.AppendLine($"状态：{State}");
            builder.AppendLine($"说明：{Status}");
            builder.AppendLine($"位置：{PluginPaths.DescribeLocation()}");
            builder.AppendLine($"账户：{_accounts.Count} 条");
            foreach (var account in _accounts)
                builder.AppendLine($"  · {account.Title} — {account.Subtitle}");   // 刻意不含密钥
        }
        return builder.ToString();
    }
}
