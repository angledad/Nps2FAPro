using System.Diagnostics;
using System.IO;
using System.Text;

namespace Nps2FA;

/// <summary>
/// 配置教程的**导出与打开**：把教程内容写成 Markdown 文件 → 编译为 HTML → 用浏览器打开。
///
/// ★ 来源 ★
/// 本文件与 <see cref="TutorialDoc"/> / <see cref="MarkdownDoc"/> / <see cref="MarkdownHtml"/>
/// 一同来自本机 NpsPushBridge 插件，按「与那边保持同一实现方式」的要求原样沿用，
/// 只改了命名空间、临时目录名与生成器标识。流程逻辑未动。
///
/// ★ 教程正文从哪来（2026-09-27 改）★
/// 正常情形下取自**编进 dll 的内置资源**（<see cref="TutorialDoc.EmbeddedText"/>），
/// 也就是说这一步只依赖「那个 dll 本身」—— 用户不需要把任何文件放到任何目录下。
/// 顺带一个好处：导出会把正文**写一份 Markdown 到导出目录**，于是「想要一个能直接阅读的
/// .md 文件」这件事仍然办得到，只是从「用户自己准备」变成了「点一下就有了」。
///
/// ★ 为什么走「先落盘、再编译、后打开」而不是在插件窗口里画 ★
/// 插件窗口只能拿到 <c>SetDraw / SetMouse / SetKey</c> 三路事件，既没有打开链接的通道，
/// 也没有滚动、选中、缩放的通道 —— 教程里那些**链接点不动**、长文要自己实现翻页、
/// 代码块没法复制。浏览器天然具备全部能力，因此把教程**交回浏览器**是更合适的分工：
/// 插件只负责「定位文档 → 落盘 → 编译 → 唤起默认浏览器」，其余交给浏览器。
///
/// ★ 为什么要落盘成文件、而不是直接塞一段 HTML 字符串 ★
/// <c>file://</c> 页面之间无法共享内存，浏览器需要**一个真实存在的文件路径**才能加载；
/// 同时「Markdown 源」与「HTML 产物」都留在磁盘上，出问题时可以直接打开两份对照，
/// 比在窗口里看渲染结果更可诊断（这也正是「编译」这一步可被核对的前提）。
///
/// ★ 写入位置的选择 ★
/// 落在 <c>%TEMP%\Nps2FA\</c> 下的固定子目录：
///   · 不污染用户的文档 / 桌面等个人目录；
///   · 每次导出**覆盖写**，同一路径可反复打开，不累积垃圾文件；
///   · 临时目录不随插件升级被清理，用户当天内可反复回看。
/// 同时把源 Markdown 也写一份到同目录，方便直接编辑后重新导出。
///
/// ★ 为什么自己实现「打开本地文件」而不是复用插件里已有的打开实现 ★
/// 本插件唯一另一处 <c>Process.Start</c> 是配置面板的「打开密钥库文件夹」（见
/// <c>ConfigPanel.OpenDataFolder</c>），它打开的是**目录**、且不涉及任何来源限制；
/// 而这里打开的是 HTML 文件，需要一个能报错、能收敛成文案的返回值 ——
/// 所以单独走这里的 <see cref="Process.Start"/> + <c>UseShellExecute</c>，
/// 由系统按扩展名关联唤起默认浏览器。路径经 <see cref="Path.GetFullPath(string)"/> 规范化，
/// 不使用 <c>cmd /c start</c> 之类的 shell 拼接（避免路径含空格 / 特殊字符时的引号问题）。
/// </summary>
internal static class TutorialHtmlExporter
{
    /// <summary>导出目录名（在 <c>%TEMP%</c> 下）。与 <see cref="PluginPaths.FolderName"/> 同值，避免两个插件互相覆盖。</summary>
    public const string FolderName = PluginPaths.FolderName;

    /// <summary>落盘的 Markdown 文件名 —— 与源文档同名，便于对照。</summary>
    public const string MarkdownFileName = TutorialDoc.FileName;

    /// <summary>编译产物文件名。</summary>
    public const string HtmlFileName = "配置教程.html";

