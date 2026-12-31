using NotchPeninsula.Plugins;
using SkiaSharp;

namespace Nps2FA;

/// <summary>
/// 把 <see cref="ConfigPanel"/>（纯绘制 + 纯逻辑）接到一个真实的窗口上。
///
/// ── 为什么是「自建窗口」而不是宿主的 <c>IPluginWindow</c> ───────────────────
/// 用户对这一条的要求原文是「**自定义窗口（配置菜单，允许基本窗口操作）**」。
/// 宿主的窗口工厂在这三点上做不到，所以这里用自建的 <see cref="PanelWindow"/>：
/// <list type="number">
///   <item>宿主窗口每次重绘都用 <c>UpdateLayeredWindow(…, pptDst, psize, …)</c> 把位置和尺寸写回创建值
///         ⇒ **拖动和缩放留不住**（下一帧就被弹回去）；</item>
///   <item>宿主窗口只转发 <c>WM_CHAR</c> ⇒ **方向键 / Home / End / Delete 一个都收不到**，
///         而「真实的输入框」必须支持在文本中间定位与改写；</item>
///   <item>宿主窗口没有 <c>CS_DBLCLKS</c>、没有尺寸接口。</item>
/// </list>
/// 自建窗口一次解决全部三条，且**不修改宿主任何源码** —— 只是不再使用它的窗口工厂。
///
/// ── 本类的职责边界 ──────────────────────────────────────────────────────
/// 只做「窗口 ↔ 面板」的翻译与编排：把消息转成面板调用、把面板的请求（置顶 / 重绘 / 弹文件框 / 关窗）
/// 落成真实动作、把窗口尺寸与置顶状态持久化。**任何布局、命中、文本编辑的判断都在面板里**，
/// 这样那些逻辑才能在没有窗口的环境中被逐条断言（见独立验证工程）。
/// </summary>
internal sealed class ConfigWindow : IDisposable
{
    /// <summary>
    /// 窗口状态的宿主设置键。带 <c>.v1</c> 后缀是为了**将来换格式时不与旧值打架**
    /// （旧键留着不影响，新键从默认值开始）。
    /// </summary>
    private const string WindowStateKey = "ConfigWindowState.v1";

    /// <summary>窗口标题（同时是任务栏提示文本；窗口本身是 TOOLWINDOW，不进任务栏）。</summary>
    private const string WindowTitle = "2FA 快捷登录 — 配置";

    /// <summary>
    /// 心跳周期（毫秒）。只用来驱动光标闪烁与状态行到期；**没有输入框聚焦时**
    /// 每次心跳只做一次布尔读取，不做系统调用、不重绘。
    /// </summary>
    private const int HeartbeatMs = 60;

    private readonly ITwoFactorHost _owner;
    private readonly IPluginHost _host;
    private readonly ConfigPanel _panel;
    private readonly PanelWindow _window;

    /// <summary>心跳定时器。**每次开窗新建、关窗释放** —— 窗口是短命对象，共用一个全局定时器反而要处理悬空引用。</summary>
    private System.Threading.Timer? _heartbeat;

    private volatile bool _disposed;

    public ConfigWindow(ITwoFactorHost owner)
    {
        _owner = owner;
        _host = owner.Host;
        _panel = new ConfigPanel(owner);

        // ★ 尺寸/位置从宿主设置里读回 ★
        // 解析失败一律降级为「没记过」→ 居中显示（见 WindowState.Parse）。
        // 这里绝不抛异常：一个读坏了的设置值不该让「打开配置」整个失败。
        WindowState state;
        try
        {
            state = WindowState.Parse(_host.GetSetting(WindowStateKey, ""),
                ConfigPanel.DefaultWidth, ConfigPanel.DefaultHeight);
        }
        catch
        {
            state = new WindowState { Width = ConfigPanel.DefaultWidth, Height = ConfigPanel.DefaultHeight };
        }

        _panel.TopmostActive = state.Topmost;

        _window = new PanelWindow(
            WindowTitle,
            state,
            (int)ConfigPanel.MinWidth,
            (int)ConfigPanel.MinHeight,
            draw: _panel.Draw,
            mouseDown: _panel.OnMouseDown,
            mouseMove: _panel.OnMouseMove,
            mouseUp: _panel.OnMouseUp,
            onChar: _panel.OnChar,
            onKey: _panel.OnSpecialKey,
            onWheel: _panel.OnWheel);

        // 标题条整条都是拖动区（返回 HTCAPTION），而「置顶」按钮正好落在里面 ——
        // 不排除就会被当成拖窗口，按钮等于半死。几何知识在面板那边，所以只提供这个钩子。
        _window.ClientAreaOverride = _panel.WantsMouseAt;

        _window.Resized = (_, _) => _window.RequestRedraw();
        _window.CloseRequested = RequestClose;

        // 面板 → 窗口 的四条请求
        _panel.TopmostToggleRequested = ToggleTopmost;
        _panel.InvalidateRequested = () => _window.RequestRedraw();
        _panel.DiscardRequested = CloseNow;
        _panel.FileDialogRequested = ShowFileDialog;

        // ★ 保存成功后必须通知宿主重测岛内组件宽度 ★
        // 别名改了、账户增删了都会改变「完整显示所需宽度」；宿主的宽度是**按组件注册表版本缓存**的，
        // 不主动失效就会一直用旧宽度布局（岛上的文字被截断或留一大块空白）。
        // 同时自增一次数据版本，让岛上组件与详情页**立刻**换掉各自的缓存 ——
        // 否则刚保存完，岛上还是旧别名 / 已经删掉的那条还在。
        _panel.LayoutRefreshRequested = () =>
        {
            _owner.BumpDataVersion();
            try { _host.InvalidateWidgetLayout(); } catch { /* 宿主尚未就绪时忽略 */ }
            try { _host.RequestRedraw(); } catch { /* 同上 */ }
        };
    }

