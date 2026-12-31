using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Runtime.InteropServices;
using NotchPeninsula.Plugins;

namespace Nps2FA;

/// <summary>
/// 插件入口，同时充当本插件内部的「宿主」—— 岛内组件、详情页、配置面板都只依赖
/// <see cref="ITwoFactorHost"/> / <see cref="IPanelHost"/> 这两个窄接口，绝不直接摸 <c>IPluginHost</c>。
///
/// ── 为什么要绕这一层 ────────────────────────────────────────────────────
/// ① **可独立验证**：<see cref="ConfigPanel"/> 只依赖 <see cref="IPanelHost"/>，而该接口不含任何宿主类型，
///    于是「真输入框的光标 / 选区 / 复制粘贴 / 保存」这些最易写错的行为能在普通控制台工程里逐条断言，
///    不必启动宿主、也不必开真窗口；
/// ② **职责集中**：剪贴板重试、数据版本号、密钥库状态提示这类横切逻辑只在这里出现一次；
/// ③ **不修改宿主源码**：本插件只实现宿主公开的 <see cref="INotchPlugin"/>，其它一切自建。
///
/// ── 数据落在哪 ──────────────────────────────────────────────────────────
/// 密钥库写在**插件自己在磁盘上的真实目录**下（<c>plugins\Nps2FA\2fa.vault</c> + <c>2fa.key</c>）。
/// 难点在于宿主会把插件目录**影子拷贝**到 <c>%TEMP%</c> 再加载，所以运行时
/// <c>Assembly.Location</c> 指向临时目录、不能用来定位数据 —— 具体绕法见 <see cref="PluginPaths"/>。
/// 这两个文件用 <c>.vault</c> / <c>.key</c> 后缀而不是 <c>.dll/.json/.txt</c>，还有一个附带好处：
/// 宿主影子拷贝的白名单只认 dll/json/pdb/config/xml/txt，所以**密钥库永远不会被复制进临时目录**。
/// </summary>
public sealed class Nps2FAPlugin : INotchPlugin, ITwoFactorHost, IDisposable
{
    private readonly AccountStore _store = new();
    private readonly object _gate = new();

    /// <summary>
    /// 配置教程文档（<see cref="TutorialHtmlExporter"/> 的输入）。
    ///
    /// ★ 正文来自**编进 dll 的内置资源**（用户 2026-09-27 要求：「不需要用户手动把 md
    /// 放进指定目录」），所以它的可用性不依赖任何外部文件；磁盘上那份只作为回退。
    /// 详见 <see cref="TutorialDoc"/> 的类注释。
    ///
    /// ★ 为什么是**字段**而不是每次 new ★ 文件回退那条路上它以「路径 + 写入时间 + 大小」为指纹
    /// 缓存解析结果，每次点「配置教程」都重建就等于每次重读磁盘、重新解析整篇 Markdown。
    /// </summary>
    private readonly TutorialDoc _tutorialDoc = new();

    private IPluginHost? _host;
    private ConfigWindow? _configWindow;
    private SequentialPasteController? _pasteController;
    private int _dataVersion;

    /// <summary>
    /// 当前生效的插件实例。宿主的事件是长生命周期对象（进程级），插件订阅后若不在停用时退订，
    /// 宿主就会一直持有这个实例 —— 表现为「禁用 / 重载后内存不下降」，而且旧实例还会继续
    /// 响应设置变更（操作它已经关掉的窗口）。这里保留一份当前实例，供下一次加载或停用时摘除。
    /// </summary>
    private static Nps2FAPlugin? _active;

    // ====================================================================
    // INotchPlugin
    // ====================================================================

    /// <summary>
    /// 插件标识。宿主会拿它给设置项加前缀（<c>Plugin.&lt;id&gt;.</c>），
    /// 所以一旦发布就**不要改** —— 改了等于用户上次的窗口位置、偏好全部丢失。
    /// </summary>
    public string Id => "com.angledad.nps2fapro";

    public string DisplayName => "2FA 快捷登录";

    /// <summary>作者。与 csproj 的 Authors/Company 保持同一个值（宿主为空时会退回读程序集元数据）。</summary>
    public string Author => "angledad (基于 拾光梦/Nps2FA)";

