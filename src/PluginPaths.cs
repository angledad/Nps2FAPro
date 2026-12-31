using System.IO;
using System.Reflection;

namespace Nps2FA;

/// <summary>
/// 插件数据目录的定位 —— <b>「保存到插件自己所在的文件夹」这句话到底怎么落地</b>。
///
/// ── 为什么不能直接写 <c>Assembly.Location</c> 的目录 ──────────────────────
/// 宿主加载插件用的是「影子拷贝」：它先把整个插件文件夹里的 dll/json/pdb/config/xml/txt
/// 复制到 <c>%TEMP%\NotchPeninsula\plugins\{guid}\</c>，再从那里 <c>LoadFromAssemblyPath</c>。
/// 于是插件运行时 <c>Assembly.Location</c> 指向的是**临时目录**，程序一重启就被清掉。
/// 把密钥库写到那里，用户下次打开就发现「密钥全没了」—— 而文件其实还在，
/// 只是写进了一个每次启动都会被删掉的目录。
///
/// 所以这里**按文件名反查真实位置**：宿主 exe 旁边的 <c>plugins</c> 下，哪个目录里有
/// 与自身同名的 dll，那个目录就是「插件自己所在的文件夹」。
///
/// ── 为什么用 <c>Environment.ProcessPath</c> 而不是 <c>AppContext.BaseDirectory</c> ──
/// 宿主是单文件发布（<c>PublishSingleFile</c>）：这种情况下 <c>AppContext.BaseDirectory</c>
/// 是运行时的临时解压目录，而 <c>plugins</c> 一定在 **exe** 旁边。
/// 这条规则与宿主 <c>PluginManager.GetAppDirectory</c> 完全一致 —— 宿主自己就是这么找 plugins 的。
///
/// ── 目录不可写怎么办 ────────────────────────────────────────────────────
/// 程序装在 <c>Program Files</c> 下、或插件目录被设成只读时，往那里写会失败。
/// 那种情况下退到 <c>%LOCALAPPDATA%\Nps2FA\</c>，并在界面上**明说**数据实际落在哪里 ——
/// 宁可位置变了也要让用户看得见，而不是保存时报一个看不懂的异常。
/// </summary>
internal static class PluginPaths
{
    /// <summary>目录型插件的文件夹名（也是分发包名）。</summary>
    public const string FolderName = "Nps2FAPro";

    /// <summary>密钥库文件名。刻意不是 <c>.json</c> / <c>.txt</c>：
    /// ① 一眼就知道不能双击打开；② 宿主影子拷贝只挑 dll/json/pdb/config/xml/txt，不会把它带走。</summary>
    public const string VaultFileName = "2fa.vault";

    /// <summary>DPAPI 包装后的主密钥文件名。</summary>
    public const string KeyFileName = "2fa.key";

    /// <summary>每次保存前的滚动备份（只保留一份，防止「保存一半断电」把数据写坏）。</summary>
    public const string VaultBackupFileName = "2fa.vault.bak";

    /// <summary>
    /// 环境变量：强制指定数据目录（便携使用 / 自动化验证）。
    ///
    /// ★ 为什么留这个口子 ★
    /// ① **便携**：把插件目录整体放在 U 盘里、想让密钥库也待在 U 盘上时，
    ///    设一个环境变量即可，不必把插件装到宿主目录下；
    /// ② **可验证**：验证工程必须能在临时目录里反复「保存 → 重载 → 篡改 → 恢复」，
    ///    绝不能碰到用户的真实密钥库。没有这个口子，测试就只能去污染真实数据 ——
    ///    那是一次失误就毁掉用户全部 2FA 的动作，不允许存在。
    ///
    /// ⚠️ 值是目录的**绝对路径**；目录不存在会被创建。取值在进程内**只解析一次**
    /// （结果被缓存），所以必须在第一次用到数据目录之前设置好。
    /// </summary>
    public const string DataDirEnvVar = "NPS2FA_DATA_DIR";

    private static readonly Lazy<string> LazyFolder = new(Resolve, isThreadSafe: true);
    private static string _resolveNote = "";

