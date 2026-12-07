using System.IO;
using System.Text;

namespace Nps2FA;

/// <summary>
/// 「配置教程.md」的来源、读取与 **Markdown → 转义 HTML → 块** 的转换。
///
/// ★ 来源 ★
/// 本文件与 <see cref="MarkdownDoc"/> / <see cref="MarkdownHtml"/> / <see cref="TutorialHtmlExporter"/>
/// 一同来自本机 NpsPushBridge 插件（同一作者、同一宿主），按「**与那边保持同一实现方式**」
/// 的要求原样沿用，只改了命名空间与插件专有名称（<c>NpsPushBridge</c> → <c>Nps2FA</c>）。
/// 因此注释里出现的路径示例都按 2FA 插件的布局重新写过，行为逻辑未动。
///
/// ★★ 内容来源：**内置资源优先，磁盘文件回退**（用户 2026-09-27 要求）★★
/// 「能不能直接把 配置教程.md 写进 dll 变成单文件，这样也不需要用户手动把 md 放进指定目录」——
/// 于是 <c>配置教程.md</c> 通过 <c>&lt;EmbeddedResource LogicalName="Nps2FA.Docs.Tutorial.md"&gt;</c>
/// 编进了 dll，<see cref="EmbeddedText"/> 负责取出来。好处有三条：
///   · **零外部依赖**：宿主影子拷贝只带 <c>dll/json/pdb/config/xml/txt</c>（不含 <c>.md</c>），
///     磁盘上那份本来就未必看得见；用户也可能只换 dll、漏拷 md、或把 md 改坏/删掉。
///     内置之后这些情形全都不再是问题。
///   · **必定与版本配套**：磁盘上留着的旧 md **顶不掉**新教程（优先级在下面），
///     不会出现「装了新版插件、看的却是上一版的说明」。
///   · **点击即可落盘**：导出时会把正文写一份到 <c>%TEMP%\Nps2FA\配置教程.md</c>，
///     所以「想要一个能读的文件」这件事仍然办得到（见 <see cref="TutorialHtmlExporter"/>）。
///
/// ⚠️ **两处必要的偏离**（都是照搬之后实测才暴露的，2026-09-27）：
/// <list type="number">
///   <item>
///     <b>定位</b>：<see cref="Locate"/> 现在**先**看 <see cref="PluginPaths.InstallFolders"/>
///     （插件常驻位置），**再**做上游那套「从程序集目录逐级向上」。上游只向上走，在宿主里够不到
///     <c>&lt;exe&gt;\plugins\Nps2FA\配置教程.md</c>（exe 目录的下一层），也没法靠影子拷贝救场
///     —— 结果是点「配置教程」只会得到一句「未找到」。
///   </item>
///   <item>
///     <b>来源</b>：如上所述改成「内置优先」。这条把上面那个问题**从根上消灭**了 ——
///     定位那一段现在只是**回退路径**（资源缺席、或有人用别的方式构建时才会走到）。
///   </item>
/// </list>
///
/// ★ 为什么要按多个候选路径找（回退路径）★
/// 插件可能以两种形态分发（见 README）：
///   · **单文件型**：只有 <c>Nps2FA.dll</c> 丢在 <c>plugins\</c> 根目录；
///   · **目录型**：<c>plugins\Nps2FA\</c> 里含 dll + plugin.json + 若干 .md。
/// 两种形态下「程序集同目录」的含义不同，而且宿主还会把 dll **影子拷贝**到
/// <c>%TEMP%\NotchPeninsula\plugins\{guid}\</c> 再加载（<c>AppContext.BaseDirectory</c> 是宿主 exe 目录、
/// <c>Assembly.Location</c> 是那个临时目录，两个都不是插件装在哪的答案）。
/// 所以先按「插件常驻位置」直接找，再按「从程序集所在目录逐级向上」兜底，且不依赖任何硬编码绝对路径。
///
/// ★ 为什么缓存 + 失效判定 ★
/// 教程文档是**只读**的，内容在进程生命周期内几乎不变，所以缓存解析结果（避免每次开窗
/// 都重新解析 + 重新折行 300 行）。但用户完全可能在插件运行期间编辑磁盘上那个 md ——
/// 于是缓存以「路径 + 写入时间 + 文件大小」为键，变了就重读。
/// **内置资源那条路不走指纹**：它的内容在进程内不可能变，按指纹复查纯属白干
/// （而 <see cref="Path"/> 为空串时指纹也是空串，会让「命中就返回」永远落空 —— 见 <see cref="EnsureLoaded"/>）。
///
/// ★ 中间产物：HTML ★
/// <see cref="Html"/> 保存的是「原始 Markdown **转义后**的完整 HTML 文档」——
/// 渲染链路是 <c>Markdown → Html → Blocks → Lines</c>，
/// <see cref="Blocks"/> 是从这份 HTML 解析回来的，而不是直接解析 Markdown。
/// 因此本类同时持有「源 Markdown」（<see cref="Text"/>）与「中间产物 HTML」（<see cref="Html"/>），
/// 两者都能被导出以便排查。
/// </summary>
internal sealed class TutorialDoc
{
    /// <summary>文档文件名（唯一真源，改这里即可）。</summary>
    public const string FileName = "配置教程.md";

