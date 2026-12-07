using System.Reflection;
using System.Runtime.InteropServices;

namespace Nps2FA.SelfTest;

/// <summary>
/// **真实开窗探针**：把真插件的配置窗口真的建出来，验证它「确实开得起来」。
///
/// ── 为什么这条不能进默认套件 ──────────────────────────────────────────────
/// 它会在用户的屏幕上**真的闪出一个窗口**（约几十毫秒），并且依赖「当前会话有桌面」这个前提。
/// 默认套件的原则是「不启动宿主、不开真窗口、纯逻辑可回归」，所以这一组必须显式开关：
/// <c>dotnet run --project tests/SelfTest -c Release -- --window-probe</c>
///
/// ── 它验的是哪一条用户反馈 ────────────────────────────────────────────────
/// 「现在打不开配置界面」。这次查出的两个真实成因是：
///   ① 提醒里的「点这条提醒打开配置」**永远无效** —— 宿主的 <c>PluginHost.PostReminder</c>
///      只把 <c>ReminderData</c> 转成 <c>ToastData</c>，而 <c>ToastData</c> 没有回调字段，
///      <c>OnClick</c> 被静默丢弃（见 Nps2FAPlugin.AnnounceVaultState 的注释）；
///   ② 详情页右上角那个「配置」按钮**根本看不见** —— 详情页整页被画到了岛体之外
///      （见 HostIntegrationTests 里的坐标断言）。
/// 于是「能进配置」的入口一个都没剩下。
/// 现在新增了「右键岛上的盾牌」这条入口，本探针负责证明**窗口本身是开得起来的** ——
/// 免得将来把因果搞反：入口通了，却发现窗口创建那一步本来就失败。
/// </summary>
internal static class WindowProbeTests
{
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    public static void Run(TestRunner t)
    {
        t.Group("★ 配置窗口：真实开窗探针（会在屏幕上闪一下；仅 --window-probe 时运行）");

        var plugin = new Nps2FAPlugin();
        var host = new FakePluginHost();

        t.NoThrow(() => plugin.Initialize(host), "插件在临时数据目录上初始化成功");
        t.NoThrow(plugin.OpenConfigWindow, "OpenConfigWindow 不抛异常");

        object? window = ReadPluginConfigWindow(plugin);
        t.True(window != null,
            "OpenConfigWindow 之后插件持有一个配置窗口实例（为 null = 窗口创建那一步就失败了，"
            + "而失败原因只会在灵动岛上弹一条提醒）");

        if (window == null) return;

        t.True(ReadProperty<bool>(window, "IsOpen"),
            "★ 配置窗口真的开起来了（IsOpen == true）—— 这就是「打不开配置界面」的守门断言 ★");

        // 配置窗口是「编排层」，真正持有 HWND 的是它内部那个自建窗口（PanelWindow）
        object? panelWindow = ReadField<object>(window, "_window");
        t.True(panelWindow != null, "配置窗口内部有自建的分层窗口实例（拖动 / 缩放 / 键盘都靠它）");
        if (panelWindow == null) return;

        // ── 窗口在 Windows 眼里可见吗 ──────────────────────────────────
        // 光有 IsOpen（插件自己的标志）还不够：窗口可能创建成功却不可见（忘了 WS_VISIBLE、
        // 被 UpdateLayeredWindow 贴成全透明）。IsWindowVisible 是系统给的答案。
        IntPtr hwnd = ReadField<IntPtr>(panelWindow, "_hwnd");
        t.NotEq(hwnd, IntPtr.Zero, "窗口有真实的 HWND");
        t.True(hwnd != IntPtr.Zero && IsWindowVisible(hwnd),
            "Windows 确认这个窗口是**可见**的（WS_VISIBLE 生效、没有被贴成全透明）");

        // ── 尺寸与位置 ─────────────────────────────────────────────────
        t.Eq(ReadProperty<(int Width, int Height)>(panelWindow, "LogicalSize"),
            (ConfigPanel.DefaultWidth, ConfigPanel.DefaultHeight),
            $"首次打开时窗口是默认尺寸 {ConfigPanel.DefaultWidth}×{ConfigPanel.DefaultHeight}（逻辑像素）");

        object state = ReadProperty<object>(panelWindow, "State");
        int x = ReadProperty<int>(state, "X"), y = ReadProperty<int>(state, "Y");
        int w = ReadProperty<int>(state, "Width"), h = ReadProperty<int>(state, "Height");
        t.Eq((w, h), (ConfigPanel.DefaultWidth, ConfigPanel.DefaultHeight), "状态里的尺寸与真实窗口一致");
        t.Info($"窗口位置：({x}, {y})，尺寸 {w}×{h}");

        // 位置必须落在某块屏幕内 —— 「窗口开了但开在屏幕外」在用户那里与「没开」没有区别。
        var screen = System.Windows.Forms.Screen.PrimaryScreen;
        if (screen != null)
        {
            var work = screen.WorkingArea;
            t.True(x >= work.Left - WindowState.MinVisibleTitle && x < work.Right
                   && y >= work.Top && y < work.Bottom,
                $"首次打开时窗口居中于主屏工作区（{work.Width}×{work.Height}），不会开到屏幕外 —— "
                + $"实际位置 ({x}, {y})");
        }

        // ── 再点一次：不能开出第二个窗口 ────────────────────────────────
        plugin.OpenConfigWindow();
        t.True(ReferenceEquals(window, ReadPluginConfigWindow(plugin)),
            "已开着时再点一次「配置」只是把同一个窗口提到前台，不会另开一个"
            + "（否则用户敲到一半的输入会被丢掉）");

        // ── 关掉并确认真的关了（否则会留下一个看不见的幽灵窗口占着资源）──
        ((IDisposable)window).Dispose();
        t.False(ReadProperty<bool>(window, "IsOpen"), "关掉之后 IsOpen 变回 false");
        t.False(hwnd != IntPtr.Zero && IsWindowVisible(hwnd), "关掉之后窗口在系统里也不再可见");
    }

    // ---- 反射小工具（配置窗口是 internal 类型，插件把实例藏在私有字段里）----

    private static object? ReadPluginConfigWindow(Nps2FAPlugin plugin)
        => typeof(Nps2FAPlugin)
            .GetField("_configWindow", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(plugin);

    // ★ 找不到就抛一句说清「哪个类型的哪个成员找不到」★ ——
    //   反射探针坏了必须表现成「探针需要更新」，而不是一句 NullReferenceException
    //   让人以为是被测代码的错（这次就把 _hwnd 找在了 ConfigWindow 上，
    //   而它其实属于内层的 PanelWindow，前一次尝试正是撞在这里）。
    private static T ReadField<T>(object target, string name)
    {
        var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{target.GetType().Name} 上找不到字段 {name}（探针需要更新）");
        return (T)field.GetValue(target)!;
    }

    private static T ReadProperty<T>(object target, string name)
    {
        var property = target.GetType().GetProperty(name,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{target.GetType().Name} 上找不到属性 {name}（探针需要更新）");
        return (T)property.GetValue(target)!;
    }
}
