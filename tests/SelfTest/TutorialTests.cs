using SkiaSharp;

namespace Nps2FA.SelfTest;

/// <summary>
/// 「配置教程」这条链路（用户 2026-09-27 的要求：「配置教程请继续沿用本地 NpsPushBridge 项目中
/// 相同的实现方式：将其嵌入在配置菜单内，通过 HTML 渲染并在浏览器中打开」）。
///
/// ── 这条链路的形状 ──────────────────────────────────────────────────────
/// <code>
///   配置面板底栏「配置教程」按钮
///        ↓ IPanelHost.OpenTutorial()            ← 面板只转达意图（它不碰进程、不碰文件写入）
///   插件实现（Nps2FAPlugin.OpenTutorial）
///        ↓ TutorialDoc                         ← 取正文：**内置资源（编进 dll）优先**，磁盘文件回退 + 指纹缓存
///        ↓ TutorialHtmlExporter.Export         ← 落盘 .md → MarkdownHtml.RenderDocument → 落盘 .html
///        ↓ Process.Start(UseShellExecute)      ← 唤起系统默认浏览器
///   浏览器里的教程页面
/// </code>
///
/// ── 本组验什么、不验什么 ────────────────────────────────────────────────
/// <list type="bullet">
///   <item><b>验</b>：正文**就编在 dll 里**（与仓库那份逐字相同）、资源缺席时能回退到磁盘文件
///         （含真实宿主 <c>plugins\Nps2FA\</c> 那种「下一层」布局）、Markdown 真的被编译成
///         **完整 HTML 文档**（带 doctype / charset）、两份文件真的落盘、
///         导出目录**与 NpsPushBridge 不重叠**（否则两个插件会互相覆盖产物）、
///         面板按钮的几何与命中链路（点它只调一次 <c>OpenTutorial</c>，并把**真实结论**写进状态行）；</item>
///   <item><b>不验</b>：真的去唤起浏览器 —— 那会在跑测试的机器上弹出窗口，属于「测试的副作用」
///         （打开一个浏览器窗口不是任何人都愿意接受的事）。所以导出一律传 <c>openBrowser: false</c>，
///         只断言「到浏览器之前的每一步」。这一步本身没有分支逻辑（一行 <c>Process.Start</c>），
///         失败也已收敛成可读文案（见 TutorialHtmlExporter 的 <c>OpenLocalFile</c>）。</item>
/// </list>
/// </summary>
internal static class TutorialTests
{
    public static void Run(TestRunner t)
    {
        t.Group("配置教程：内嵌在配置菜单里，渲染成 HTML 后在浏览器中打开");

        // ────────────────────────────────────────────────────────────────
        // ① 正文来源：**内置资源优先**（用户 2026-09-27 的要求）
        //    「直接把 配置教程.md 写进 dll 变成单文件，这样也不需要用户手动把 md 放进指定目录」
        //    ①b/①c 再单独钉住「磁盘文件回退」那条 —— 见下面
        // ────────────────────────────────────────────────────────────────

        // 自愈：上一次运行如果被强杀，可能在输出目录里留下一个伪造的宿主布局。
        // 那玩意儿长得**和真教程一模一样**（同名同目录），留着会让下面所有断言读到错的文件
        // —— 先清掉，宁可多一行无用功，也不要让「上一次的垃圾」污染这一次的判断。
        CleanFakeHostLayout();

        var doc = new TutorialDoc();
        t.Eq(TutorialDoc.FileName, "配置教程.md", "文档名（唯一起作用的那一处）");
        t.Eq(TutorialDoc.EmbeddedResourceName, "Nps2FA.Docs.Tutorial.md",
            "内置资源名（必须与 csproj 的 LogicalName 逐字一致，见下面那条守护断言）");
        t.Eq(doc.Source, TutorialDoc.TutorialSource.Embedded,
            "★ 默认取的是**编进 dll 的内置资源** ★ —— 磁盘上有没有那个 md 都不影响");
        t.Eq(doc.Path, "",
            "内置资源那条路上没有文件路径（Path 是空串）—— 这正是「不需要任何外部文件」的意思");
        t.True(doc.Found, "拿到了教程内容");
        t.True(doc.Text.Length > 0, $"文档内容真的读进来了（{doc.Text.Length} 字符）");
        t.True(doc.Text.Contains("双因素验证"),
            "读到的确实是本插件的教程（开头就写着插件名，而不是别的什么 md）");
        t.True(doc.DescribeSource().Contains("内置"),
            $"来源说明说清了是内置的（实际：{doc.DescribeSource()}）—— 界面/日志要能分辨这份从哪来");

        // 内置正文应当与仓库里那份**逐字相同**。这一条盯的是「改了 md 忘了重新编译」：
        // 少了它，插件会一直显示上一版的教程，而且没有任何报错。
        string? repoRoot = HostIntegrationTests.FindRepoRoot();
        t.True(repoRoot is not null, "找到了工程根目录（含 Nps2FA.csproj 的那一级）");
        if (repoRoot is not null)
        {
            string repoDocPath = Path.Combine(repoRoot, TutorialDoc.FileName);
            t.True(File.Exists(repoDocPath), $"仓库里有 {TutorialDoc.FileName}（{repoDocPath}）");
            t.Eq(doc.Text, File.ReadAllText(repoDocPath),
                "★ 编进 dll 的那份与仓库里那份**逐字相同** ★ —— 改了 md 忘了重新编译，这一条立刻变红");

            // LogicalName 的守卫：C# 常量与两个 csproj 里的写法必须一致。
            // 不一致的表现是「资源找不到 → 静默回退到磁盘文件」，功能看着还用，问题却被掩盖。
            foreach (string csproj in new[] { "Nps2FA.csproj", Path.Combine("tests", "SelfTest", "SelfTest.csproj") })
            {
                string csprojPath = Path.Combine(repoRoot, csproj);
                t.True(File.Exists(csprojPath), $"找到 {csproj}");
                if (File.Exists(csprojPath))
                {
                    t.True(File.ReadAllText(csprojPath).Contains(
                            $"LogicalName=\"{TutorialDoc.EmbeddedResourceName}\"", StringComparison.Ordinal),
                        $"{csproj} 里的 LogicalName 与 {nameof(TutorialDoc.EmbeddedResourceName)} 一致"
                        + "（不一致 → 资源永远找不到 → 静默回退到磁盘文件，问题被掩盖）");
                }
            }
        }

        // 指纹缓存：同一个文档再读一次不该变；Invalidate 之后要能重新读出来
        string first = doc.Text;
        t.Eq(doc.Text, first, "重复读取返回同一份内容（内置内容在进程内不会变）");
        doc.Invalidate();
        t.Eq(doc.Text, first, "Invalidate 之后重新拿到的仍然是同一份内容");
        t.Eq(doc.Source, TutorialDoc.TutorialSource.Embedded, "Invalidate 之后来源依然是内置资源");

        // ────────────────────────────────────────────────────────────────
        // ①d 内置资源的**静态入口**：TutorialDoc.EmbeddedText()
        //     不需要实例就能取到正文 —— 诊断、以及「分发包 dll 里到底有没有教程」这类
        //     跨程序集的检查（HostIntegrationTests 里那条）都靠它。
        // ────────────────────────────────────────────────────────────────
        string embedded = TutorialDoc.EmbeddedText();
        t.True(embedded.Length > 0,
            $"★ 本程序集里真的带着教程正文 ★（{embedded.Length} 字符）"
            + " —— 这就是「用户不必再手动把 md 放进指定目录」的全部依据");
        t.Eq(embedded, first, "静态入口与实例属性拿到的是同一份（同一个惰性读取，没有第二份副本）");
        t.Eq(TutorialDoc.EmbeddedText(), embedded, "重复调用返回同一份（惰性缓存住，不会每次访问都解压资源）");
        t.True(embedded.StartsWith("#", StringComparison.Ordinal),
            "正文以 Markdown 标题开头（没被额外包一层壳，也没掺进非文档内容）");

        // ────────────────────────────────────────────────────────────────
        // ①b 磁盘文件回退：**真实宿主里那份文档只能靠「插件常驻位置」找到**
        //     （这条现在是回退路径 —— 资源缺席、或有人用别的方式构建时才会走到）
        // ────────────────────────────────────────────────────────────────
        // ★ 这以下所有实例都显式传 `preferEmbedded: false` ★ —— 它们验的是**回退路径**。
        // 默认构造优先取内置资源（那是插件在宿主里真正走的路），内置一命中，磁盘上的
        // 哨兵/伪文档就永远轮不到，下面这些「定位」断言会全部变成在测内置资源（且失败）。
        // 用构造参数切换而不是「把资源删掉」：同一个程序集里两条路各自跑通，互不干扰。
        //
        // 宿主把插件装在 <宿主 exe 目录>\plugins\Nps2FA\ —— 也就是 exe 目录的**下一层**；
        // 而「从程序集目录逐级向上」只向上走，且它查的是 plugins **根**
        // （<dir>\plugins\配置教程.md），不是 <dir>\plugins\Nps2FA\配置教程.md。
        // 所以哪怕文件就摆在那儿也找不到 —— 真机上点「配置教程」只得到「未找到」，根因就在这。
        // （影子拷贝也不救场：宿主只挑 dll / json / pdb / config / xml / txt，.md 不在其列。）
        string fakeHost = Path.Combine(PluginPaths.Folder, "fakehost");
        string fakePluginDir = Path.Combine(fakeHost, "plugins", PluginPaths.FolderName);
        Directory.CreateDirectory(fakePluginDir);
        string fakeTutorial = Path.Combine(fakePluginDir, TutorialDoc.FileName);
        File.WriteAllText(fakeTutorial, "# 伪宿主布局里的教程\n");

        // ★ 反证的口径要精确：不是「返回空」，而是「**看不到下面那一层**」★
        // 为什么不能断言返回空 —— 实测踩到：fakehost 建在 %TEMP% 下，而向上走到 %TEMP% 那一级时，
        // 候选②（<dir>\Nps2FA\配置教程.md）会捡到**导出器自己的产物** %TEMP%\Nps2FA\配置教程.md
        // （Export 会把源 Markdown 复制一份到导出目录）。内容相同、无害，但它让「返回空」这条前提不成立。
        // 真正要钉住的命题只有一个：插件目录这种「下一层」的位置，只向上走永远够不到。
        string viaUpward = TutorialDoc.LocateFrom(fakeHost);
        t.NotEq(viaUpward, fakeTutorial,
            "★ 反证 ★ 即便 plugins\\" + PluginPaths.FolderName + "\\" + TutorialDoc.FileName
            + " 就摆在 " + fakeHost + " 下，「从程序集目录逐级向上」也不会返回它 —— 这正是宿主里的真实布局");
        t.False(viaUpward.StartsWith(fakeHost, StringComparison.OrdinalIgnoreCase),
            "向上查找从不会返回 " + fakeHost + " 之下的路径"
            + $"（实际：{(viaUpward.Length == 0 ? "（未找到）" : viaUpward)}）");

        var installFolders = PluginPaths.InstallFolders();
        t.True(installFolders.Count > 0, "「插件常驻位置」候选非空（一个都没有就没法定位随插件分发的那份文档）");
        t.Eq(installFolders.Distinct(StringComparer.OrdinalIgnoreCase).Count(), installFolders.Count,
            "候选目录已去重（正常情形下数据目录就是第一项，重复会让同一个位置被查两遍）");
        t.Eq(installFolders[^1], PluginPaths.Folder,
            "数据目录排在**最后**（正常时它等于第一项；被环境变量接管或只读回退时，它是最后的机会）");
        t.True(installFolders.Take(2).Any(d =>
                d.EndsWith(Path.Combine("plugins", PluginPaths.FolderName), StringComparison.OrdinalIgnoreCase)),
            "前两个候选里有目录型插件的常驻位置 plugins\\" + PluginPaths.FolderName
            + $"（实际：{string.Join(" | ", installFolders)}）");

        // 端到端：把一份「插件文件夹里的」教程放进数据目录 → 定位必须命中它
        // （数据目录就是候选表里的最后一个，也就是宿主布局里 plugins\Nps2FA\ 的角色）
        string sentinel = Path.Combine(PluginPaths.Folder, TutorialDoc.FileName);
        File.WriteAllText(sentinel, "# 随插件分发的那一份\n");
        var withShipped = new TutorialDoc(preferEmbedded: false);
        t.Eq(withShipped.Source, TutorialDoc.TutorialSource.File,
            "关掉内置资源后，来源是**磁盘文件**（回退路径确实存在，不是死代码）");
        t.Eq(withShipped.Path, sentinel,
            "★ 定位优先取「随插件一起分发的那一份」★ —— 它与装着的这版 dll 配套，"
            + "而不是目录树上碰巧躺着的另一个同名文件");
        t.True(withShipped.Text.Contains("随插件分发"), "读到的确实是那一份的内容");
        t.True(withShipped.DescribeSource().Contains(sentinel),
            $"来源说明带着真实路径（实际：{withShipped.DescribeSource()}）—— 回退时要能一眼看出读的是哪个文件");

        // 收尾：删掉哨兵目录，后面的用例继续用真实文档（各自实例各有一份缓存，互不影响）
        File.Delete(sentinel);
        DeleteDir(fakeHost);
        t.False(File.Exists(sentinel), "哨兵文件已清理（不能给后面的用例留一个假的教程）");

        // ────────────────────────────────────────────────────────────────
        // ①c ★ 真实宿主布局的端到端验证 ★：<exe 目录>\plugins\Nps2FA\配置教程.md
        //     （同样显式关掉内置资源 —— 验的是「万一资源没了，靠定位还能不能救回来」）
        // ────────────────────────────────────────────────────────────────
        // 宿主里就是这个形状，而**进程基目录就是 exe 目录** —— 所以测试的输出目录
        // （tests\SelfTest\bin\Release\tfm\）天然等价于宿主里那个 exe 目录：
        // 在它下面搭出 plugins\Nps2FA\ 两层，就得到了与真机逐字相同的相对位置关系。
        try
        {
            Directory.CreateDirectory(FakeHostPluginDir);
            File.WriteAllText(HostShapedTutorial, "# 宿主布局里的教程\n");

            var fromHostLayout = new TutorialDoc(preferEmbedded: false);
            t.Eq(fromHostLayout.Path, HostShapedTutorial,
                "★ 修复前这里必然是「未找到」★：文档在 exe 目录的**下一层**，"
                + "只向上走的查找永远够不到它（只有查「插件常驻位置」才能命中）");
            t.True(fromHostLayout.Text.Contains("宿主布局"), "读到的正是 plugins\\Nps2FA\\ 里那一份");

            // 把用户点那个按钮之后发生的整条链路走完：定位到的 .md → 落盘 → 编译成 HTML
            var hostExport = TutorialHtmlExporter.Export(fromHostLayout, openBrowser: false);
            t.True(hostExport.HtmlPath.Length > 0 && File.Exists(hostExport.HtmlPath),
                "宿主布局下「落盘 → 编译 HTML」也走通了（这就是「配置教程」按钮干的那件事）");
            t.True(File.ReadAllText(hostExport.HtmlPath).Contains("宿主布局"),
                "编译出来的 HTML 里就是 plugins\\Nps2FA\\ 那份文档的内容（不是别的什么地方的）");
        }
        finally
        {
            CleanFakeHostLayout();
        }
        t.False(File.Exists(HostShapedTutorial),
            "伪宿主布局已清理（下一次运行不会捡到一个假教程）");

        // ────────────────────────────────────────────────────────────────
        // ② Markdown → HTML：必须是**完整文档**（浏览器直接打开就能看）
        // ────────────────────────────────────────────────────────────────
        const string markdown = """
            # 标题

            一段正文，含 `行内代码` 与 **粗体**，链接 [例子](https://example.com/?a=1&b=2)。

            ```csharp
            var a = 1 && 2 < 3;   // 这里的 < 与 & 必须被转义
            ```

            | 列 | 值 |
            | --- | --- |
            | a | <b>不是标签</b> |
            """;

        string html = MarkdownHtml.RenderDocument(markdown);

        t.True(html.StartsWith("<!DOCTYPE html>", StringComparison.Ordinal),
            "产物是完整 HTML 文档（以 <!DOCTYPE html> 开头，浏览器直接打开就能渲染）");
        t.True(html.Contains("charset", StringComparison.OrdinalIgnoreCase)
               && html.Contains("utf-8", StringComparison.OrdinalIgnoreCase),
            "声明了 UTF-8（少了它，中文在不同机器上会变成乱码）");
        t.True(html.Contains(MarkdownHtml.DocumentTitle), $"页面标题是「{MarkdownHtml.DocumentTitle}」");
        t.False(html.Contains("```", StringComparison.Ordinal),
            "围栏标记没有被原样带进 HTML（进 HTML 的应当是 <pre><code>）");

        // ★ 转义的硬要求：先 & 后 < ★ 顺序反了会把已生成的实体再转一次（&lt; → &amp;lt;）
        t.True(html.Contains("&amp;&amp;"), "代码块里的 & 被正确转义成 &amp;（且没有被二次转义成 &amp;amp;）");
        t.True(html.Contains("&lt;"), "代码块里的 < 被转义成 &lt;");
        t.False(html.Contains("&amp;lt;"), "没有出现双重转义（&amp;lt;）—— 那说明 & 与 < 的替换顺序反了");
        t.False(html.Contains("<b>不是标签</b>"),
            "正文里手写的 HTML 标签被转义了（教程是数据，不是可执行标记）");
        t.True(html.Contains("href=") && html.Contains("example.com"),
            "Markdown 链接被渲染成可点的 <a>（教程改成浏览器呈现之后，链接就该真的能点）");

        // 空输入不该炸（导出路径上任何一步抛异常都会让「打开教程」失败）。
        // ⚠️ 空 Markdown 得到的仍然是**一份完整文档**（只是里面没有内容块）——
        //    「空内容」这件事由 TutorialHtmlExporter 提前拦下并给出可读原因（见下面 ③ 段）。
        string emptyHtml = MarkdownHtml.RenderDocument("");
        t.True(emptyHtml.StartsWith("<!DOCTYPE html>", StringComparison.Ordinal),
            "空 Markdown 仍然产出完整文档（没有内容块，但 HTML 骨架齐全）");
        t.False(emptyHtml.Contains("<p>", StringComparison.Ordinal),
            "空 Markdown 不产出空段落（否则页面上会出现一块莫名其妙的空白）");
        t.NoThrow(() => MarkdownHtml.RenderDocument(null), "null 入参不抛异常（教程内容永远不该让插件崩）");

        // ────────────────────────────────────────────────────────────────
        // ③ 导出：落盘 → 编译 → （跳过）打开
        // ────────────────────────────────────────────────────────────────
        string expectedDir = Path.Combine(Path.GetTempPath(), "Nps2FA");
        t.Eq(TutorialHtmlExporter.OutputDirectory(), expectedDir,
            $"导出目录是 %TEMP%\\Nps2FA —— ★ 与 NpsPushBridge 的 %TEMP%\\NpsPushBridge 不重叠 ★"
            + "（两个插件各写各的产物，不会互相覆盖）");
        t.Eq(TutorialHtmlExporter.HtmlFileName, "配置教程.html", "编译产物的文件名");
        t.Eq(TutorialHtmlExporter.MarkdownFileName, TutorialDoc.FileName,
            "落盘的 Markdown 与源文档同名（出问题时可以直接对照两份文件）");

        // 刻意传 openBrowser: false —— 不在测试机上弹浏览器
        var result = TutorialHtmlExporter.Export(doc, openBrowser: false);

        t.True(result.MarkdownPath.Length > 0 && File.Exists(result.MarkdownPath),
            $"Markdown 真的落盘了：{result.MarkdownPath}");
        t.True(result.HtmlPath.Length > 0 && File.Exists(result.HtmlPath),
            $"HTML 真的落盘了：{result.HtmlPath}");
        t.False(result.Opened, "本轮刻意跳过了「唤起浏览器」这一步（测试的副作用必须可控）");
        t.False(result.Ok,
            "★ 没打开就不算走通 ★ Ok 为 false —— 否则日志里会出现「导出成功」而用户屏幕上什么都没有");
        t.True(result.Error is not null && result.Error.Length > 0,
            $"跳过打开时有可读原因（实际：{result.Error}）");
        t.True(result.Describe().Contains("未打开") || result.Describe().Contains("已写出"),
            $"Describe() 说的是实话（实际：{result.Describe()}）—— 已写出但没打开");

        string written = File.ReadAllText(result.HtmlPath);
        t.True(written.StartsWith("<!DOCTYPE html>", StringComparison.Ordinal),
            "落盘的那份 HTML 也是完整文档（用记事本打开就能看出是 HTML）");

        // ★ Result 的 Ok 语义：default 必须算失败 ★
        // 值类型的 default(Result) 里 Error 是 null（字段初值不经过构造函数）。
        // 若把 null 也算作「无错误」，一个**从未被赋值**的结果对象就会自称成功 ——
        // 调用方漏写赋值分支时，日志里会出现「导出成功」而磁盘上什么都没有。
        t.False(default(TutorialHtmlExporter.Result).Ok,
            "★ default(Result).Ok == false ★（null 表示「未被构造过」= 失败，而不是「没有错误」）");
        t.True(default(TutorialHtmlExporter.Result).Describe().Length > 0,
            "default 的 Describe() 也给出可读文本（调用方普遍直接塞进界面/日志，返回 null 会在下游炸）");

        var nullDoc = TutorialHtmlExporter.Export((TutorialDoc)null!, openBrowser: false);
        t.False(nullDoc.Ok, "文档对象为 null 时导出失败（而不是抛 NullReferenceException）");

        var emptyDoc = TutorialHtmlExporter.Export("", openBrowser: false);
        t.False(emptyDoc.Ok, "内容为空时导出失败，且理由里说的是「内容为空」");
        t.True(emptyDoc.Error.Contains("空"), $"理由可读（实际：{emptyDoc.Error}）");

        // 注入一段内容导出的形态：让「落盘 → 编译」两步可以脱离文档定位单独验证
        var injected = TutorialHtmlExporter.Export("# 临时内容\n\n测试用。\n", openBrowser: false);
        t.True(injected.MarkdownPath.Length > 0 && File.Exists(injected.MarkdownPath),
            "注入内容的导出形态同样写出 Markdown（这条通道给测试与将来复用）");
        t.True(File.ReadAllText(injected.HtmlPath).Contains("临时内容"),
            "注入的内容出现在 HTML 产物里（编译用的就是刚写进去的那份）");

        // 落盘用 UTF-8 **无 BOM**：带 BOM 时浏览器虽然也能处理，但比对内容会被多余字节干扰
        byte[] head = File.ReadAllBytes(injected.MarkdownPath);
        t.False(head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF,
            "写出的 Markdown 是 UTF-8 无 BOM（与源文档逐字节可比）");

        // ────────────────────────────────────────────────────────────────
        // ④ 面板侧：按钮在底栏、不与别的按钮重叠，点了只调一次 OpenTutorial
        // ────────────────────────────────────────────────────────────────
        var host = new FakePanelHost();
        var panel = new ConfigPanel(host);
        Draw(panel, (int)ConfigPanel.DefaultWidth, (int)ConfigPanel.DefaultHeight);

        var tutorial = panel.ProbeRect("Tutorial");
        t.True(tutorial.Width > 0f && tutorial.Height > 0f,
            $"底栏有「配置教程」按钮（x {tutorial.Left:0.#}..{tutorial.Right:0.#} / y {tutorial.Top:0.#}..{tutorial.Bottom:0.#}）");
        t.Eq(panel.ProbeRect("Export").Left - tutorial.Right, 8f,
            "它与「导出备份」之间正好留 8 像素间距（排布与其余按钮同一套规则）");

        // 五个按钮两两不重叠 —— 这是「加了按钮之后点错」这类缺陷唯一能被自动发现的地方
        string[] footer = { "Tutorial", "Export", "Import", "OpenFolder", "Save" };
        bool overlap = false;
        for (int i = 0; i < footer.Length; i++)
        {
            for (int j = i + 1; j < footer.Length; j++)
            {
                if (Intersects(panel.ProbeRect(footer[i]), panel.ProbeRect(footer[j]))) overlap = true;
            }
        }
        t.False(overlap, "底栏五个按钮两两互不重叠（含新加的「配置教程」）");

        // 最窄窗口下也要完整落在窗口里（MinWidth = 840）
        var narrow = new ConfigPanel(host);
        Draw(narrow, (int)ConfigPanel.MinWidth, (int)ConfigPanel.MinHeight);
        var narrowTutorial = narrow.ProbeRect("Tutorial");
        t.True(narrowTutorial.Left >= 16f && narrowTutorial.Right < ConfigPanel.MinWidth,
            $"最小窗口宽（{ConfigPanel.MinWidth}）时按钮仍完整在窗口内（x {narrowTutorial.Left:0.#}..{narrowTutorial.Right:0.#}）");

        // 悬停编号必须与别的控件不同（否则「亮着 A、点下去触发 B」这类错位无法被发现）
        var hoverPanel = new ConfigPanel(host);
        Draw(hoverPanel, (int)ConfigPanel.DefaultWidth, (int)ConfigPanel.DefaultHeight);
        var hoverRect = hoverPanel.ProbeRect("Tutorial");
        hoverPanel.OnMouseMove(hoverRect.MidX, hoverRect.MidY);
        int tutorialHover = hoverPanel.ProbeHoverTarget;

        hoverPanel.OnMouseMove(hoverPanel.ProbeRect("Export").MidX, hoverPanel.ProbeRect("Export").MidY);
        int exportHover = hoverPanel.ProbeHoverTarget;

        t.True(tutorialHover != 0, $"鼠标移到「配置教程」上会被感知到（悬停编号 {tutorialHover}）");
        t.NotEq(tutorialHover, exportHover, "它与相邻按钮的悬停编号不同（不会被当成同一个控件）");

        // 点它：只调一次 OpenTutorial，并把返回的**真实结论**写进状态行
        int before = host.OpenTutorialCalls;
        panel.ProbeClick(tutorial.MidX, tutorial.MidY);
        t.Eq(host.OpenTutorialCalls, before + 1, "点「配置教程」调用了恰好一次 OpenTutorial");
        t.Eq(panel.ProbeStatus, host.OpenTutorialMessage,
            $"★ 状态行显示的是实现返回的原文 ★（实际「{panel.ProbeStatus}」）"
            + " —— 面板不写「已打开教程」这类写死的成功话术，失败时用户看到的才是实话");

        // 失败文案也要如实显示（临时目录不可写 / 没有默认浏览器时走的就是这条）
        host.OpenTutorialMessage = "打开配置教程失败：无法获取系统临时目录，导出中止";
        panel.ProbeClick(tutorial.MidX, tutorial.MidY);
        t.Eq(panel.ProbeStatus, host.OpenTutorialMessage,
            "实现报失败时，状态行如实显示失败原文（绝不谎称成功）");

        // ────────────────────────────────────────────────────────────────
        // ⑤ 详情页 / 岛内组件不该碰到教程这条链路
        // ────────────────────────────────────────────────────────────────
        var twoFactor = new FakeTwoFactorHost();
        var widget = new TwoFactorWidget(twoFactor);
        widget.DetailPage!.OnMouseDown(5f, 5f);
        widget.DetailPage!.OnMouseUp(5f, 5f);
        widget.OnRightClick();
        t.Eq(twoFactor.OpenTutorialCalls, 0,
            "岛内组件与详情页的任何操作都不会触发「打开教程」（只有配置面板那一个按钮会）");

        // ────────────────────────────────────────────────────────────────
        // ⑥ 文档口径：教程本身要写清新入口与新行为
        // ────────────────────────────────────────────────────────────────
        t.True(doc.Text.Contains("配置教程"),
            "配置教程.md 里写到了新的「配置教程」按钮（按钮是它自己的入口，必须自洽）");
        t.True(doc.Text.Contains("浏览器"),
            "配置教程.md 里说明了它是用浏览器打开的（否则用户会以为窗口里应该多出一屏）");
        t.False(doc.Text.Contains("最多同时显示 4 行"),
            "配置教程.md 里不再写「最多同时显示 4 行」—— 高度已随内容自适应，那句话成了过时信息");

        // ────────────────────────────────────────────────────────────────
        // 收尾：把导出目录恢复成**真实教程**的产物
        // ────────────────────────────────────────────────────────────────
        // ①c 那次导出写进 %TEMP%\Nps2FA\ 的是伪造内容。留着的话，用户手点一次「配置教程」
        // 或者直接去看那份 HTML，看到的会是一份测试造出来的假文档。
        // 与「动剪贴板前留档、用完放回去」同一个原则：**测试不该在机器上留痕迹**。
        TutorialHtmlExporter.Export(doc, openBrowser: false);
        t.True(File.ReadAllText(TutorialHtmlExporter.OutputHtmlPath()).Contains("双因素验证"),
            "导出目录里留的是真实教程的产物（测试痕迹已清干净）");
    }

