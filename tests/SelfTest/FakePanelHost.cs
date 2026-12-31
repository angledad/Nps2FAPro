namespace Nps2FA.SelfTest;

/// <summary>
/// 配置面板的测试替身：把 <see cref="IPanelHost"/> 全部换成可控的内存实现。
///
/// ★ 这就是把接口拆出来的全部价值 ★ 剪贴板、提醒、偏好持久化都被换成可断言的对象，
/// 于是「Ctrl+C 之后剪贴板里到底是什么」「点保存到底写没写盘」都能直接验，
/// 而不是靠人去开窗口点一遍再肉眼看。
/// </summary>
internal sealed class FakePanelHost : IPanelHost
{
    private int _version;

    /// <summary>
    /// 真实的存储（未「保存」时面板不会碰它）—— 仍然走真正的加密与文件写入。
    /// 构造时就 <c>Load()</c>：面板的第一件事就是读快照，替身必须表现得像一个真的宿主。
    /// </summary>
    public AccountStore Store { get; } = new();

    public FakePanelHost() => Store.Load();

    /// <summary>模拟的系统剪贴板。</summary>
    public string Clipboard { get; set; } = "";

    /// <summary>剪贴板写入是否成功（设 false 用来验「写不进去时绝不能删内容」）。</summary>
    public bool ClipboardWritable { get; set; } = true;

    /// <summary>收到的提醒（标题 + 正文）。</summary>
    public List<string> Notices { get; } = new();

    /// <summary>剪贴板被读取的次数。</summary>
    public int ClipboardReads { get; private set; }

    public int DataVersion => Volatile.Read(ref _version);

    public void BumpDataVersion() => Interlocked.Increment(ref _version);

    public void Notify(string title, string body) => Notices.Add($"{title} | {body}");

    public bool CopyToClipboard(string text)
    {
        if (!ClipboardWritable) return false;
        Clipboard = text;
        return true;
    }

    public string ReadClipboard()
    {
        ClipboardReads++;
        return Clipboard;
    }

    public void UpdatePrefs(Action<PluginPrefs> mutate)
    {
        var prefs = Store.PrefsSnapshot();
        mutate(prefs);
        Store.Commit(Store.Snapshot(), prefs, out _);
        BumpDataVersion();
    }

    /// <summary>「打开配置教程」被调用的次数。真实现会起进程开浏览器，替身只记数。</summary>
    public int OpenTutorialCalls { get; private set; }

    /// <summary>替身返回给面板的结论话术 —— 设成失败文案即可断言「面板如实显示失败，不谎称成功」。</summary>
    public string OpenTutorialMessage { get; set; } = "已打开配置教程（测试替身）";

    public string OpenTutorial()
    {
        OpenTutorialCalls++;
        return OpenTutorialMessage;
    }

    // ---- 扫码添加（用户 2026-09-29 要求）----

    /// <summary>「截屏扫码」被调用的次数。真实现会藏窗口 + 抓屏，替身只记数。</summary>
    public int ScanScreenCalls { get; private set; }

    /// <summary>替身给「截屏扫码」的返回结果 —— 设成失败即可断言面板如实显示、不谎称成功。</summary>
    public QrScanOutcome ScanScreenOutcome { get; set; }
        = QrScanOutcome.Success("otpauth://totp/GitHub:alice?secret=JBSWY3DPEHPK3PXP&issuer=GitHub",
            "已从屏幕识别到二维码（测试替身）");

    /// <summary>「导入二维码图片」被调用的次数，以及最后一次收到的文件路径。</summary>
    public int ScanImageCalls { get; private set; }
    public string LastScanImagePath { get; private set; } = "";

    public QrScanOutcome ScanImageOutcome { get; set; }
        = QrScanOutcome.Success("otpauth://totp/GitLab:bob?secret=JBSWY3DPEHPK3PXP&issuer=GitLab",
            "已从图片识别到二维码（测试替身）");

    public QrScanOutcome ScanQrFromScreen()
    {
        ScanScreenCalls++;
        return ScanScreenOutcome;
    }

    public QrScanOutcome ScanQrFromImage(string imagePath)
    {
        ScanImageCalls++;
        LastScanImagePath = imagePath ?? "";
        return ScanImageOutcome;
    }

    public WebDavConfig SavedWebDavConfig { get; set; } = new();
    public int AutoUploadCalls { get; private set; }

    public WebDavConfig LoadWebDavConfig() => SavedWebDavConfig.Clone();

    public void SaveWebDavConfig(WebDavConfig config) => SavedWebDavConfig = config.Clone();

    public void TriggerAutoWebDavUpload() => AutoUploadCalls++;
}