    /// <summary>
    /// 一次导出的完整结果。三个路径都保留下来，便于日志说明与故障排查。
    /// </summary>
    /// <param name="MarkdownPath">写出的 Markdown 文件路径（失败时为空）。</param>
    /// <param name="HtmlPath">编译出的 HTML 文件路径（失败时为空）。</param>
    /// <param name="Opened">浏览器是否成功唤起。</param>
    /// <param name="Error">失败原因（成功时为空串）。</param>
    public readonly record struct Result(
        string MarkdownPath,
        string HtmlPath,
        bool Opened,
        string Error)
    {
        /// <summary>
        /// 整条链路是否走通（两份文件都已写出，且浏览器已唤起）。
        ///
        /// ★ 判定规则是「<see cref="Error"/> 必须**恰好是空串**」★ —— 不能用
        /// <c>string.IsNullOrEmpty</c>，因为值类型的 <c>default(Result)</c> 里
        /// <see cref="Error"/> 是 <c>null</c>：字段初值不经过构造函数。
        /// 若把 <c>null</c> 也算作「无错误」，那么一个**从未被赋值的默认结果对象**
        /// 就会自称成功 —— 调用方一旦漏写赋值分支（例如某个 <c>if</c> 不返回任何东西而
        /// 直接落到末尾），日志里就会出现「导出成功」而磁盘上什么都没有。
        /// 因此这里规定：<c>null</c> = 未被构造过 = 失败；空串 = 成功。
        /// 同时它也让「成功」只能由构造函数显式给出，语义单向可达。
        /// </summary>
        public bool Ok => Error is not null && Error.Length == 0;

        /// <summary>
        /// 一句话结论，直接写进日志。
        /// 对未被构造过的 <c>default</c> 也要给出可读文本，不能返回 <c>null</c> ——
        /// 调用方普遍写 <c>_log.Add(result.Describe())</c>，塞进 null 会在下游炸。
        /// </summary>
        public string Describe()
        {
            if (Error is null) return "导出教程失败：结果未被赋值（内部错误）";
            if (Error.Length > 0) return Error;
            return $"教程已导出并在浏览器打开：{HtmlPath}";
        }
    }

