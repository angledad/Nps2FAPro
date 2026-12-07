namespace Nps2FA;

/// <summary>
/// 「扫码添加」的结果 = **识别到的原文** + **一句给状态行看的话**。
///
/// ★ 为什么把"识别内容"与"提示文案"分开交出来 ★
/// 本插件的配置面板只有一条状态行，而扫码这件事有两条独立的去向：
/// <list type="number">
///   <item><b>内容</b>要交给面板走既有的解析链路（<c>otpauth://</c> 链接 → 自动填好平台/账号/算法/位数/周期；
///         或者一个纯 Base32 密钥 → 填进「密钥」框），这条链路的代码在面板里，不在解码器里；</item>
///   <item><b>文案</b>要如实告诉用户"这次是从屏幕还是从图片识别的、识别到了哪一条"，
///         失败时也要说清为什么（图里没有、图片读不了、屏幕抓不到……）。</item>
/// </list>
/// 只交出其中一个都会逼出"在解码器里拼界面文案"或"在面板里猜解码细节"这类越界代码。
///
/// ★ 与 <see cref="TutorialHtmlExporter.Result"/> 同一条纪律 ★
/// <list type="bullet">
///   <item><c>Ok</c> 必须是**显式构造**出来的：<c>default(QrScanOutcome)</c> 的 <c>Ok</c> 是 <c>false</c>
///         （值类型的默认值不经过构造函数），于是"漏写赋值分支"只会表现为失败，不会伪装成成功；</item>
///   <item><see cref="Message"/> 与 <see cref="Text"/> **永不返回 null**。这不是洁癖：
///         面板的做法是 <c>SetStatus(outcome.Message)</c>，而 <c>default(QrScanOutcome)</c> 的字段是 null ——
///         少了这一层，任何一处漏赋值都会在下游变成一个空引用异常（实测踩到过：
///         断言里读 <c>default(QrScanOutcome).Message.Length</c> 直接 NRE）。</item>
/// </list>
/// </summary>
internal readonly struct QrScanOutcome
{
    private readonly string? _text;
    private readonly string? _message;

    /// <summary>是否识别成功（成功时 <see cref="Text"/> 才有意义）。</summary>
    public bool Ok { get; }

    /// <summary>识别到的原文（二维码里真正写的东西）。失败或未赋值时为空串，**不会是 null**。</summary>
    public string Text => _text ?? "";

    /// <summary>
    /// 一句话结论，直接进状态行。**永不为 null、也永不为空**：
    /// 未赋值（<c>default</c>）时按"失败"给一句兜底文案 —— 面板把它写进状态行时不会显示成空白，
    /// 让人以为"点了没反应"。
    /// </summary>
    public string Message =>
        !string.IsNullOrEmpty(_message) ? _message!
        : Ok ? "已识别到二维码"
        : "扫码失败（没有给出原因）";

    private QrScanOutcome(bool ok, string? text, string? message)
    {
        Ok = ok;
        _text = text;
        _message = message;
    }

    public static QrScanOutcome Success(string text, string message)
        => new(true, text ?? "", message);

    public static QrScanOutcome Fail(string message)
        => new(false, "", message);

    public override string ToString() => Message;
}
