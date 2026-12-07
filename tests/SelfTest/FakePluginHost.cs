using NotchPeninsula.Plugins;
using SkiaSharp;

namespace Nps2FA.SelfTest;

/// <summary>
/// 宿主（<see cref="IPluginHost"/>）的测试替身：把「注册 / 提醒 / 详情页开合 / 设置读写」这些
/// 可观测的副作用全换成可断言的内存对象。
///
/// ★ 为什么必须有它 ★ <see cref="HostIntegrationTests"/> 加载的是**真正要发出去的那个 dll**，
/// 而插件对宿主的一切请求都要经过 <see cref="IPluginHost"/>。没有替身就只能启动真宿主、
/// 靠人肉点一遍 —— 那样既跑不进 CI，也说不清「到底注册了几个组件」「点一下到底调了什么」。
///
/// 这里只实现插件真正用到的那几个成员（见 <c>src</c> 里对 <c>_host</c> 的调用点），
/// 其余一律给一个「不做事但可计数」的实现：不实现会让接口编译不过，
/// 实现成抛异常则会在宿主未来新增调用点时把测试炸掉（那些调用点大多无害）。
/// </summary>
internal sealed class FakePluginHost : IPluginHost
{
    /// <summary>插件注册的岛内组件。</summary>
    public List<IWidget> Widgets { get; } = new();

    public List<ISecondaryWidget> SecondaryWidgets { get; } = new();

    public List<ISettingsPage> SettingsPages { get; } = new();

    /// <summary>宿主收到的一次性提醒。</summary>
    public List<ReminderData> Reminders { get; } = new();

    /// <summary><see cref="ToggleDetailPage"/> 被调用的组件 Id（按顺序）。</summary>
    public List<string> ToggledDetailPages { get; } = new();

    /// <summary><see cref="OpenDetailPage"/> / <see cref="CloseDetailPage"/> 的调用次数。</summary>
    public int OpenDetailPageCalls { get; private set; }
    public int CloseDetailPageCalls { get; private set; }

    /// <summary>宽度缓存失效次数 —— 断言「改了数据后确实通知了宿主重测」。</summary>
    public int InvalidateLayoutCalls { get; private set; }

    public int RedrawRequests { get; private set; }

    /// <summary>模拟宿主设置存储（真实宿主会加 <c>Plugin.&lt;id&gt;.</c> 前缀隔离）。</summary>
    public Dictionary<string, string> Settings { get; } = new(StringComparer.Ordinal);

    /// <summary>返回给插件的「本插件行剩余可用宽度」。</summary>
    public float RowBudget { get; set; } = 1920f;

    public RenderTheme CurrentTheme { get; } = new(
        new SKColor(240, 240, 240),
        new SKColor(160, 160, 160),
        new SKColor(32, 32, 32),
        1f,
        12f);

    /// <summary>
    /// 接口要求的事件。刻意写成显式 add/remove 而**不留后备字段**：
    /// 留字段会换来一个「事件从未被使用」的编译警告，而本插件确实没有订阅设置变更
    /// （它自己就是设置的唯一写入方，不需要靠事件回环）。
    /// </summary>
    public event Action? SettingsChanged { add { } remove { } }

    public void RegisterWidget(IWidget widget)
    {
        ArgumentNullException.ThrowIfNull(widget);
        Widgets.Add(widget);
    }

    public void RegisterSecondaryWidget(ISecondaryWidget widget) => SecondaryWidgets.Add(widget);

    public void RegisterSettingsPage(ISettingsPage page) => SettingsPages.Add(page);

    public void PostReminder(ReminderData reminder) => Reminders.Add(reminder);

    public string GetSetting(string key, string fallback)
        => Settings.TryGetValue(key, out string? value) ? value : fallback;

    public void SetSetting(string key, string value) => Settings[key] = value;

    /// <summary>不真的起定时器 —— 需要触发的刷新由测试自己调回调。</summary>
    public IDisposable ScheduleRefresh(TimeSpan interval, Action callback) => new NoopDisposable();

    public void RequestRedraw() => RedrawRequests++;

    public void OpenDetailPage(string widgetId)
    {
        OpenDetailPageCalls++;
        ToggledDetailPages.Add(widgetId);
    }

    /// <summary>带结果版的详情页打开：替身里与 OpenDetailPage 同样记一笔（结果恒成功）。</summary>
    public bool TryOpenDetailPage(string widgetId)
    {
        OpenDetailPage(widgetId);
        return true;
    }

    public void CloseDetailPage() => CloseDetailPageCalls++;

    public bool ToggleDetailPage(string widgetId)
    {
        ToggledDetailPages.Add(widgetId);
        return Widgets.Any(w => w.Id == widgetId && w.DetailPage != null);
    }

    public void InvalidateWidgetLayout() => InvalidateLayoutCalls++;

    public float GetPluginRowBudget() => RowBudget;

    /// <summary>
    /// 插件**刻意不用**宿主的 <see cref="IPluginWindow"/>（它无法拖动 / 缩放 / 收不到方向键，
    /// 见 <c>PanelWindow</c> 的类注释），所以这里被调用到就说明设计走偏了 —— 直接抛。
    /// </summary>
    public IPluginWindow CreateWindow(string title, int width, int height)
        => throw new NotSupportedException("本插件自建窗口，不应调用 IPluginHost.CreateWindow");

    public bool StartFileDrag(IReadOnlyList<string> paths, bool allowMove = false) => false;

    // ---- 卸载登记（宿主 API 2026-10-17 新增）----

    /// <summary>插件登记「卸载时可删」的目录（宿主会在卸载弹窗里摆给用户看）。</summary>
    public List<string> UninstallDirectories { get; } = new();

    public void RegisterUninstallDirectory(string path) => UninstallDirectories.Add(path);

    /// <summary>插件登记的「卸载前操作」。★ 只在真正卸载时执行一次，重复注册覆盖 ★</summary>
    public Action? UninstallAction { get; private set; }

    /// <summary>登记次数（验证「重复注册以最后一次为准」用）。</summary>
    public int UninstallActionRegistrations { get; private set; }

    public void RegisterUninstallAction(Action action)
    {
        // 模拟「老宿主」：接口上没有这条成员时，调用会抛 MissingMethodException。
        // 用它验证插件把这条清理注册做成了**可降级**的（老宿主上照常加载、只是不做卸载清理）。
        if (ThrowOnUninstallActionRegistration)
            throw new MissingMethodException("模拟老宿主：IPluginHost.RegisterUninstallAction 不存在");

        UninstallAction = action;
        UninstallActionRegistrations++;
    }

    /// <summary>置 true = 模拟没有新 API 的老宿主。</summary>
    public bool ThrowOnUninstallActionRegistration { get; set; }

    /// <summary>模拟宿主真的执行一次卸载前操作（执行后摘掉，与宿主行为一致）。</summary>
    public void RunUninstallAction()
    {
        var action = UninstallAction;
        UninstallAction = null;
        action?.Invoke();
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }
}