    /// <summary>导出目录（<c>%TEMP%\Nps2FA</c>）。取不到临时目录时返回空串。</summary>
    public static string OutputDirectory()
    {
        try
        {
            string temp = Path.GetTempPath();
            if (string.IsNullOrWhiteSpace(temp)) return "";
            return Path.Combine(temp, FolderName);
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// 删除导出目录（<c>%TEMP%\Nps2FA</c>）里的全部产物 —— 只在插件**真正卸载**时调用。
    ///
    /// ★ 删的边界 ★ 只删本插件的固定子目录（教程的 .md 副本与 .html）。
    /// 密钥库、密钥、配置备份都在 <see cref="PluginPaths"/> 指向的别处，**一个都不碰**：
    /// 那是用户资产，卸载重装后应该还能接着用。导出的教程只是可再生的临时产物，
    /// 但留在磁盘上属于「宿主看不见、用户也找不到」的垃圾 —— 所以卸载时清掉。
    /// </summary>
    public static bool DeleteOutputDirectory(out string error)
    {
        error = "";

        string dir = OutputDirectory();
        if (string.IsNullOrEmpty(dir)) { error = "取不到临时目录，跳过清理"; return false; }

        try
        {
            if (!Directory.Exists(dir)) return true;   // 本来就没有：目标状态已达成
            Directory.Delete(dir, recursive: true);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>编译产物的完整路径（导出目录不可用时为空串）。</summary>
    public static string OutputHtmlPath()
    {
        string dir = OutputDirectory();
        return dir.Length == 0 ? "" : Path.Combine(dir, HtmlFileName);
    }

    /// <summary>
    /// 执行完整链路：读取源 Markdown → 落盘 → 编译 HTML → 打开浏览器。
    ///
    /// 全程**不抛异常** —— 任何一步失败都收敛为带可读原因的 <see cref="Result.Error"/>，
    /// 由调用方（插件面板）写进日志并提示用户。这样即使临时目录不可写、
    /// 默认浏览器缺失，插件也不会崩，只是「打不开教程」。
    /// </summary>
    /// <param name="doc">已定位的教程文档；其内容与 HTML 产物由本方法写盘。</param>
    /// <param name="openBrowser">是否在写出 HTML 后唤起浏览器（测试传 <c>false</c> 以免弹窗）。</param>
    public static Result Export(TutorialDoc doc, bool openBrowser = true)
    {
        if (doc is null) return Fail("教程文档对象为空");

        // ① 先确认能拿到内容 —— 找不到文档就没必要创建目录、更不该打开空白页
        //    （正常情况下内容来自编进 dll 的内置资源，根本走不到这里；这是资源缺席时的兜底）
        if (!doc.Found)
        {
            return Fail($"拿不到 {TutorialDoc.FileName} 的内容（内置资源缺席，磁盘上也没找到），无法导出教程");
        }

        return ExportCore(doc.Text, out _, openBrowser);
    }

    /// <summary>
    /// 直接以一段 Markdown 文本执行同样的链路（内容注入形态）。
    ///
    /// 存在的理由有两点，都是**测试与可诊断性**：
    ///   · 让导出的「落盘 → 编译 → 打开」三步可以脱离 <see cref="TutorialDoc"/> 的
    ///     文件自动定位单独验证 —— 否则测试必须恰好站在能上溯到 <c>配置教程.md</c> 的目录里，
    ///     测试结果会随构建输出路径漂移；
    ///   · 便于将来把「用户自定义教程」之类的内容也接到同一条链路上，无需另写一份导出逻辑。
    /// </summary>
    /// <param name="markdown">Markdown 源文本。</param>
    /// <param name="openBrowser">
    /// 是否在写出 HTML 后唤起浏览器。测试传 <c>false</c>，避免每次跑用例都弹窗口。
    /// </param>
    public static Result Export(string markdown, bool openBrowser = true)
    {
        if (markdown is null) return Fail("教程内容为空（传入的 Markdown 为 null）");

        return ExportCore(markdown, out _, openBrowser);
    }

    /// <summary>落盘后的 Markdown 路径（导出目录不可用时为空串）。</summary>
    public static string OutputMarkdownPath()
    {
        string dir = OutputDirectory();
        return dir.Length == 0 ? "" : Path.Combine(dir, MarkdownFileName);
    }

    /// <summary>
    /// 落盘 + 编译 + 打开的共用实现。<see cref="Export(TutorialDoc)"/> 与
    /// <see cref="Export(string, bool)"/> 都收敛到这里，保证两条入口的行为完全一致。
    /// </summary>
    /// <param name="markdown">Markdown 源文本（调用方保证非 null）。</param>
    /// <param name="markdownPath">回传落盘的 Markdown 路径，供调用方对照。</param>
    /// <param name="openBrowser">是否唤起浏览器。</param>
    private static Result ExportCore(string markdown, out string markdownPath, bool openBrowser = true)
    {
        markdownPath = "";

        if (markdown.Length == 0) return Fail($"{MarkdownFileName} 内容为空，无法导出教程");

        string dir = OutputDirectory();
        if (dir.Length == 0) return Fail("无法获取系统临时目录，导出中止");

        markdownPath = Path.Combine(dir, MarkdownFileName);
        string htmlPath = Path.Combine(dir, HtmlFileName);

        // ② 确保目录存在（首次运行 / 被清理工具删掉后都能自愈）
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception ex)
        {
            return Fail($"创建导出目录失败：{ex.Message}");
        }

        // ③ 原始 Markdown 落盘（UTF-8 无 BOM：保证内容与源文档逐字一致，不与 BOM 混在一起）
        try
        {
            File.WriteAllText(markdownPath, markdown, Utf8NoBom);
        }
        catch (Exception ex)
        {
            return Fail($"写入 Markdown 失败：{ex.Message}");
        }

        // ④ 编译为独立 HTML 文档（转义、样式、charset 全在 MarkdownHtml 里）
        string html;
        try
        {
            html = MarkdownHtml.RenderDocument(markdown);
        }
        catch (Exception ex)
        {
            return Fail($"编译 HTML 失败：{ex.Message}");
        }

        if (html.Length == 0) return Fail("编译结果为空，导出中止");

        try
        {
            File.WriteAllText(htmlPath, html, Utf8NoBom);
        }
        catch (Exception ex)
        {
            return Fail($"写入 HTML 失败：{ex.Message}");
        }

        // ⑤ 交给默认浏览器。这一步失败**不算导出失败** —— 两份文件已经在磁盘上了，
        //    用户仍可手动打开；因此把「已写出但没打开」如实报告出来。
        //    测试传入 openBrowser=false，此时按「未打开但已写出」返回：
        //    Ok 为 false（没打开就不算走通），但两个路径都有效，便于断言产物。
        if (!openBrowser)
        {
            return new Result(markdownPath, htmlPath, false,
                $"已写出但未打开（调用方要求跳过打开）：{htmlPath}");
        }

        string openError = OpenLocalFile(htmlPath);
        if (openError.Length > 0)
        {
            return new Result(markdownPath, htmlPath, false,
                $"{openError}（教程已导出到 {htmlPath}，可手动打开）");
        }

        return new Result(markdownPath, htmlPath, true, "");
    }

    /// <summary>
    /// 用系统默认程序打开本地文件。成功返回空串，失败返回可读原因。
    ///
    /// ⚠️ 不复用配置面板里「打开密钥库文件夹」那处的写法：它打开的是**目录**，
    /// 由资源管理器接管，不需要区分「文件不存在」这类失败；这里打开的是 HTML 文件，
    /// 必须把失败收敛成可读原因返回给调用方，所以单独实现。
    /// </summary>
    private static string OpenLocalFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "文件路径为空";

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex)
        {
            return $"文件路径无效：{ex.Message}";
        }

        try
        {
            if (!File.Exists(full)) return $"文件不存在：{full}";

            // Verb 显式写成 "open"：与 UseShellExecute=true 配合即「按关联打开」。
            // 不拼接 shell 命令行，路径里的空格 / 中文 / & 都不会出问题。
            Process.Start(new ProcessStartInfo
            {
                FileName = full,
                Verb = "open",
                UseShellExecute = true,
            });
            return "";
        }
        catch (Exception ex)
        {
            // 无默认浏览器 / 被组策略拦截等：收敛成文案，不向调用方抛。
            return $"打开浏览器失败：{ex.Message}";
        }
    }

    private static Result Fail(string reason) => new("", "", false, reason);

    /// <summary>UTF-8 **无 BOM** —— 带 BOM 时浏览器虽能处理，但比较文件内容会被多余字节干扰。</summary>
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
}