    /// <summary>两个矩形是否相交（用于「底栏按钮互不重叠」这条断言）。</summary>
    private static bool Intersects(SKRect a, SKRect b)
        => a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;

    /// <summary>
    /// 递归删目录（本组用来清掉「伪宿主布局」那个临时结构）。
    /// 删不掉不算失败 —— 它就在测试自己的临时目录里，进程结束时会一起被清掉。
    /// </summary>
    private static void DeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch { /* 留着也无害 */ }
    }

    /// <summary>
    /// 测试输出目录下模拟出来的宿主插件目录 —— 与真机里 <c>&lt;exe 目录&gt;\plugins\Nps2FA\</c> 同形。
    /// 把文档放这儿，就等于把宿主装机后的那份文档摆到位。
    /// </summary>
    private static string FakeHostPluginDir =>
        Path.Combine(AppContext.BaseDirectory, "plugins", PluginPaths.FolderName);

    /// <summary>上面那个目录里的教程文件（模拟宿主装机布局用）。</summary>
    private static string HostShapedTutorial => Path.Combine(FakeHostPluginDir, TutorialDoc.FileName);

    /// <summary>清掉模拟出来的宿主布局（含空目录）。</summary>
    private static void CleanFakeHostLayout()
    {
        try
        {
            if (File.Exists(HostShapedTutorial)) File.Delete(HostShapedTutorial);

            // 只在目录**空了**才删，避免误删将来真放在这儿的东西
            string pluginsRoot = Path.Combine(AppContext.BaseDirectory, "plugins");
            if (Directory.Exists(FakeHostPluginDir) && Directory.GetFileSystemEntries(FakeHostPluginDir).Length == 0)
                Directory.Delete(FakeHostPluginDir);
            if (Directory.Exists(pluginsRoot) && Directory.GetFileSystemEntries(pluginsRoot).Length == 0)
                Directory.Delete(pluginsRoot);
        }
        catch
        {
            // 清不掉也不该让整组用例失败 —— 上面两条 File.Exists 断言会把结果如实报出来
        }
    }

    /// <summary>
    /// 按给定尺寸把面板画一帧。
    ///
    /// ★ 为什么必须先画一帧 ★ 面板的布局是**懒算**的（<c>EnsureLayout</c>：尺寸没变就直接返回），
    /// 而 <c>ProbeRect</c> 拿的就是那份布局 —— 不先画一帧，探针只会按默认尺寸算一次，
    /// 「最小窗口下按钮还在不在窗口里」这条断言就变成在测**另一个尺寸**。
    /// 画的内容不重要（本组只关心几何），但画布尺寸必须与要断言的窗口尺寸一致。
    /// </summary>
    private static void Draw(ConfigPanel panel, int width, int height)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        panel.Draw(surface.Canvas, width, height);
    }
}