    /// <summary>
    /// 内置教程的资源名 —— 必须与 csproj 里 <c>&lt;EmbeddedResource LogicalName="…"&gt;</c> 逐字一致。
    /// 刻意用 ASCII：资源名要经过程序集清单，非 ASCII 名字在工具链各处容易出编码问题，
    /// 而这个名字只有本类自己读。
    /// </summary>
    public const string EmbeddedResourceName = "Nps2FA.Docs.Tutorial.md";

    /// <summary>
    /// 向上最多探测几级目录（覆盖 plugins\ 根、plugins\Nps2FA\、bin\ 输出目录等）。
    ///
    /// ⚠️ 这个值**必须留够余量**：它是「查不到就放弃」的硬上限，而真实安装布局的深度
    /// 不由我们控制（宿主版本、是否套一层版本目录、是否在 <c>bin\Release\tfm\</c> 下运行）。
    /// 曾设成 5，结果在 <c>&lt;项目&gt;\tests\SelfTest\bin\Release\net10.0-windows…\</c> 这种
    /// 多套了一层 <c>tests\</c> 的路径下，目标文档正好落在第 5 级（0 基）——
    /// 差一级没查到，表现成「文档不存在」，而不是「路径太深」。
    /// 排查这类问题很费时间（现象与「文件真的不在」完全一样），因此按「宽松探测」处理：
    /// 多查几级几乎没有代价（每级只做 3 次 <c>File.Exists</c>），
    /// 却能避免「文档就在手边却说找不到」。
    /// </summary>
    private const int MaxAscend = 12;

    /// <summary>文件读取的上限（防止误指到一个几百 MB 的文件把界面卡死）。</summary>
    private const int MaxBytes = 2 * 1024 * 1024;

    private readonly object _gate = new();

    /// <summary>是否优先使用编进 dll 的内置教程（默认是；验证工程用它单独验「文件回退」那条路）。</summary>
    private readonly bool _preferEmbedded;

    private TutorialSource _source = TutorialSource.None;
    private string _path = "";
    private string _fingerprint = "";
    private string _buffer = "";
    private string _html = "";
    private List<MarkdownDoc.Block> _blocks = new();
    private bool _loaded;

    /// <summary>
    /// 内容来源。
    ///
    /// ★ 为什么要把它显式记下来 ★
    /// 内置资源那条路上**没有文件路径**（<see cref="Path"/> 会是空串），
    /// 于是「有没有教程」这个问题再也无法从路径推出来；界面与验证工程都需要一句
    /// 能说清「这份是哪来的」的话（见 <see cref="DescribeSource"/>）。
    /// </summary>
    public enum TutorialSource
    {
        /// <summary>既没有内置资源、磁盘上也找不到。</summary>
        None,