    /// <summary>
    /// 版本号取自程序集的 <c>AssemblyInformationalVersion</c>，即 csproj 里的 <c>&lt;Version&gt;</c> ——
    /// **唯一真源只有一处**，不会出现「csproj 是 1.2.0、插件中心显示 1.0.0」这种对不上的情况。
    /// 去掉 <c>+</c> 后面的构建元数据（SourceLink 会附加 commit 摘要，对用户没有意义）。
    /// </summary>
    public string Version { get; } = ReadInformationalVersion();

    public void Initialize(IPluginHost host)
    {
        // 先摘掉上一次启用的实例：宿主 SettingsChanged 是进程级事件，不退订就会一直持有旧实例
        // （连同它的加密库、字体面、教程缓存），且旧实例仍会响应设置变更。
        var previous = System.Threading.Interlocked.Exchange(ref _active, this);
        if (previous is not null && !ReferenceEquals(previous, this))
            previous.DetachHost();

        _host = host;
        _pasteController = new SequentialPasteController(Notify);

        // ★ 先加载再注册组件 ★
        // Load() 刻意不抛异常：加载失败被表达成「一个可解释的状态 + 一句下一步该做什么」，
        // 而不是让 Initialize 抛出（插件初始化抛异常在宿主里等于「加载失败」，用户看不到原因）。
        _store.Load();

        var widget = new TwoFactorWidget(this);
        host.RegisterWidget(widget);

        RegisterHubIntegration(host);

        RegisterUninstallCleanup(host);

        AnnounceVaultState(host);

        // 启动时按需从坚果云 / WebDAV 自动拉取合并（默认关闭，仅在用户配置并开启后触发）
        TriggerAutoWebDavPullOnStart();
    }

    private const string WebDavSettingKey = "WebDavConfig.v1";

    WebDavConfig IPanelHost.LoadWebDavConfig()
    {
        try
        {
            return WebDavConfig.FromStoredJson(_host?.GetSetting(WebDavSettingKey, ""));
        }
        catch
        {
            return new WebDavConfig();
        }
    }

    void IPanelHost.SaveWebDavConfig(WebDavConfig config)
    {
        try
        {
            _host?.SetSetting(WebDavSettingKey, config.ToStoredJson());
        }
        catch (Exception ex)
        {
            Notify("2FA 快捷登录", $"保存云同步配置失败：{ex.Message}");
        }
    }

    void IPanelHost.TriggerAutoWebDavUpload()
    {
        var cfg = ((IPanelHost)this).LoadWebDavConfig();
        if (!cfg.AutoUploadOnSave || !cfg.IsConfigured) return;

        _ = Task.Run(async () =>
        {
            var result = await WebDavSyncClient.UploadAsync(cfg, _store).ConfigureAwait(false);
            if (result.Ok)
            {
                cfg.LastSyncUtc = Totp.NowUnixSeconds();
                cfg.LastSyncNote = result.Message;
                ((IPanelHost)this).SaveWebDavConfig(cfg);
            }
            else
            {
                Notify("2FA 云同步失败", result.Message);
            }
        });
    }

    private void TriggerAutoWebDavPullOnStart()
    {
        var cfg = ((IPanelHost)this).LoadWebDavConfig();
        if (!cfg.AutoPullOnStart || !cfg.IsConfigured || _store.State != VaultState.Ready) return;

        _ = Task.Run(async () =>
        {
            var result = await WebDavSyncClient.PullAndMergeAsync(cfg, _store).ConfigureAwait(false);
            if (result.Ok)
            {
                cfg.LastSyncUtc = Totp.NowUnixSeconds();
                cfg.LastSyncNote = result.Message;
                ((IPanelHost)this).SaveWebDavConfig(cfg);

                if (result.Added > 0 || result.Updated > 0)
                {
                    BumpDataVersion();
                    try { _host?.InvalidateWidgetLayout(); } catch { }
                    try { _host?.RequestRedraw(); } catch { }
                    Notify("2FA 云同步", result.Message);
                }
            }
            else
            {
                Notify("2FA 云同步失败", result.Message);
            }
        });
    }

    // ====================================================================
    // 插件设置中心（NpsSettingsHub）集成
    //
    // 数据真源仍是本插件的加密库；设置中心只认宿主设置键（字符串），
    // 所以这里做镜像：宿主键 <-> PluginPrefs。两个方向共用一个重入标志，
    // 否则「写宿主键」会触发自己的 SettingsChanged，形成回环。
    // ====================================================================

