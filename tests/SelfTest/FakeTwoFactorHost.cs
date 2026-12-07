using NotchPeninsula.Plugins;

namespace Nps2FA.SelfTest;

/// <summary>
/// 岛内组件 / 详情页的测试替身：把 <see cref="ITwoFactorHost"/> 全部换成可控的内存实现，
/// 其中最关键的一条是 **<see cref="OpenConfigWindow"/> 只记数、不真的开窗口**。
///
/// ★ 为什么不能直接拿真插件来测「右键开配置窗口」★
/// 真插件（<c>Nps2FAPlugin</c>）的 <c>OpenConfigWindow</c> 会创建真实的 Win32 分层窗口，
/// 而窗口**必须建在 UI 线程**上（消息循环在那里），所以它在测试进程里会真的在用户屏幕上闪一下，
/// 还会引入「有没有桌面会话」这类环境依赖。用一个只记数的替身，
/// 这条交互契约就变成了一条**纯逻辑、零副作用、任何环境都能跑**的断言。
///
/// 替身里的现实成分：
/// <list type="bullet">
///   <item><see cref="Store"/> 是真的 <see cref="AccountStore"/>（空库，不落盘）—— 组件每帧读它的快照；</item>
///   <item><see cref="Fake"/> 是 <see cref="FakePluginHost"/> —— 用来观测 <c>ToggleDetailPage</c> 这类宿主调用；</item>
///   <item>剪贴板 / 提醒 / 偏好都换成内存实现，与 <see cref="FakePanelHost"/> 同一套口径。</item>
/// </list>
/// </summary>
internal sealed class FakeTwoFactorHost : ITwoFactorHost
{
    private int _version;

    /// <summary>宿主服务通道（组件左键要调它的 <c>ToggleDetailPage</c>）。</summary>
    public FakePluginHost Fake { get; } = new();

    IPluginHost ITwoFactorHost.Host => Fake;

    public string WidgetId => TwoFactorWidget.WidgetId;

    /// <summary>
    /// <c>OpenConfigWindow</c> 被调用的次数 —— **本替身存在的全部理由**。
    /// 右键必须让它 +1；组件自己不该再顺手切换详情页（那会把宿主刚展开的面板收起来）。
    /// </summary>
    public int OpenConfigCalls { get; private set; }

    public AccountStore Store { get; } = new();

    public List<string> Notices { get; } = new();

    public int DataVersion => Volatile.Read(ref _version);

    public void BumpDataVersion() => Interlocked.Increment(ref _version);

    public void Notify(string title, string body) => Notices.Add($"{title} | {body}");

    /// <summary>最后一次写进剪贴板的内容（断言「复制的是真实码而不是遮码点」用）。</summary>
    public string LastClipboard { get; internal set; } = "";

    public bool CopyToClipboard(string text)
    {
        LastClipboard = text;
        return true;
    }

    public string ReadClipboard() => "";

    public void OpenConfigWindow() => OpenConfigCalls++;

    /// <summary>「关闭插件自建窗口」被调用的次数（组件 OnDeactivate 应调它一次）。</summary>
    public int CloseTransientUiCalls { get; private set; }

    public void CloseTransientUi() => CloseTransientUiCalls++;

    /// <summary>「打开配置教程」被调用的次数（详情页/组件不该碰它，只有配置面板会调）。</summary>
    public int OpenTutorialCalls { get; private set; }

    public string OpenTutorial()
    {
        OpenTutorialCalls++;
        return "已打开配置教程（测试替身）";
    }

    /// <summary>「截屏扫码」被调用的次数（详情页/组件不该碰它，只有配置面板会调）。</summary>
    public int ScanScreenCalls { get; private set; }

    public QrScanOutcome ScanQrFromScreen()
    {
        ScanScreenCalls++;
        return QrScanOutcome.Fail("（测试替身：不应被调用）");
    }

    public QrScanOutcome ScanQrFromImage(string imagePath)
        => QrScanOutcome.Fail("（测试替身：不应被调用）");

    public void UpdatePrefs(Action<PluginPrefs> mutate)
    {
        if (mutate == null) return;
        var prefs = Store.PrefsSnapshot();
        mutate(prefs);
        Store.Commit(Store.Snapshot(), prefs, out _);
        BumpDataVersion();
    }
}