        /// <summary>取自编进 dll 的内置资源（**正常情形** —— 插件的行为）。</summary>
        Embedded,

        /// <summary>取自磁盘上的 <see cref="FileName"/>（内置资源缺席时的回退）。</summary>
        File,
    }

    /// <summary>
    /// 构造一个教程文档。★ 正常路径就是这一个 —— 优先用编进 dll 的内置教程 ★
    /// （插件在宿主里跑的就是这条）。
    ///
    /// ⚠️ 刻意写成**独立的无参构造**，而不是给下面那个加默认参数：
    /// 反射建实例（验证工程要拿**分发包 dll** 里的这个类型做实例化）找的是**真正的无参构造**，
    /// 而「有默认参数的构造」在元数据里仍是一个 1 参构造，<c>Activator.CreateInstance(type)</c>
    /// 会直接抛 <c>MissingMethodException</c>。
    ///
    /// ⚠️ 也刻意写成 <c>public</c>（不是 <c>internal</c>）：<c>Activator.CreateInstance(Type)</c>
    /// 默认只认**公开**构造函数。上游那个版本没有显式构造函数，隐式默认构造在元数据里是 public，
    /// 所以反射能建；一旦手写成 <c>internal</c>，验证工程在「加载分发包 dll」那一步就会红
    /// （实测踩到：<c>No parameterless constructor defined for type 'Nps2FA.TutorialDoc'</c>）。
    /// 类本身是 <c>internal</c>，所以这里的 <c>public</c> 对外部使用者并不构成额外暴露。
    /// </summary>
    public TutorialDoc() : this(preferEmbedded: true)
    {
    }

    /// <summary>
    /// 指定是否优先使用内置教程的构造。
    /// </summary>
    /// <param name="preferEmbedded">
    /// 传 <c>false</c> 用来单独验证**文件回退**那条路：它是一种真实存在的运行形态
    /// —— 资源缺席（有人用别的方式构建、或把资源剥掉）、以及资源读不出来时的兜底。
    /// 用构造参数切换而不是「把资源删掉」，是为了让两条路能在同一个程序集里各自跑通。
    /// </param>
    public TutorialDoc(bool preferEmbedded)
    {
        _preferEmbedded = preferEmbedded;
    }

    /// <summary>
    /// 已解析的块（首次访问时自动定位、转义成 HTML、再从 HTML 解析出块；失败时为空列表）。
    ///
    /// ⚠️ 这是「**经 HTML 中转**」的结果 —— 内容等价于 <see cref="MarkdownDoc.ParseMarkdownViaHtml"/>。
    /// </summary>
    public List<MarkdownDoc.Block> Blocks
    {
        get { EnsureLoaded(); return _blocks; }
    }

    /// <summary>
    /// **中间产物**：原始 Markdown 转义后的完整 HTML 文档文本。
    ///
    /// 这是渲染链路里「HTML 文件」这一步的实际内容 ——
    /// 带 <c>&lt;!DOCTYPE html&gt;</c> / UTF-8 charset / 嵌入式样式，
    /// 可直接存盘为 <c>.html</c> 用浏览器打开。
    /// </summary>
    public string Html
    {
        get { EnsureLoaded(); return _html; }
    }

    /// <summary>
    /// 实际使用的**文件**路径（取自内置资源时为空串；两者都没有时也是空串）。
    /// 用于界面提示与诊断 —— 「这份是从哪儿来的」请看 <see cref="Source"/> / <see cref="DescribeSource"/>，
    /// 内置资源那条路上本来就没有文件路径可言。
    /// </summary>
    public string Path
    {
        get { EnsureLoaded(); return _path; }
    }

