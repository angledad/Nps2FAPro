using NotchPeninsula.Plugins;

namespace Nps2FA;

/// <summary>
/// 岛内组件、详情页、配置窗口都需要的能力 = <see cref="IPanelHost"/>（纯逻辑侧）
/// + 三项确实必须经由宿主的动作。
///
/// ★ 为什么拆成两个接口 ★
/// <see cref="IPanelHost"/> 不含任何宿主类型，所以配置面板能在**独立验证工程**里被直接编译与实例化；
/// 而本接口引用了宿主程序集，只有真正跑在宿主里的组件才需要它。
/// 拆开的成本是一行 <c>: IPanelHost</c>，收益是整块界面逻辑可自动化回归。
/// </summary>
internal interface ITwoFactorHost : IPanelHost
{
    /// <summary>宿主服务通道（提醒、详情页开关、布局重测）。</summary>
    IPluginHost Host { get; }

    /// <summary>本插件岛内组件的 Id（详情页开合要靠它）。</summary>
    string WidgetId { get; }

    /// <summary>打开（或激活）配置窗口。</summary>
    void OpenConfigWindow();

    /// <summary>启动该账号的一键三连粘贴（邮箱 → 密码 → 实时 2FA 验证码）。</summary>
    bool StartSequentialPaste(TwoFactorAccount account);

    /// <summary>取消当前正在进行的三连粘贴队列（例如用户单独点击了某个 2FA 验证码）。</summary>
    void CancelSequentialPaste();

    /// <summary>查询某账号当前三连粘贴进度；未激活返回 (0, 0)。</summary>
    (int Current, int Total) SequentialPasteProgress(string accountId);

    /// <summary>
    /// 关闭插件自己创建的窗口（配置窗口）。
    ///
    /// ★ 由岛内组件的 <c>OnDeactivate</c> 调用 ★ 宿主在插件被**禁用 / 重载 / 卸载**时
    /// 会依次调用已注册组件的 <c>OnDeactivate</c>（见宿主 <c>PluginHost.UnregisterPlugin</c>），
    /// 而本插件的配置窗口是自己用 <see cref="PanelWindow"/> 建的 —— 宿主不知道它存在，
    /// 不在这里主动关，窗口就会作为「幽灵窗口」留在屏幕上，直到宿主进程退出。
    ///
    /// 实现必须**幂等**且不抛异常：窗口可能已经关了、可能根本没开过。
    /// </summary>
    void CloseTransientUi();

    /// <summary>
    /// 退订宿主事件并释放自建资源。由岛内组件的 <c>OnDeactivate</c> 调用。
    ///
    /// ★ 为什么不能只靠「下次加载时再摘」★ 宿主的 <c>SettingsChanged</c> 是进程级事件、
    /// 强引用订阅者；插件禁用后若没人退订，整个插件实例（加密库、字体面、教程缓存）
    /// 都会留在宿主进程里，直到下一次加载才被替换 —— 而用户往往禁用了就不再加载。
    ///
    /// 实现必须**幂等**且不抛异常。
    /// </summary>
    void DetachHost();
}