    /// <summary>数据目录（绝对路径，保证存在且可写）。</summary>
    public static string Folder => LazyFolder.Value;

    public static string VaultFile => Path.Combine(Folder, VaultFileName);
    public static string KeyFile => Path.Combine(Folder, KeyFileName);
    public static string VaultBackupFile => Path.Combine(Folder, VaultBackupFileName);

    /// <summary>
    /// 插件「可能落户」的几个目录（按可能性排序，**与可写性无关**）。
    ///
    /// ★ 为什么不能直接用 <see cref="Folder"/> ★（2026-09-27 实测踩到）
    /// <see cref="Folder"/> 回答的是「**往哪儿写**」——插件目录不可写时它会退到
    /// <c>%LOCALAPPDATA%\Nps2FA\</c>。而这里要回答的是「**随插件一起分发的那份文件躺在哪儿**」：
    /// 一个只读的插件目录照样装着 <c>配置教程.md</c>。两件事混在一起，会在
    /// 「装在 Program Files / 插件目录只读」这种情形下，把教程定位到一个根本没有文档的用户目录去。
    ///
    /// ★ 为什么「向上找」这条路不够 ★
    /// 宿主把插件装在 <c>&lt;宿主 exe 目录&gt;\plugins\Nps2FA\</c>，也就是**exe 目录的下一层**；
    /// 而「从程序集目录逐级向上」只能看到 <c>&lt;dir&gt;\plugins\配置教程.md</c>（plugins **根**）
    /// 与 <c>&lt;dir&gt;\Nps2FA\配置教程.md</c>，两个都不是它 —— 于是无论向上多少级都找不到。
    /// 宿主的影子拷贝也不救场：它只挑 <c>dll / json / pdb / config / xml / txt</c>，**.md 不在其列**
    /// （见 <c>PluginManager.CreateShadowCopy</c>），所以运行期连 <c>Assembly.Location</c> 那边也没有。
    /// 结论：**必须直接往「插件常驻位置」找**，这是唯一能拿到那份文档的通路。
    ///
    /// 顺序：目录型（<c>plugins\Nps2FA\</c>）→ 单文件型（<c>plugins\</c> 根，md 与 dll 并排）
    /// → 数据目录（正常情况就是第一个；被环境变量接管或只读回退时是最后一个机会）。
    /// </summary>
    public static IReadOnlyList<string> InstallFolders()
    {
        var list = new List<string>(3);

        try
        {
            string pluginsRoot = Path.Combine(HostDirectory(), "plugins");
            list.Add(Path.Combine(pluginsRoot, FolderName));
            list.Add(pluginsRoot);
        }
        catch
        {
            // 取不到宿主 exe 目录（ProcessPath 异常等）—— 下面的数据目录仍然有效
        }

        try { list.Add(Folder); }
        catch { /* 数据目录解析失败（极端环境）—— 那就只剩上面的候选 */ }

        // 去重（常见情形下 Folder 就是 plugins\Nps2FA\，与第 1 项重合）
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(list.Count);
        foreach (string dir in list)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            if (seen.Add(dir)) result.Add(dir);
        }
        return result;
    }

    /// <summary>
    /// 一句给用户看的「数据存在哪」说明（含「为什么不在插件目录」的解释）。
    /// 界面直接显示它，保证与真正生效的路径同源。
    /// </summary>
    public static string DescribeLocation()
    {
        _ = Folder;   // 触发一次解析，确保 _resolveNote 已就绪
        string note = _resolveNote;
        return string.IsNullOrEmpty(note) ? Folder : $"{Folder}（{note}）";
    }

    // ====================================================================
    // 实现
    // ====================================================================

    private static string Resolve()
    {
        // ⓪ 最高优先级：显式指定的数据目录（便携 / 验证）。
        //    放在最前面是刻意的 —— 它存在的意义就是「别去猜」，所以不该被任何自动探测覆盖。
        string? forced = Environment.GetEnvironmentVariable(DataDirEnvVar);
        if (!string.IsNullOrWhiteSpace(forced))
        {
            string dir = forced!.Trim().Trim('"');
            if (TryEnsureWritable(dir))
            {
                _resolveNote = $"由环境变量 {DataDirEnvVar} 指定";
                return dir;
            }
            _resolveNote = $"环境变量 {DataDirEnvVar} 指定的目录不可写（{dir}），已改用自动探测";
        }

        string dllName = SelfDllName();

        // ① 优先：宿主 exe 旁边的 plugins\<FolderName>，且里面确实有我们的 dll
        string pluginsRoot = Path.Combine(HostDirectory(), "plugins");
        string primary = Path.Combine(pluginsRoot, FolderName);

        if (HasSelfDll(primary, dllName) && IsWritable(primary)) return primary;

        // ② 次选：同名 dll 直接躺在 plugins 根目录（单文件型布局）
        if (HasSelfDll(pluginsRoot, dllName) && IsWritable(pluginsRoot))
        {
            _resolveNote = "识别为单文件型插件，数据与 dll 同目录";
            return pluginsRoot;
        }

        // ③ 扫一层子目录：用户可能把文件夹改了名（本插件靠 plugin.json 指定入口，改名照样能加载）
        string? found = ScanForSelfDll(pluginsRoot, dllName);
        if (found != null && IsWritable(found))
        {
            _resolveNote = "按 dll 所在位置定位（插件文件夹名与本插件默认名不同）";
            return found;
        }

        // ④ 兜底：用默认目录，没有就建
        if (TryEnsureWritable(primary)) return primary;

        // ⑤ 最后兜底：插件目录不可写（装进 Program Files / 只读）→ 退到用户目录，并如实说明
        string fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), FolderName);
        if (TryEnsureWritable(fallback))
        {
            _resolveNote = "插件目录不可写，数据已改存到用户目录 —— 换设备时请用「导出备份」迁移";
            return fallback;
        }

        // ⑥ 实在没有可写位置：返回插件目录，让保存时的错误信息来自真实的那次尝试
        _resolveNote = "未找到可写目录，保存可能失败";
        return primary;
    }

    /// <summary>自身入口 dll 的文件名（影子拷贝下路径不同、文件名相同，所以只比文件名）。</summary>
    private static string SelfDllName()
    {
        try
        {
            string location = typeof(PluginPaths).Assembly.Location;
            string name = Path.GetFileName(location);
            if (!string.IsNullOrEmpty(name)) return name;
        }
        catch
        {
            // 单文件捆绑等场景下 Location 可能为空 —— 退回约定名
        }
        return FolderName + ".dll";
    }

    /// <summary>宿主 exe 所在目录（与宿主 <c>PluginManager.GetAppDirectory</c> 同一规则）。</summary>
    private static string HostDirectory()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe)
                && !Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                string? dir = Path.GetDirectoryName(exe);
                if (!string.IsNullOrEmpty(dir)) return dir;
            }
        }
        catch
        {
            // 取不到进程路径时退回应用基目录
        }
        return AppContext.BaseDirectory;
    }

    private static bool HasSelfDll(string dir, string dllName)
    {
        try { return File.Exists(Path.Combine(dir, dllName)); }
        catch { return false; }
    }

    private static string? ScanForSelfDll(string pluginsRoot, string dllName)
    {
        try
        {
            if (!Directory.Exists(pluginsRoot)) return null;
            foreach (var dir in Directory.GetDirectories(pluginsRoot))
            {
                string folder = Path.GetFileName(dir);
                if (folder.StartsWith('_') || folder.StartsWith('.')) continue;   // _recycle 等内部目录
                if (HasSelfDll(dir, dllName)) return dir;
            }
        }
        catch
        {
            // 枚举失败不影响主路径
        }
        return null;
    }

    /// <summary>目录是否可写：真的写一个临时文件试探（只读目录上 <c>Directory.Exists</c> 是 true，靠它判断不出来）。</summary>
    private static bool IsWritable(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return false;
            string probe = Path.Combine(dir, ".nps2fa.write-test");
            using (var stream = new FileStream(probe, FileMode.Create, FileAccess.Write, FileShare.None))
                stream.WriteByte(0);
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryEnsureWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            return IsWritable(dir);
        }
        catch
        {
            return false;
        }
    }
}