    /// <summary>窗口当前是否真的开着。</summary>
    public bool IsOpen => !_disposed && _window.IsOpen;

    /// <summary>面板（插件侧读取「是否有未保存修改」等状态用）。</summary>
    public ConfigPanel Panel => _panel;

    // ====================================================================
    // 开 / 关
    // ====================================================================

    /// <summary>
    /// 创建并显示窗口。返回 false 表示窗口没能建立（此时调用方应把它丢掉并如实告知用户，
    /// 而不是留着一个「点不开的配置」）。
    /// </summary>
    public bool Show()
    {
        if (_disposed) return false;

        try { _panel.Reload(); } catch { /* 磁盘读失败不该让窗口打不开，面板自己有状态行 */ }

        if (!_window.Show()) return false;

        // 窗口是唯一的置顶真源：创建过程中可能因为 DPI / exStyle 调整而变过，回读一次写进面板
        _panel.TopmostActive = _window.Topmost;

        _heartbeat = new System.Threading.Timer(_ => Heartbeat(), null, HeartbeatMs, HeartbeatMs);
        return true;
    }

    /// <summary>把已经开着的窗口提到前台（用户在详情页上再点一次「配置」时走这条）。</summary>
    public void Activate() => _window.Activate();

    /// <summary>请求重绘（外部改了数据后调用）。</summary>
    public void RequestRedraw() => _window.RequestRedraw();

    /// <summary>从磁盘重新装载（导入备份后等）。</summary>
    public void Reload()
    {
        try { _panel.Reload(); } catch { /* 同上 */ }
        _window.RequestRedraw();
    }

    /// <summary>
    /// 用户要求关窗（点关闭按钮 / 按 Esc / 点标题栏的 X）。
    ///
    /// ★ 这里的关键是「有未保存的修改就先问」★
    /// 面板返回 true = 它已经弹了询问条，窗口**先别关**（面板在等用户点「保存并关闭 / 放弃并关闭 / 取消」）；
    /// 返回 false = 没有未保存的修改，直接关。
    /// </summary>
    private void RequestClose()
    {
        bool handled;
        try { handled = _panel.HandleCloseRequest(); }
        catch { handled = false; }   // 面板异常就按「可以直接关」处理，否则窗口会变成一个关不掉的幽灵

        if (!handled) CloseNow();
        else _window.RequestRedraw();
    }

    /// <summary>真正关窗：先把窗口状态落盘，再销毁窗口与定时器。</summary>
    private void CloseNow()
    {
        SaveWindowState();
        Dispose();
    }

    /// <summary>
    /// 把尺寸 / 位置 / 置顶写回宿主设置。
    ///
    /// ★ 时机只有这一个 ★ 只有窗口还活着时才读得到「被拖到哪、拉到多大」；
    /// 用户点关闭那一刻是最后机会。写失败也不该影响关窗，所以整段吞异常。
    /// </summary>
    private void SaveWindowState()
    {
        try { _host.SetSetting(WindowStateKey, _window.State.Serialize()); }
        catch { /* 设置写入失败不影响关闭 */ }
    }

    /// <summary>切换置顶。按钮状态由面板自己画，所以切换后必须回写并重绘一次。</summary>
    private void ToggleTopmost()
    {
        bool next = !_window.Topmost;
        _window.SetTopmost(next);
        _panel.TopmostActive = next;
        _window.RequestRedraw();
    }

    // ====================================================================
    // 心跳
    // ====================================================================

    /// <summary>
    /// 约 16Hz 的轻量心跳：光标闪烁 + 状态行到期。
    ///
    /// ★ 为什么可以跑在后台线程 ★ 面板内部的一切都在同一把锁下；这里只调
    /// <see cref="ConfigPanel.NeedsTicks"/>（一次布尔读取）与 <see cref="ConfigPanel.Tick"/>，
    /// 重绘请求走 <c>PostMessage</c>（本身线程安全），真正的绘制仍在 UI 线程发生。
    /// 任何异常都吞掉：心跳绝不该把宿主拖下水。
    /// </summary>
    private void Heartbeat()
    {
        if (_disposed) return;

        try
        {
            if (_panel.NeedsTicks && _panel.Tick()) _window.RequestRedraw();
        }
        catch
        {
            // 下一次心跳照常
        }
    }

