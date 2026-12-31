namespace Nps2FA;

/// <summary>
/// 配置面板需要的全部外部能力（**不含任何宿主程序集类型**）。
///
/// ★ 为什么单独一个文件、单独一个接口 ★
/// 只要这个接口不引用宿主类型，配置面板就能被**独立验证工程**直接编译并实例化，于是
/// 「输入框的光标位置 / 选区 / 复制粘贴 / Tab 切换焦点 / 保存前后的数据一致性」这些
/// 最容易写错、又最难靠肉眼发现的行为，全都能变成可回归的断言 ——
/// 不必启动宿主、不必开真窗口、也不必人肉点界面。
///
/// <see cref="ITwoFactorHost"/> 继承它，只为再补上「弹提醒 / 开配置窗口 / 详情页开合」
/// 这几个确实必须经由宿主的动作。
/// </summary>
internal interface IPanelHost
{
    /// <summary>账户存储（配置面板唯一的读写通道）。</summary>
    AccountStore Store { get; }

    /// <summary>数据版本号（任何变化都自增；组件与详情页据此判断缓存是否过期）。</summary>
    int DataVersion { get; }

    /// <summary>
    /// 自增数据版本号，使岛上组件与详情页**立刻丢弃各自的缓存**。
    ///
    /// ★ 为什么需要它而不是「让它们自己去读」★
    /// 组件与详情页都是每帧绘制，各自把账户列表缓存起来、只在版本变化时深拷贝一次 ——
    /// 这是稳态 60FPS 下不产生垃圾的关键。所以「数据变了」必须有人**主动宣告**：
    /// 配置窗口保存成功、导入备份、偏好被改动，都属于这类。少了这一步，
    /// 症状是「刚保存完，岛上还显示旧别名」—— 没有任何报错，只会被当成玄学。
    /// </summary>
    void BumpDataVersion();

    /// <summary>弹一条灵动岛提醒。</summary>
    void Notify(string title, string body);

    /// <summary>写入系统剪贴板（输入框的复制 / 剪切）。返回 false = 剪贴板被别的进程占着。</summary>
    bool CopyToClipboard(string text);

    /// <summary>读系统剪贴板文本（输入框的粘贴）。空串表示没有可用文本。</summary>
    string ReadClipboard();

    /// <summary>修改并持久化偏好（「遮码」开关、上次选中的账户）。</summary>
    void UpdatePrefs(Action<PluginPrefs> mutate);

    /// <summary>
    /// 打开「配置教程」：把 <c>配置教程.md</c> 落盘 → 编译成 HTML → 用默认浏览器打开，
    /// 并返回**一句话结论**由面板写进状态行（成功 = 产出路径，失败 = 可读原因）。
    ///
    /// ★ 为什么返回字符串，而不是照搬 NpsPushBridge 的 <c>void OpenTutorial()</c> ★
    /// 那边用 <c>void</c>，是因为它另有一套日志面板能把结果**拉**出来显示。
    /// 本插件的配置面板没有日志区，只有一条状态行 —— 而这条状态行**必须说实话**：
    /// 若签名是 <c>void</c>，面板就只能写死一句「已打开教程」，一旦临时目录不可写、
    /// 或机器上根本没有默认浏览器，用户看到的就是一句**假的成功提示**（还会以为是自己没找到窗口）。
    /// 所以这里让实现把真实结论作为返回值交出来，面板原样显示，不做任何猜测。
    /// 实现方必须自己吞掉所有异常并收敛成可读文案 —— 面板不会处理异常。
    ///
    /// ★ 为什么这条能力属于 <see cref="IPanelHost"/> 而不是 <see cref="ITwoFactorHost"/> ★
    /// 它的签名里没有任何宿主类型，于是配置面板能在验证工程里被直接实例化、这条按钮也能被断言。
    /// </summary>
    string OpenTutorial();

    /// <summary>
    /// 扫码添加（用户 2026-09-29 要求）之**截屏识别**：把整个虚拟桌面抓下来，在里面找二维码并解出内容。
    ///
    /// ★ 由实现方负责「先把自己藏起来」★
    /// 用户点这个按钮时，屏幕上通常已经把平台的二维码显示了（浏览器/客户端），而配置窗口正压在上面。
    /// 不藏自己就必然抓到配置窗口自己。显隐是**窗口层**的事（面板没有 HWND），
    /// 所以这条能力必须由宿主实现方（它持有窗口）来做，面板只负责把结论显示出来。
    /// 整段动作（隐藏 → 抓屏 → 解码 → 恢复窗口）都必须吞掉异常并收敛成一句可读文案。
    /// </summary>
    QrScanOutcome ScanQrFromScreen();

    /// <summary>
    /// 扫码添加之**导入二维码图片**：解码用户指定的图片文件（PNG / JPG / BMP / GIF…）。
    /// 文件由面板通过 <c>FileDialogRequested</c> 取得（面板不引用 WinForms），这里只负责解出来。
    /// </summary>
    QrScanOutcome ScanQrFromImage(string imagePath);

    /// <summary>读取本机保存的 WebDAV（坚果云）同步配置快照（密码字段已由 DPAPI 解密到内存）。</summary>
    WebDavConfig LoadWebDavConfig();

    /// <summary>持久化 WebDAV 同步配置（应用密码与加密口令经 DPAPI 加密后写入宿主设置）。</summary>
    void SaveWebDavConfig(WebDavConfig config);

    /// <summary>本地保存成功后按需在后台静默上传到 WebDAV（未配置或未开启自动上传时直接返回）。</summary>
    void TriggerAutoWebDavUpload();
}
