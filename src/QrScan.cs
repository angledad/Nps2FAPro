namespace Nps2FA;

/// <summary>
/// 「扫码添加」的两条入口 —— 把"图片来源"与"识别结论"拼成 <see cref="QrScanOutcome"/>。
///
/// ── 两条入口 ────────────────────────────────────────────────────────────
/// <list type="number">
///   <item><see cref="FromScreen"/>：抓整屏 → 找二维码。调用方**必须先把配置窗口藏起来**
///         （否则抓到的图里盖着自己的窗口），这件事属于窗口层，见 <c>ConfigWindow</c>；</item>
///   <item><see cref="FromImageFile"/>：用户挑一张图片文件 → 找二维码。
///         适合"平台给了二维码图片、或者别人发来一张截图"的情形。</item>
/// </list>
/// 两条路最后都收敛到同一个 <see cref="QrDecode.Decode"/>，所以"能不能扫出来"这件事只有一处实现。
///
/// ★ 为什么把"拼文案"放在这里、而不是在窗口或面板里 ★
/// 失败的文案要分得清"抓不到屏幕 / 图片读不了 / 图里没有码 / 码读坏了"——
/// 这四种对用户的下一步动作完全不同（换台机器、换张图、把码放大、把截图重拍）。
/// 判定这些的前提是解码器给出的原因，只有这一层同时掌握"哪条入口"和"失败到哪一步"。
/// </summary>
internal static class QrScan
{
    /// <summary>从整屏截图识别（调用方负责先藏好自己的窗口）。</summary>
    public static QrScanOutcome FromScreen()
    {
        QrImage? image = ScreenGrab.CaptureVirtualScreen(out string grabError);
        if (image is null) return QrScanOutcome.Fail($"截屏失败：{grabError}");

        string? text = QrDecode.Decode(image, out string why);
        if (text is null)
        {
            return QrScanOutcome.Fail(
                $"屏幕里没找到能识别的二维码（把二维码显示在屏幕上、别被别的窗口挡住）：{why}");
        }

        return QrScanOutcome.Success(text, $"已从屏幕识别到二维码：{Summarize(text)}");
    }

    /// <summary>从用户选的图片文件识别。</summary>
    public static QrScanOutcome FromImageFile(string imagePath)
    {
        QrImage? image = QrImage.FromFile(imagePath, out string readError);
        if (image is null) return QrScanOutcome.Fail($"读不了这张图片：{readError}");

        string? text = QrDecode.Decode(image, out string why);
        if (text is null)
        {
            return QrScanOutcome.Fail(
                $"这张图片里没找到能识别的二维码（换一张更清楚、更完整的图试试）：{why}");
        }

        return QrScanOutcome.Success(text, $"已从图片识别到二维码：{Summarize(text)}");
    }

    /// <summary>
    /// 把识别到的原文压成**一句可以安全显示**的话。
    ///
    /// ★ 为什么不能直接把原文塞进状态行 ★
    /// 状态行会被用户截图、会被别人看到屏幕。二维码里装的往往就是**密钥本身**
    /// （或一条带着 <c>secret=</c> 的 otpauth 链接）—— 原样显示等于把保险库的墙拆了，
    /// 而这正好是本插件一直在防的事（密钥库加密、密钥框默认遮码，都是同一个理由）。
    /// 所以：是 otpauth 链接就说清"平台 / 账号"（那才是用户用来核对的信息），
    /// 是裸密钥就只露首尾各 4 位。
    /// </summary>
    internal static string Summarize(string text)
    {
        if (string.IsNullOrEmpty(text)) return "（空内容）";

        if (OtpAuthUri.LooksLikeOtpAuth(text))
        {
            var parsed = OtpAuthUri.Parse(text);
            return parsed.Ok ? parsed.Describe() : "一条 otpauth 链接（但它的内容有问题）";
        }

        return text.Length <= 12
            ? $"{text.Length} 个字符的内容"
            : $"以 {text[..4]}…{text[^4..]} 开头结尾的 {text.Length} 个字符";
    }
}