    // ====================================================================
    // 文件对话框
    // ====================================================================

    /// <summary>
    /// 面板要求弹一个文件选择框（导出 = 保存框，导入 = 打开框，二维码 = 打开图片）。
    /// 返回 null 表示用户取消。
    ///
    /// 面板不引用 WinForms（它要能被独立验证工程编译），所以这条通路走回调。
    /// 模态对话框在宿主自己的消息循环里是安全的。
    ///
    /// <paramref name="purpose"/> 说明"要挑什么"：<c>""</c> = 密钥库备份，<c>"qr"</c> = 二维码图片。
    /// 用它而不是让面板拼过滤串：过滤串是 WinForms 的方言，面板不该知道这种细节。
    /// </summary>
    private string? ShowFileDialog(bool save, string suggested, string purpose)
    {
        try
        {
            if (purpose == "qr")
            {
                using var imagePicker = new System.Windows.Forms.OpenFileDialog
                {
                    Title = "选择包含二维码的图片",
                    Filter = "图片 (*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp)|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp"
                           + "|所有文件 (*.*)|*.*",
                    CheckFileExists = true,
                    Multiselect = false,
                    RestoreDirectory = true,
                };
                return imagePicker.ShowDialog() == System.Windows.Forms.DialogResult.OK ? imagePicker.FileName : null;
            }

            if (save)
            {
                using var dialog = new System.Windows.Forms.SaveFileDialog
                {
                    Title = "导出 NPS 2FA 加密备份",
                    Filter = "NPS 2FA 加密备份 (*.npsbk)|*.npsbk|所有文件 (*.*)|*.*",
                    DefaultExt = "npsbk",
                    AddExtension = true,
                    OverwritePrompt = true,   // 覆盖已有备份前必须确认：备份是「最后一道防线」，误覆盖不可逆
                    RestoreDirectory = true,
                    FileName = string.IsNullOrWhiteSpace(suggested) ? "nps2fa-backup.npsbk" : suggested,
                };
                return dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dialog.FileName : null;
            }

            using var open = new System.Windows.Forms.OpenFileDialog
            {
                Title = "导入 NPS 2FA 加密备份",
                Filter = "NPS 2FA 加密备份 (*.npsbk)|*.npsbk|所有文件 (*.*)|*.*",
                CheckFileExists = true,
                Multiselect = false,
                RestoreDirectory = true,
            };
            return open.ShowDialog() == System.Windows.Forms.DialogResult.OK ? open.FileName : null;
        }
        catch
        {
            // 弹框失败（罕见）时按「用户取消」处理，界面不受影响
            return null;
        }
    }

    // ====================================================================
    // 截屏扫码（用户 2026-09-29 要求）
    // ====================================================================

    /// <summary>
    /// 把窗口藏起来 → 抓整屏 → 找二维码 → 把窗口放回来。
    ///
    /// ★ 四步的顺序都不能动 ★
    /// <list type="number">
    ///   <item><b>先藏</b>：屏幕上通常已经把平台的二维码显示了（浏览器里），而配置窗口正压在上面，
    ///         不藏就必然抓到配置窗口自己；</item>
    ///   <item><b>等一下</b>：<c>ShowWindow(SW_HIDE)</c> 之后桌面合成器不一定立刻把窗口撤掉，
    ///         立刻抓屏可能抓到残影。180 毫秒是"足够撤下去、用户又察觉不到"的折中；</item>
    ///   <item>抓屏与解码见 <see cref="QrScan.FromScreen"/>；</item>
    ///   <item><b>无论成功失败都要放回来</b>（放在 <c>finally</c> 里）—— 否则一次失败就把用户的配置窗口
    ///         永久藏了起来，只能靠再点一次托盘图标找回，属于"报错把界面弄没了"的事故。</item>
    /// </list>
    /// </summary>
    public QrScanOutcome ScanQrFromScreen()
    {
        bool wasVisible = _window.IsOpen;
        if (wasVisible)
        {
            _window.HideTemporarily();
            try { System.Threading.Thread.Sleep(180); } catch { /* 睡不了就直接抓 */ }
        }

        try
        {
            return QrScan.FromScreen();
        }
        finally
        {
            if (wasVisible) _window.RestoreAfterHide();
        }
    }

    // ====================================================================
    // 释放
    // ====================================================================

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _heartbeat?.Dispose(); } catch { /* 已释放 */ }
        _heartbeat = null;

        try { _window.Dispose(); } catch { /* 已销毁 */ }
    }
}