    private bool _hubSyncing;

    private void RegisterHubIntegration(IPluginHost host)
    {
        try
        {
            host.RegisterSettingsPage(new HubSettingsPage(_store));
            PushHubSettings();                     // 先把当前偏好镜像过去，中心首次打开就显示正确
            host.SettingsChanged += OnHubSettingsChanged;
        }
        catch (MissingMethodException)
        {
            // 老宿主没有设置中心所需的两条 API：退化为「只在本插件配置窗口里改」
        }
        catch (Exception ex)
        {
            Notify("双因素验证", $"设置中心接入失败：{ex.Message}");
        }
    }

    /// <summary>偏好 → 宿主键。内部（配置窗口）改动后调用，让设置中心显示最新值。</summary>
    private void PushHubSettings()
    {
        if (_host is not { } host || _hubSyncing) return;
        _hubSyncing = true;
        try
        {
            var p = _store.PrefsSnapshot();
            host.SetSetting(HubKeys.IslandShowCode, p.IslandShowCode ? "1" : "0");
            host.SetSetting(HubKeys.HoverToShowCode, p.HoverToShowCode ? "1" : "0");
            host.SetSetting(HubKeys.MaskCodes, p.MaskCodes ? "1" : "0");
            host.SetSetting(HubKeys.NotifyOnCopy, p.NotifyOnCopy ? "1" : "0");

            var onIsland = new HashSet<string>(StringComparer.Ordinal);
            foreach (string id in (p.IslandAccountIds ?? "").Split(
                         ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                onIsland.Add(id);

            var accounts = _store.Snapshot();
            for (int i = 0; i < accounts.Length; i++)
            {
                host.SetSetting(HubKeys.IslandPrefix + accounts[i].Id,
                    onIsland.Contains(accounts[i].Id) ? "1" : "0");
            }

            // 选中项只在能对上时才写：对不上（例如还没选过）就不写，免得把「未选择」变成「第一条」
            for (int i = 0; i < accounts.Length; i++)
            {
                if (accounts[i].Id != p.SelectedAccountId) continue;
                host.SetSetting(HubKeys.Selected, i.ToString(CultureInfo.InvariantCulture));
                break;
            }
        }
        finally
        {
            _hubSyncing = false;
        }
    }

    /// <summary>宿主键 → 偏好。设置中心改完某个键后由宿主的 SettingsChanged 触发。</summary>
    private void OnHubSettingsChanged()
    {
        if (_host is not { } host || _hubSyncing) return;
        _hubSyncing = true;
        try
        {
            var p = _store.PrefsSnapshot();
            var accounts = _store.Snapshot();

            bool show = host.GetSetting(HubKeys.IslandShowCode, p.IslandShowCode ? "1" : "0") != "0";
            bool hover = host.GetSetting(HubKeys.HoverToShowCode, p.HoverToShowCode ? "1" : "0") != "0";
            bool mask = host.GetSetting(HubKeys.MaskCodes, p.MaskCodes ? "1" : "0") != "0";
            bool notify = host.GetSetting(HubKeys.NotifyOnCopy, p.NotifyOnCopy ? "1" : "0") != "0";

            var ids = new List<string>(accounts.Length);
            foreach (var a in accounts)
            {
                if (host.GetSetting(HubKeys.IslandPrefix + a.Id, "0") != "0") ids.Add(a.Id);
            }
            string island = string.Join(",", ids);

            string selected = p.SelectedAccountId;
            if (int.TryParse(host.GetSetting(HubKeys.Selected, "-1"), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out int index) && index >= 0 && index < accounts.Length)
                selected = accounts[index].Id;

            if (show == p.IslandShowCode && hover == p.HoverToShowCode && mask == p.MaskCodes
                && notify == p.NotifyOnCopy && selected == p.SelectedAccountId
                && island == (p.IslandAccountIds ?? ""))
                return;                            // 值没变（多数是内部回写触发的那一轮）

            var next = p.Clone();
            next.IslandShowCode = show;
            next.HoverToShowCode = hover;
            next.MaskCodes = mask;
            next.NotifyOnCopy = notify;
            next.SelectedAccountId = selected;
            next.IslandAccountIds = island;

            if (!_store.Commit(accounts, next, out string error))
            {
                Notify("双因素验证", error);        // 写盘失败必须说出来，否则用户以为已经存住
                return;
            }

            BumpDataVersion();
            try { _host?.InvalidateWidgetLayout(); } catch { /* 宿主未就绪 */ }
        }
        catch (Exception ex)
        {
            Notify("双因素验证", $"应用设置中心改动失败：{ex.Message}");
        }
        finally
        {
            _hubSyncing = false;
        }
    }

    /// <summary>
    /// 把「真正卸载时」的清理登记给宿主（API 2026-10-17 新增）。
    ///
    /// 与 <see cref="TwoFactorWidget.OnDeactivate"/> 的分工：
    /// <list type="bullet">
    ///   <item><b>禁用 / 重载 / 卸载</b> —— 宿主都会调组件的 <c>OnDeactivate</c>，
    ///         那里关掉配置窗口（否则窗口会作为幽灵留在屏幕上）；</item>
    ///   <item><b>只有真正卸载</b> —— 宿主执行这里登记的动作。它比 OnDeactivate 多一步：
    ///         删掉 <c>%TEMP%\Nps2FA\</c> 里的教程副本（可再生的临时产物）；
    ///         密钥库与密钥属于用户资产，**明确保留**，卸载重装后还能接着用。</item>
    /// </list>
    ///
    /// ★ 为什么要 try/catch ★ 这条 API 是本版宿主才有的。老宿主上 JIT 解析这个接口方法时
    /// 会抛 <see cref="MissingMethodException"/> —— 插件不该因此加载失败，
    /// 退化为「不做卸载清理」即可（其它功能完全不受影响）。
    /// </summary>
    private void RegisterUninstallCleanup(IPluginHost host)
    {
        try
        {
            host.RegisterUninstallAction(CleanupSystemResidue);
        }
        catch (MissingMethodException)
        {
            // 老宿主没有这条 API：功能退化为「不注册」，不提示（用户对此无能为力，提示只会打扰）
        }
        catch
        {
            // 注册失败同样不该挡住插件加载
        }
    }

    /// <summary>
    /// 关掉插件自建的全部窗口。**幂等**，可在任意时刻重复调用。
    ///
    /// 窗口由 <see cref="PanelWindow"/> 自己建、自己销毁，宿主完全不知道它的存在 ——
    /// 插件被停用后如果不关，HWND 会一直留在屏幕上（进程还活着，系统不会替你回收），
    /// 用户看到的就是「插件都禁用了，配置窗口还开着」。
    /// </summary>
    /// <summary>
    /// 停用 / 卸载 / 被新实例替换时调用：退订宿主事件并关掉自建窗口。
    ///
    /// ★ 为什么必须做 ★ 宿主的 <c>SettingsChanged</c> 是进程级事件，订阅者被它强引用；
    /// 不退订的话，插件禁用后整个实例（加密库、字体面、教程缓存）都不会被回收，
    /// 而且旧实例还会继续响应设置变更、操作已经关闭的窗口。
    /// </summary>
    /// <summary>
    /// 宿主在停用 / 重载 / 卸载时调用（先于注销组件）。<see cref="DetachHost"/> 本身幂等，
    /// 组件 <c>OnDeactivate</c> 也会调一次，两条路径都走同一份清理。
    /// </summary>
    public void Dispose() => DetachHost();

    void ITwoFactorHost.DetachHost() => DetachHost();

    internal void DetachHost()
    {
        // 只退订，不清 _host：停用后宿主仍可能问一次组件状态（例如收起动画里的最后一帧），
        // 而 ITwoFactorHost.Host 在 null 时会抛。保留引用不会让插件无法回收 ——
        // 事件已退订，宿主这个根上已经没有指向本实例的引用。
        IPluginHost? host;
        lock (_gate) host = _host;

        if (host is not null)
        {
            try { host.SettingsChanged -= OnHubSettingsChanged; } catch { /* 宿主已停用 */ }
        }

        try { _pasteController?.Dispose(); } catch { /* 停用流程不该被清理失败中断 */ }
        try { CloseTransientWindows(); } catch { /* 停用流程不该被清理失败中断 */ }

        // 只在仍指向自己时摘除，避免把新实例的登记抹掉
        System.Threading.Interlocked.CompareExchange(ref _active, null, this);
    }

    private void CloseTransientWindows()
    {        ConfigWindow? window;
        lock (_gate)
        {
            window = _configWindow;
            _configWindow = null;
        }

        if (window is null) return;

        // Dispose 内部会 DestroyWindow（同步）并释放心跳定时器；已经关掉的实例上调用是安全的。
        try { window.Dispose(); } catch { /* 已释放 */ }
    }

    /// <summary>
    /// 真正卸载时的系统残留清理（由宿主在「实例还活着、文件还没删」时同步调用一次）。
    ///
    /// 清理范围**只有本插件自己的东西**：
    /// <list type="bullet">
    ///   <item>配置窗口（宿主不知道的自建 HWND）；</item>
    ///   <item><c>%TEMP%\Nps2FA\</c> —— 打开教程时落盘的 .md / .html 副本；</item>
    ///   <item>抓屏用的 GDI 对象不在这里处理：每次抓取都在 finally 里释放，没有长期持有。</item>
    /// </list>
    /// 密钥库、密钥、导出备份不在清理范围 —— 那是用户数据，卸载重装后应该还在。
    /// </summary>
    internal void CleanupSystemResidue()
    {
        CloseTransientWindows();

        try { TutorialHtmlExporter.DeleteOutputDirectory(out _); }
        catch { /* 删不掉（文件被占用等）不能挡住卸载；下次重装打开教程会覆盖重建 */ }
    }

    // ====================================================================
    // ITwoFactorHost / IPanelHost
    // ====================================================================

    public IPluginHost Host => _host
        ?? throw new InvalidOperationException("插件尚未初始化：Initialize 还没有被宿主调用");

    /// <summary>岛内组件的 Id（详情页开合靠它）。取自组件自己的常量，避免两处字符串漂移。</summary>
    public string WidgetId => TwoFactorWidget.WidgetId;

    public int DataVersion => Volatile.Read(ref _dataVersion);

    public void BumpDataVersion() => Interlocked.Increment(ref _dataVersion);

    /// <summary>
    /// 账户存储。
    ///
    /// ★ 为什么写成**显式接口实现** ★ <see cref="AccountStore"/> 是 <c>internal</c> 类型
    /// （它不该出现在插件对宿主公开的表面上），而本插件类必须是 <c>public</c>
    /// （宿主用 <c>Activator.CreateInstance</c> 反射实例化它）。
    /// 显式实现让这两个成员只经由接口可见，于是 internal 的类型不出现在 public 签名里 ——
    /// 这正是 C# 用来表达「对外面不暴露」的语言机制，比把整个存储类改成 public 干净得多。
    /// </summary>
    AccountStore IPanelHost.Store => _store;

    /// <summary>弹一条灵动岛提醒。任何失败都吞掉 —— 提醒只是反馈，不该影响主流程。</summary>
    public void Notify(string title, string body)
    {
        try
        {
            _host?.PostReminder(new ReminderData
            {
                Title = title,
                Body = body,
                Duration = TimeSpan.FromSeconds(4),
            });
        }
        catch
        {
            // 提醒发不出去不影响功能
        }
    }

    /// <summary>
    /// 写入系统剪贴板（输入框的复制 / 剪切、详情页的点一下复制）。
    ///
    /// ★ 必须重试 ★ 剪贴板是**全系统共享**的单一资源：任意一个进程正持有它时，
    /// <c>SetDataObject</c> 会抛 <see cref="ExternalException"/>（<c>CLIPBRD_E_CANT_OPEN</c>）。
    /// 这不是异常情况而是常态（输入法、浏览器、截图工具都在用），直接失败会让用户
    /// 以为「点了没反应」。等几十毫秒重试几次就能过 —— 这也是所有成熟客户端的做法。
    ///
    /// <c>copy: true</c> 让数据在宿主退出后依然留在剪贴板里：用户的下一步动作必然是切到浏览器去粘贴。
    /// </summary>
    public bool CopyToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;

        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                System.Windows.Forms.Clipboard.SetDataObject(text, true);
                return true;
            }
            catch (ExternalException) { Thread.Sleep(30); }
            catch (ThreadStateException) { Thread.Sleep(30); }   // 非 STA 线程（理论上不会发生，宿主是 [STAThread]）
            catch { return false; }
        }
        return false;
    }

    /// <summary>读剪贴板文本（输入框的粘贴）。空串表示没有可用文本；同样要重试。</summary>
    public string ReadClipboard()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (!System.Windows.Forms.Clipboard.ContainsText()) return "";
                return System.Windows.Forms.Clipboard.GetText() ?? "";
            }
            catch (ExternalException) { Thread.Sleep(30); }
            catch (ThreadStateException) { Thread.Sleep(30); }
            catch { return ""; }
        }
        return "";
    }

    /// <summary>
    /// 修改并持久化偏好（详情页的「遮码」开关、上次选中的账户）。
    ///
    /// ★ 「值真的变了才落盘」★ 详情页每复制一次验证码都会写一次 <c>SelectedAccountId</c>；
    /// 同一个账户连点十次却要重新加密 + 原子替换整个密钥库十次，是纯粹的浪费与磨损。
    /// 所以先比一遍序列化结果，相同就直接返回（连数据版本都不自增，避免无谓的重绘）。
    ///
    /// 写成显式接口实现的原因同 <see cref="IPanelHost.Store"/>：<c>PluginPrefs</c> 是 internal 类型。
    /// </summary>
    void IPanelHost.UpdatePrefs(Action<PluginPrefs> mutate)
    {
        if (mutate == null) return;

        try
        {
            var current = _store.PrefsSnapshot();
            var next = current.Clone();
            mutate(next);

            if (JsonSerializer.Serialize(current) == JsonSerializer.Serialize(next)) return;

            if (!_store.Commit(_store.Snapshot(), next, out string error))
            {
                // 写盘失败不打断界面（内存态照常生效），但必须如实说出来，否则用户以为「已经存住了」
                Notify("双因素验证", error);
            }

            BumpDataVersion();
            PushHubSettings();                     // 让设置中心同步显示（内部改动不会自己走到那边）
            try { _host?.InvalidateWidgetLayout(); } catch { /* 宿主未就绪 */ }
        }
        catch (Exception ex)
        {
            Notify("双因素验证", $"保存设置失败：{ex.Message}");
        }
    }

    /// <summary>组件停用（禁用 / 重载 / 卸载）时关掉自建窗口 —— 见 <see cref="CloseTransientWindows"/>。</summary>
    void ITwoFactorHost.CloseTransientUi() => CloseTransientWindows();

    bool ITwoFactorHost.StartSequentialPaste(TwoFactorAccount account)
    {
        var controller = _pasteController ??= new SequentialPasteController(Notify);
        return controller.Start(account);
    }

    void ITwoFactorHost.CancelSequentialPaste() => _pasteController?.Cancel(silent: true);

    (int Current, int Total) ITwoFactorHost.SequentialPasteProgress(string accountId)
        => _pasteController?.ActiveProgress(accountId) ?? (0, 0);

    /// <summary>
    /// 打开（或激活）配置窗口。已开着时只把它提到前台 ——
    /// 「关掉再开一个」会把用户正在输入框里敲到一半的内容丢掉，而重开窗口本身并不是用户想要的结果。
    /// </summary>
    public void OpenConfigWindow()
    {
        try
        {
            ConfigWindow window;
            lock (_gate)
            {
                if (_configWindow is { IsOpen: true } alive)
                {
                    alive.Activate();
                    return;
                }

                // 上一轮关掉的实例：Dispose 是幂等的，顺手清掉引用
                try { _configWindow?.Dispose(); } catch { /* 已释放 */ }
                window = new ConfigWindow(this);
                _configWindow = window;
            }

            if (!window.Show())
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_configWindow, window)) _configWindow = null;
                }
                try { window.Dispose(); } catch { /* 已释放 */ }
                Notify("双因素验证", "配置窗口创建失败（自建窗口无法建立）");
            }
        }
        catch (Exception ex)
        {
            Notify("双因素验证", $"打开配置窗口失败：{ex.Message}");
        }
    }

    // ====================================================================
    // 配置教程（IPanelHost）
    // ====================================================================

    /// <summary>
    /// 打开「配置教程」：定位 <c>配置教程.md</c> → 落盘一份 Markdown → 编译成独立 HTML →
    /// 用系统默认浏览器打开，并返回**真实结论**给面板的状态行。
    ///
    /// ── 为什么教程要做成「导出 HTML 交给浏览器」，而不是在配置面板里画 ──────────
    /// 面板只能拿到「画 / 鼠标 / 键盘」三路事件（它是自建的分层窗口，连滚动条都要自己实现），
    /// 教程里的链接点不动、长文要自己写翻页、代码块没法选中复制；
    /// 浏览器天然具备全部能力。所以分工是：插件只负责「定位文档 → 落盘 → 编译 → 唤起浏览器」，
    /// 阅读与交互交给浏览器。这条做法与同作者的 NpsPushBridge 插件完全一致（同一套实现照搬）。
    ///
    /// ── 为什么返回字符串而不是 void ────────────────────────────────────────
    /// 见 <see cref="IPanelHost.OpenTutorial"/>：面板只有一条状态行，必须能显示**真实**结论，
    /// 否则失败时用户看到的是假的「已打开」。因此这里把 <see cref="TutorialHtmlExporter.Result"/>
    /// 的三段路径 / 失败原因收敛成一句话交出去。
    ///
    /// ── 为什么永不抛异常 ──────────────────────────────────────────────────
    /// 教程打不开只是少了个帮助文档，绝不该让配置窗口崩掉或用异常打断用户。
    /// <see cref="TutorialHtmlExporter.Export(TutorialDoc, bool)"/> 内部已做到不抛，
    /// 这里再包一层是防它将来被改坏（与 <see cref="CopyToClipboard"/> 同一条原则）。
    /// </summary>
    public string OpenTutorial()
    {
        TutorialHtmlExporter.Result result;
        try
        {
            result = TutorialHtmlExporter.Export(_tutorialDoc);
        }
        catch (Exception ex)
        {
            return $"打开配置教程失败：{ex.Message}";
        }

        if (!result.Ok)
        {
            // 文案里已经包含「未找到 / 目录不可写 / 浏览器打不开」的具体原因，原样透出即可
            return $"打开配置教程失败：{result.Error}";
        }

        // 报出正文来源与 HTML 的真实落点：用户想再打开一次、或想核对渲染结果时知道去哪儿找；
        // 「来源」那一截也让「这次用的是内置的那份还是磁盘上的那份」在界面上一眼可辨。
        return $"配置教程已在浏览器中打开（{_tutorialDoc.DescribeSource()}）：{result.HtmlPath}";
    }

    // ====================================================================
    // 扫码添加（IPanelHost，用户 2026-09-29 要求）
    // ====================================================================

    /// <summary>
    /// 截屏识别。★ 必须由配置窗口来做，而不是在这里直接抓屏 ★
    /// 抓屏前要把配置窗口**藏起来**（否则抓到的第一层就是它自己），而"藏"这件事需要 HWND ——
    /// 面板没有窗口，插件本体也没有直接持有窗口，只有 <see cref="ConfigWindow"/> 有。
    /// 所以这里只做一件事：把意图转给窗口；窗口不在（或没开）时如实说明。
    /// </summary>
    QrScanOutcome IPanelHost.ScanQrFromScreen()
    {
        if (_configWindow is not { IsOpen: true } window)
            return QrScanOutcome.Fail("配置窗口没有打开，无法在抓屏前把它藏起来（请先打开配置窗口再点「截屏扫码」）");

        try
        {
            return window.ScanQrFromScreen();
        }
        catch (Exception ex)
        {
            // 窗口已经没了 / 桌面会话不可用 —— 收敛成一句可读文案，绝不把异常抛给面板
            return QrScanOutcome.Fail($"截屏识别失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 导入二维码图片。这条路**不需要窗口**（只是读一个文件 + 解码），所以与上一条分开实现。
    /// </summary>
    QrScanOutcome IPanelHost.ScanQrFromImage(string imagePath)
    {
        try
        {
            return QrScan.FromImageFile(imagePath);
        }
        catch (Exception ex)
        {
            return QrScanOutcome.Fail($"识别图片里的二维码失败：{ex.Message}");
        }
    }

    // ====================================================================
    // 内部工具
    // ====================================================================

    /// <summary>
    /// 首次加载时把密钥库的真实状态告诉用户。
    ///
    /// ★ 为什么这条提醒是必须的 ★ 插件出问题时最糟的表现是「静默」：岛上空空如也、
    /// 点开详情页什么也没有，用户完全不知道下一步该做什么。尤其是三种需要人工干预的状态
    /// （本机密钥丢失 / 需要备份口令 / 文件损坏），必须主动说清楚**下一步点哪里**。
    ///
    /// ★ 文案必须是「自己能兑现的」★
    /// <see cref="ReminderData.OnClick"/> 在宿主当前版本里是**死的**：
    /// <c>PluginHost.PostReminder</c> 只把 <see cref="ReminderData"/> 转成 <c>ToastData</c>
    /// （AppName/Title/Body/NotificationId），而 <c>ToastData</c> 根本没有回调字段 ——
    /// 回调被静默丢弃，点提醒不会有任何反应。
    /// 所以我们仍然填 <c>OnClick</c>（零成本，将来宿主支持了就自动生效），
    /// 但**正文里绝不承诺它**：能走的入口只有两个 ——
    /// 右键岛上的盾牌（<see cref="TwoFactorWidget.OnRightClick"/>）、详情页右上角的「配置」。
    /// </summary>
    private void AnnounceVaultState(IPluginHost host)
    {
        try
        {
            switch (_store.State)
            {
                case VaultState.Empty:
                    host.PostReminder(new ReminderData
                    {
                        Title = "双因素验证已就绪",
                        Body = "还没有添加密钥 —— 右键点岛上的盾牌图标打开配置；左键点它看验证码",
                        Duration = TimeSpan.FromSeconds(8),
                        OnClick = OpenConfigWindow,
                    });
                    break;

                case VaultState.MissingKey:
                case VaultState.NeedPassphrase:
                case VaultState.Damaged:
                    // 这三种状态都**不会**丢数据，只是需要用户做一次恢复动作。
                    // Status 里已经是「说清了原因 + 说清了下一步」的整句，原样透出去即可；
                    // 这里再补一句入口提示，免得用户只知道「要处理」却不知道从哪儿进去。
                    host.PostReminder(new ReminderData
                    {
                        Title = "双因素验证：密钥库需要处理",
                        Body = $"{_store.Status} —— 右键点岛上的盾牌图标打开配置",
                        Duration = TimeSpan.FromSeconds(12),
                        OnClick = OpenConfigWindow,
                    });
                    break;

                // Ready：什么都不弹（正常的插件不该在启动时刷存在感）
            }
        }
        catch
        {
            // 提醒只是锦上添花
        }
    }

    /// <summary>
    /// 读不到程序集元数据时的**兜底版本号**。
    ///
    /// ★ 为什么把它提出来当常量 ★
    /// 它原来是写在方法里的字符串字面量，于是「升号时忘了改它」不会有任何提示 ——
    /// 一旦程序集元数据读取失败（`AssemblyInformationalVersion` 缺失、单文件捆绑、加固工具剥元数据…），
    /// 插件就会对外报一个**旧版本号**，而市场与插件中心显示的是新号：
    /// 用户看到「已更新到 1.1.0」却被告知「当前 1.0.0」，然后不断重复更新。
    /// 提成常量之后，验证工程可以断言它 == csproj 的 <c>&lt;Version&gt;</c>，
    /// 漂移会当场变红。
    ///
    /// ⚠️ **升号时这个常量必须跟着改**（验证工程里那条断言就是为此存在的）。
    /// </summary>
    internal const string FallbackVersion = "1.6.0";

    /// <summary>取 <c>AssemblyInformationalVersion</c>（= csproj 的 &lt;Version&gt;），失败时退回程序集版本号。</summary>
    private static string ReadInformationalVersion()
    {
        try
        {
            var assembly = typeof(Nps2FAPlugin).Assembly;

            string? informational = assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

            if (!string.IsNullOrWhiteSpace(informational))
                return informational!.Split('+')[0];

            var version = assembly.GetName().Version;
            if (version != null) return $"{version.Major}.{version.Minor}.{version.Build}";
        }
        catch
        {
            // 读元数据失败不该让插件加载不了
        }

        return FallbackVersion;
    }
}