    /// <summary>内容来源（内置资源 / 磁盘文件 / 都没有）。</summary>
    public TutorialSource Source
    {
        get { EnsureLoaded(); return _source; }
    }

    /// <summary>
    /// 一句话说明「这份教程是从哪来的」，直接写进状态行或日志。
    /// 对「都没有」的情形也给出可读文本，不返回空串。
    /// </summary>
    public string DescribeSource()
    {
        EnsureLoaded();
        return _source switch
        {
            TutorialSource.Embedded => $"内置资源（编进 dll，与这版插件同源）：{EmbeddedResourceName}",
            TutorialSource.File => $"磁盘文件：{_path}",
            _ => $"既没有内置资源，也没找到 {FileName}",
        };
    }

    /// <summary>是否真的拿到了教程内容（内置资源或磁盘文件任一命中即为真）。</summary>
    public bool Found
    {
        get { EnsureLoaded(); return _buffer.Length > 0; }
    }

    /// <summary>原始文本（Markdown 源；供「复制教程全文」之类的功能用）。</summary>
    public string Text
    {
        get { EnsureLoaded(); return _buffer; }
    }

    /// <summary>丢弃缓存，下次访问重新定位与读取（用户编辑过文档后调用）。</summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            _loaded = false;
            _fingerprint = "";
        }
    }

    private void EnsureLoaded()
    {
        // ★ 内置资源是**不可变**的：进程内读一次就够了，不必（也不能）按指纹去复查 ★
        // 少了这一句会很难察觉地变慢：内置那条路上 _path 是空串 → FingerprintOf("") 也是空串
        // → 下面两个「指纹命中就返回」的判断全都落空 → **每次访问都重新解析一遍 Markdown**。
        if (_loaded && _source == TutorialSource.Embedded) return;

        // 先在锁外做一次便宜的判断，避免每帧绘制都进锁
        if (_loaded && _fingerprint.Length > 0)
        {
            var fp = FingerprintOf(_path);
            if (fp.Length > 0 && fp == _fingerprint) return;
        }

        lock (_gate)
        {
            if (_loaded && _source == TutorialSource.Embedded) return;
            if (_loaded && _fingerprint.Length > 0)
            {
                var fp = FingerprintOf(_path);
                if (fp.Length > 0 && fp == _fingerprint) return;
            }
            LoadCore();
        }
    }

    private void LoadCore()
    {
        _loaded = true;

        // ────────────────────────────────────────────────────────────────
        // ⓪ 内置资源优先：教程的可用性从此不依赖任何外部文件（用户 2026-09-27 的要求）
        // ────────────────────────────────────────────────────────────────
        if (_preferEmbedded)
        {
            string embedded = EmbeddedText();
            if (embedded.Length > 0)
            {
                _source = TutorialSource.Embedded;
                _path = "";            // 内置资源没有文件路径
                _fingerprint = "";     // 也不需要指纹（内容不会变）
                Adopt(embedded);
                return;
            }
        }

        // ────────────────────────────────────────────────────────────────
        // ① 磁盘上的文件（内置资源缺席时的回退）
        // ────────────────────────────────────────────────────────────────
        string path = Locate();
        if (path.Length == 0)
        {
            Reset();
            return;
        }

        string text;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxBytes)
            {
                _source = TutorialSource.File;
                _path = path;
                _fingerprint = "";
                _buffer = "";
                _html = "";
                _blocks = new List<MarkdownDoc.Block>();
                return;
            }
            text = File.ReadAllText(path);
        }
        catch
        {
            _source = TutorialSource.File;
            _path = path;
            _fingerprint = "";
            _buffer = "";
            _html = "";
            _blocks = new List<MarkdownDoc.Block>();
            return;
        }

        _source = TutorialSource.File;
        _path = path;
        _fingerprint = FingerprintOf(path);
        Adopt(text);
    }

    /// <summary>把一段 Markdown 采纳为当前内容（转义 → HTML → 再从 HTML 解析出块）。</summary>
    private void Adopt(string markdown)
    {
        _buffer = markdown;

        // ★ 渲染链路的第一段：原始 Markdown →（转义）→ HTML 文档 ★
        // 之后一切都基于这份 HTML：解析成块、折行、绘制。
        try
        {
            _html = MarkdownDoc.ToHtml(markdown);
            _blocks = MarkdownDoc.ParseHtml(_html);
        }
        catch
        {
            // 解析器本身已做到「任何输入都不抛」，这里只是最后一道防线
            _html = "";
            _blocks = new List<MarkdownDoc.Block>();
        }
    }

    /// <summary>清空一切（内容无处可得时用）。</summary>
    private void Reset()
    {
        _source = TutorialSource.None;
        _path = "";
        _fingerprint = "";
        _buffer = "";
        _html = "";
        _blocks = new List<MarkdownDoc.Block>();
    }

    private static readonly Lazy<string> LazyEmbedded = new(LoadEmbedded, isThreadSafe: true);

    /// <summary>
    /// 编进 dll 的教程正文（资源缺席或读不出来时为空串，调用方据此回退到磁盘文件）。
    ///
    /// ★ 为什么按**固定的资源名精确取**，而不是遍历 <c>GetManifestResourceNames</c> 模糊匹配 ★
    /// 名字在 csproj 里由 <c>LogicalName</c> 钉死，是唯一真源；模糊匹配一旦有人多编进几个资源，
    /// 得到的就是「猜出来的」那一份 —— 而这种错不会报错，只会显示成别的文档。
    /// </summary>
    public static string EmbeddedText()
    {
        try { return LazyEmbedded.Value; }
        catch { return ""; }
    }

    private static string LoadEmbedded()
    {
        try
        {
            using Stream? stream = typeof(TutorialDoc).Assembly
                .GetManifestResourceStream(EmbeddedResourceName);
            if (stream is null) return "";

            // 资源里存的是那个文件的**原始字节**（本仓库是 UTF-8 无 BOM）。
            // 打开 BOM 探测是为了「将来有人给 md 加了 BOM」也不会读出个乱码开头的文档。
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// 定位 <see cref="FileName"/>。两级策略，顺序不能颠倒：
    ///
    /// <list type="number">
    ///   <item>
    ///     **⓪ 插件常驻位置**（<see cref="PluginPaths.InstallFolders"/>）——
    ///     <c>plugins\Nps2FA\配置教程.md</c>、<c>plugins\配置教程.md</c>、数据目录。
    ///     这是**真实宿主里唯一能找到它的地方**：宿主把插件装在 exe 目录的下一层
    ///     （<c>&lt;exe&gt;\plugins\Nps2FA\</c>），而下面的 ① 只会**向上**走 —— 到不了。
    ///     （影子拷贝也不带 <c>.md</c>，见 <see cref="PluginPaths.InstallFolders"/> 的说明。）
    ///   </item>
    ///   <item>
    ///     **① 从程序集目录逐级向上**（<see cref="LocateFrom"/>）—— 覆盖**开发布局**：
    ///     测试/调试时程序集在 <c>&lt;工程&gt;\tests\SelfTest\bin\Release\tfm\</c>，
    ///     而 <c>配置教程.md</c> 在工程根，向上几级就能碰到。这一段与上游 NpsPushBridge 完全一致。
    ///   </item>
    /// </list>
    ///
    /// ★ 为什么 ⓪ 必须排在 ① 前面 ★
    /// 两者都能命中时，**应该用随插件一起分发的那一份**（它与装着的这版 dll 配套），
    /// 而不是目录树上碰巧躺着的另一个同名文件。
    ///
    /// ★ 为什么拆出 <see cref="LocateFrom"/> ★
    /// 它是「向上走」这段逻辑的**纯函数形态**（起点当参数），验证工程才能钉住一句话：
    /// 「即便 <c>&lt;start&gt;\plugins\Nps2FA\配置教程.md</c> 就摆在那儿，从 <paramref name="startDir"/>
    /// 向上走也找不到它」—— 也就是本轮修掉的那个缺陷的**反证**。
    /// </summary>
    internal static string Locate()
    {
        // ⓪ 先看「随插件一起分发的那份」
        try
        {
            foreach (string dir in PluginPaths.InstallFolders())
            {
                string candidate = System.IO.Path.Combine(dir, FileName);
                if (SafeExists(candidate)) return candidate;
            }
        }
        catch
        {
            // 候选目录列表取不到（极端环境）—— 不影响下面的向上查找
        }

        // ① 再从程序集目录逐级向上（开发布局 / 把文档放在工程根的用法）
        string start;
        try
        {
            start = AppContext.BaseDirectory;
            if (string.IsNullOrEmpty(start)) start = Directory.GetCurrentDirectory();
        }
        catch
        {
            return "";
        }

        return LocateFrom(start);
    }

    /// <summary>
    /// 从 <paramref name="startDir"/> 起逐级向上查找 <see cref="FileName"/>（**只向上，不向下**）。
    /// 同一级里优先「本目录直接有」，其次是「本目录下的插件同名子目录」，最后是「本目录下的 plugins 目录」。
    ///
    /// ⚠️ 正因为它只向上，宿主那种 <c>&lt;exe&gt;\plugins\Nps2FA\</c> 的布局它到不了 ——
    /// 那条路走 <see cref="Locate"/> 的 ⓪。
    ///
    /// ⚠️ 另有一处**无害但看着怪**的已知副作用（实测踩到）：这里的候选②是
    /// <c>&lt;dir&gt;\Nps2FA\配置教程.md</c>，而 <see cref="TutorialHtmlExporter"/> 的导出目录正是
    /// <c>%TEMP%\Nps2FA\</c> 并且会把源 Markdown 复制一份进去。于是**当 exe 目录位于 %TEMP% 之下时**
    /// （验证工程就是这样），向上走到 %TEMP% 那一级会捡到那份副本 —— 内容与源文件完全相同，
    /// 只影响「定位到的路径长什么样」。真实宿主里 exe 目录不在 %TEMP% 下，且 ⓪ 早就命中了，
    /// 所以这条不构成问题；记在这里是为了避免下次看到这个路径时误以为定位逻辑出错。
    /// </summary>
    internal static string LocateFrom(string startDir)
    {
        if (string.IsNullOrWhiteSpace(startDir)) return "";

        try
        {
            var dir = new DirectoryInfo(startDir);
            for (int level = 0; level < MaxAscend && dir != null; level++, dir = dir.Parent)
            {
                // ① 本目录直接有
                string direct = System.IO.Path.Combine(dir.FullName, FileName);
                if (SafeExists(direct)) return direct;

                // ② 本目录下的「插件同名子目录」里有（目录型分发包的常见布局）
                //    目录名复用 <see cref="PluginPaths.FolderName"/>，避免与数据目录口径漂移。
                string inPluginDir = System.IO.Path.Combine(dir.FullName, PluginPaths.FolderName, FileName);
                if (SafeExists(inPluginDir)) return inPluginDir;

                // ③ 本目录下的 plugins 目录里有（**plugins 根**，不含插件同名子目录）
                string inPlugins = System.IO.Path.Combine(dir.FullName, "plugins", FileName);
                if (SafeExists(inPlugins)) return inPlugins;
            }
        }
        catch
        {
            // 目录枚举失败（权限 / 路径过长）—— 视为未找到
        }

        return "";
    }

    private static bool SafeExists(string path)
    {
        try { return File.Exists(path); }
        catch { return false; }
    }

    private static string FingerprintOf(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return "";
            return $"{info.LastWriteTimeUtc.Ticks}|{info.Length}";
        }
        catch
        {
            return "";
        }
    }
}
