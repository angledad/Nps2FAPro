using System.Text;

namespace Nps2FA;

/// <summary>
/// Markdown → **HTML 文件**的转义与渲染 —— **纯逻辑、零绘制、零依赖**，可在验证工程里逐条断言。
///
/// ★ 来源 ★
/// 本文件与 <see cref="TutorialDoc"/> / <see cref="MarkdownDoc"/> / <see cref="TutorialHtmlExporter"/>
/// 一同来自本机 NpsPushBridge 插件，按「与那边保持同一实现方式」的要求原样沿用，
/// 只改了命名空间与插件专有名称（`temp` 目录名、生成器 meta）。
/// ★ 本类存在的意义 ★
/// 教程原先由 <see cref="MarkdownDoc"/> 的块模型「直接」解析后在插件窗口里绘制，
/// Markdown 只是被解析成内部块、并不存在任何「文档中间产物」。本类把链路改成：
///
/// <code>
///   原始 Markdown
///        ↓  MarkdownHtml.Escape / RenderInline / RenderBlock   ← 本类
///   转义后的 HTML 文档（完整 &lt;!DOCTYPE html&gt; 文档）
///        ↓  落盘为 .html + 交给默认浏览器
///   浏览器渲染出的教程页面
/// </code>
///
/// 即「**先把 Markdown 转义成 HTML 文件，再基于该 HTML 呈现**」——HTML 成为唯一中间产物。
/// 它会被 <see cref="TutorialHtmlExporter"/> 写到 <c>%TEMP%\Nps2FA\</c> 下并用浏览器打开，
/// 因此「转义是否正确」可以在插件之外被独立核对（打开文件即可看到实际文本）。
///
/// ★ 为什么不用现成的 HTML 解析器 ★
/// 1. 插件是**单文件交付**（不引用任何第三方 dll，连 SkiaSharp 都由宿主提供）；
/// 2. 我们既是 HTML 的**生产者**又是**消费者**，语法封闭可控，不需要容错 HTML5 解析器；
/// 3. 本仓库已有「解析类逻辑必须可被验证工程断言」的既定做法
///    （见 <see cref="MarkdownDoc"/>、<see cref="TutorialDoc"/>）。
///
/// ★ 转义的硬要求（用户明确点名）★
/// <list type="bullet">
/// <item><b>特殊字符</b>：<c>&amp;</c> 必须**最先**替换，否则会把后面生成的实体里的 &amp; 再转一次
///       （<c>&amp;lt;</c> → <c>&amp;amp;lt;</c>）；<c>&lt;</c> <c>&gt;</c> <c>"</c> <c>'</c> 同样转义。</item>
/// <item><b>代码块</b>：内容**逐字转义、绝不解析行内语法** —— 代码里的 <c>&lt;div&gt;</c>、
///       <c>a &amp;&amp; b</c>、<c>**notbold**</c> 都必须原样显示。</item>
/// <item><b>链接</b>：从 Markdown 的 <c>[文字](地址)</c> 转为 <c>&lt;a href="转义后的地址"&gt;文字&lt;/a&gt;</c>；
///       地址里的 <c>&amp;</c> / <c>"</c> 必须转义，否则会截断属性值。</item>
/// <item><b>换行</b>：块之间的语义由标签承载；代码块内换行转为 <c>\n</c>（保留），
///       普通段落内的单换行按 Markdown 语义折叠为空格。</item>
/// </list>
/// </summary>
internal static class MarkdownHtml
{
    /// <summary>
    /// **是否把链接渲染成可点的 <c>&lt;a&gt;</c> 标签。** 默认 <c>true</c>。
    ///
    /// ★ 为什么现在默认为 true（2026-09-21 改动）★
    /// 教程原先是在**插件窗口内**绘制的，而插件窗口只收到 <c>SetDraw / SetMouse / SetKey</c>
    /// 三路事件、**没有任何「打开链接」的通道** —— 那时生成 <c>&lt;a&gt;</c> 等于造一个
    /// 「看起来能点、其实点不动」的死链接，所以当时刻意默认关掉、退化成
    /// 「链接文字 + 行内代码显示地址」供用户手工复制。
    ///
    /// 教程现在改为**导出 HTML 文件并用浏览器打开**，超链接点击由浏览器负责 ——
    /// 原先那条限制**不再成立**，因此默认改为 <c>true</c>，让教程里的链接真正可点。
    ///
    /// 仍保留这个开关，是因为「HTML 产物另有用途」时可能需要禁用它
    /// （例如把 HTML 嵌进某个不允许外链的容器）；<see cref="MarkdownHtml"/> 的
    /// 调用方若确实需要退化形态，显式设为 <c>false</c> 即可。
    /// </summary>
    public static bool AllowAnchors { get; set; } = true;

    // ====================================================================
    // 一、转义
    // ====================================================================

    /// <summary>
    /// 把文本转义为可安全嵌入 HTML 的形态。
    ///
    /// ⚠️ <c>&amp;</c> 必须**第一个**替换 —— 顺序错了会把后续实体里的 &amp; 再转义一次，
    /// 用户看到的就是字面量 <c>&amp;lt;</c> 而不是 <c>&lt;</c>。
    /// </summary>
    public static string Escape(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";

        // 绝大多数文本不含任何需转义字符 —— 先扫一遍，避免无谓的 5 次分配
        if (!NeedsEscape(text)) return text;

        var sb = new StringBuilder(text.Length + 16);
        AppendEscaped(sb, text);
        return sb.ToString();
    }

    /// <summary>文本里是否含需要转义的字符（用于走快路径）。</summary>
    private static bool NeedsEscape(string text)
    {
        foreach (char c in text)
        {
            if (c == '&' || c == '<' || c == '>' || c == '"' || c == '\'') return true;
        }
        return false;
    }

    /// <summary>把文本转义后追加到 <paramref name="sb"/>（顺序见 <see cref="Escape"/> 的说明）。</summary>
    private static void AppendEscaped(StringBuilder sb, string text)
    {
        foreach (char c in text)
        {
            switch (c)
            {
                case '&': sb.Append("&amp;"); break;    // ⚠️ 必须最先处理
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\'': sb.Append("&#39;"); break;
                default: sb.Append(c); break;
            }
        }
    }

    /// <summary>
    /// 转义**属性值**（<c>href</c> / <c>title</c> 等）。
    ///
    /// 与 <see cref="Escape"/> 的唯一区别：空白字符（含换行、制表）在这里被折叠成单个空格 ——
    /// 裸换行出现在属性值里会让 HTML 解析器把属性截断，是「链接显示不完整」的常见成因。
    /// </summary>
    public static string EscapeAttribute(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";

        var sb = new StringBuilder(value.Length + 8);
        bool lastWasSpace = false;

        foreach (char c in value)
        {
            if (c == '\r' || c == '\n' || c == '\t')
            {
                if (!lastWasSpace) { sb.Append(' '); lastWasSpace = true; }
                continue;
            }
            lastWasSpace = c == ' ';

            switch (c)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\'': sb.Append("&#39;"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// 地址是否**值得做成可点的链接**。
    ///
    /// 判定「是不是一个像样的可点地址」：只认 <c>http</c> / <c>https</c> / <c>mailto</c>
    /// 三种 scheme，并排除含 <c>&lt; &gt; "</c> 或空格的字符串。
    ///
    /// ★ 为什么必须限定 scheme ★
    /// 教程里大量出现 <c>&lt;NPS 安装目录&gt;</c>、<c>&lt;电脑IP&gt;</c>、<c>&lt;端口&gt;</c>
    /// 这类**占位符**。若宽松地把「尖括号包起来的东西」都当链接，
    /// 它们会被渲染成 href 为 <c>NPS 安装目录</c> 的无效链接，既点不动又难看。
    /// 限定 scheme 后，只有真正以协议开头的串才会成为链接。
    ///
    /// 返回 <c>true</c> 的地址在 <see cref="AllowAnchors"/> 打开时（当前默认）
    /// 会被渲染成真正可点的 <c>&lt;a href&gt;</c>；否则退化为「文字 + 行内代码显示地址」。
    /// </summary>
    public static bool IsLinkable(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;

        string u = url.Trim();
        if (u.Length == 0) return false;

        // 排除「行内代码被误当链接」的情形（教程里大量出现 `http://<电脑IP>:1403/` 这类占位符）
        foreach (char c in u)
        {
            if (c == '<' || c == '>' || c == '"' || c == ' ') return false;
        }

        return u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || u.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || u.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase);
    }

    // ====================================================================
    // 二、行内 → HTML
    // ====================================================================

    /// <summary>
    /// 把一段 Markdown 行内文本渲染成 HTML。
    ///
    /// 处理的语法：<c>**粗体**</c> → <c>&lt;strong&gt;</c>、<c>`代码`</c> → <c>&lt;code&gt;</c>、
    /// <c>[文字](地址)</c> → <c>&lt;a href="…"&gt;</c>（见 <see cref="AllowAnchors"/>）、
    /// <c>&lt;http://…&gt;</c> 自动链接、<c>*斜体*</c>（按普通文字处理）。
    ///
    /// ⚠️ **标签是我们自己插进去的，用户文字必须先转义** —— 顺序必须是「先转义、后拼标签」，
    /// 反了会把用户输入的 <c>&lt;strong&gt;</c> 变成真的加粗标签（内容注入）。
    /// 本实现的做法是：**逐段收集纯文本 → 转义 → 再包标签**，从结构上杜绝这个错误。
    /// </summary>
    public static string RenderInline(string? text)
        => RenderInline(MarkdownDoc.ParseInline(text ?? ""), allowLinks: true);

    /// <summary>
    /// 把已解析好的行内片段序列渲染成 HTML。
    /// </summary>
    /// <param name="spans">来自 <see cref="MarkdownDoc.ParseInline"/> 的片段（其 Text 是**未转义的原文**）。</param>
    /// <param name="allowLinks">是否把链接片段渲染成 <c>&lt;a&gt;</c>。</param>
    public static string RenderInline(IReadOnlyList<MarkdownDoc.Span>? spans, bool allowLinks = true)
    {
        if (spans == null || spans.Count == 0) return "";

        var sb = new StringBuilder();
        foreach (var span in spans)
        {
            if (span.Text.Length == 0) continue;

            // 链接片段：Text = 可见文字，Href = 地址（见 MarkdownDoc.Span 的说明）
            if (span.Href.Length > 0)
            {
                if (allowLinks && AllowAnchors)
                {
                    sb.Append("<a href=\"").Append(EscapeAttribute(span.Href)).Append("\">")
                      .Append(Escape(span.Text))
                      .Append("</a>");
                }
                else
                {
                    // 不能做成可点链接时，退化为「文字 + 行内代码显示地址」——
                    // 信息不丢，且地址用代码样式与正文区分（浏览器按 <code> 用等宽字形呈现）。
                    sb.Append(Escape(span.Text));
                    sb.Append(" <code>").Append(Escape(span.Href)).Append("</code>");
                }
                continue;
            }

            // ⚠️ 顺序：先 Escape（用户内容），后包标签（我们的语义）
            string escaped = Escape(span.Text);
            if (span.Code)
                sb.Append("<code>").Append(escaped).Append("</code>");
            else if (span.Bold)
                sb.Append("<strong>").Append(escaped).Append("</strong>");
            else
                sb.Append(escaped);
        }
        return sb.ToString();
    }

    // ====================================================================
    // 三、块 → HTML
    // ====================================================================

    /// <summary>把块序列渲染成 HTML 片段（不含 &lt;html&gt;/&lt;head&gt;/&lt;body&gt; 包装）。</summary>
    public static string RenderBlocks(IReadOnlyList<MarkdownDoc.Block>? blocks)
    {
        if (blocks == null || blocks.Count == 0) return "";

        var sb = new StringBuilder();
        for (int i = 0; i < blocks.Count; i++)
        {
            // 相邻同类型列表项合并进同一个 <ul>/<ol>，避免每项一个单元素列表
            var block = blocks[i];
            if (block.Kind == MarkdownDoc.BlockKind.ListItem)
            {
                bool ordered = block.Ordinal > 0;
                sb.Append(ordered ? "<ol>" : "<ul>");
                int j = i;
                while (j < blocks.Count
                       && blocks[j].Kind == MarkdownDoc.BlockKind.ListItem
                       && (blocks[j].Ordinal > 0) == ordered)
                {
                    AppendListItem(sb, blocks[j]);
                    j++;
                }
                sb.Append(ordered ? "</ol>" : "</ul>");
                i = j - 1;
                continue;
            }

            sb.Append(RenderBlock(block));
        }
        return sb.ToString();
    }

    /// <summary>把单个块渲染成 HTML 片段（以换行结尾，便于阅读与断言）。</summary>
    public static string RenderBlock(MarkdownDoc.Block? block)
    {
        if (block == null) return "";

        switch (block.Kind)
        {
            case MarkdownDoc.BlockKind.Heading:
            {
                int level = block.Level switch { 1 => 1, 2 => 2, _ => 3 };  // 渲染只用三级（h1/h2/h3，更深的降到 h3）
                return $"<h{level}>{RenderInline(block.Spans)}</h{level}>\n";
            }

            case MarkdownDoc.BlockKind.Paragraph:
                return $"<p>{RenderInline(block.Spans)}</p>\n";

            case MarkdownDoc.BlockKind.ListItem:
            {
                var sb = new StringBuilder();
                AppendListItem(sb, block);
                return sb.ToString();
            }

            case MarkdownDoc.BlockKind.CodeBlock:
            {
                // ⚠️ 代码块内容**逐字转义**，不解析任何行内语法、不做任何折叠。
                // 代码里的 `<div>`、`a && b`、`**x**` 必须原样显示。
                var sb = new StringBuilder();
                if (block.Language.Length > 0)
                    sb.Append("<pre><code class=\"language-").Append(EscapeAttribute(block.Language)).Append("\">");
                else
                    sb.Append("<pre><code>");

                for (int i = 0; i < block.CodeLines.Count; i++)
                {
                    if (i > 0) sb.Append('\n');          // 代码块内换行**保留**
                    sb.Append(Escape(block.CodeLines[i]));
                }
                sb.Append("</code></pre>\n");
                return sb.ToString();
            }

            case MarkdownDoc.BlockKind.Table:
                return RenderTable(block);

            case MarkdownDoc.BlockKind.Quote:
            {
                string inner = RenderInline(block.Spans);
                var sb = new StringBuilder();
                // 嵌套引用：Depth 层 <blockquote>
                for (int d = 0; d <= block.Depth; d++) sb.Append("<blockquote>");
                sb.Append("<p>").Append(inner).Append("</p>");
                for (int d = 0; d <= block.Depth; d++) sb.Append("</blockquote>");
                return sb.Append('\n').ToString();
            }

            case MarkdownDoc.BlockKind.Rule:
                return "<hr />\n";

            default:
                return "";
        }
    }

    private static void AppendListItem(StringBuilder sb, MarkdownDoc.Block block)
    {
        string tag = block.Ordinal > 0 ? "li" : "li";
        // 嵌套层级用 data-depth 记录（HTML 里靠嵌套 <ul>，但我们的块模型是扁平 + Depth，
        // 这里用属性表达，解析回块时直接读回来，round-trip 无损）。
        sb.Append('<').Append(tag).Append(" data-depth=\"").Append(block.Depth).Append('"');
        if (block.Ordinal > 0) sb.Append(" data-ordinal=\"").Append(block.Ordinal).Append('"');
        sb.Append('>').Append(RenderInline(block.Spans)).Append("</").Append(tag).Append(">\n");
    }

    private static string RenderTable(MarkdownDoc.Block table)
    {
        var sb = new StringBuilder();
        sb.Append("<table>\n<thead>\n<tr>");
        foreach (var cell in table.Header)
            sb.Append("<th>").Append(RenderInline(MarkdownDoc.ParseInline(cell))).Append("</th>");
        sb.Append("</tr>\n</thead>\n");

        if (table.Rows.Count > 0)
        {
            sb.Append("<tbody>\n");
            foreach (var row in table.Rows)
            {
                sb.Append("<tr>");
                foreach (var cell in row)
                    sb.Append("<td>").Append(RenderInline(MarkdownDoc.ParseInline(cell))).Append("</td>");
                sb.Append("</tr>\n");
            }
            sb.Append("</tbody>\n");
        }
        return sb.Append("</table>\n").ToString();
    }

    // ====================================================================
    // 四、完整 HTML 文档
    // ====================================================================

    /// <summary>HTML 文档的标题（教程文档的固定标题）。</summary>
    public const string DocumentTitle = "配置教程";

    /// <summary>
    /// 把「原始 Markdown」转成一份**完整、自洽的 HTML 文档字符串**。
    ///
    /// 这是「先把 Markdown 转义为 HTML 文件」这一步的**唯一入口** ——
    /// 产物带 <c>&lt;!DOCTYPE html&gt;</c>、<c>&lt;html lang="zh-CN"&gt;</c>、
    /// UTF-8 <c>charset</c> 与嵌入式样式表，是一个可以单独存盘、单独打开的 HTML 文件。
    /// <see cref="TutorialHtmlExporter"/> 会把它写到临时目录并交给默认浏览器打开。
    /// </summary>
    /// <param name="markdown">原始 Markdown 文本。</param>
    public static string RenderDocument(string? markdown)
    {
        var blocks = MarkdownDoc.Parse(markdown ?? "");
        return RenderDocumentFromBlocks(blocks);
    }

    /// <summary>由已解析的块生成完整 HTML 文档（供内部与测试复用，避免重复解析）。</summary>
    public static string RenderDocumentFromBlocks(IReadOnlyList<MarkdownDoc.Block>? blocks)
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html>\n");
        sb.Append("<html lang=\"zh-CN\">\n<head>\n");
        sb.Append("<meta charset=\"utf-8\" />\n");
        sb.Append("<meta name=\"generator\" content=\"Nps2FA\" />\n");
        sb.Append("<title>").Append(Escape(DocumentTitle)).Append("</title>\n");
        sb.Append(StyleSheet);
        sb.Append("</head>\n<body>\n");
        sb.Append(RenderBlocks(blocks));
        sb.Append("</body>\n</html>\n");
        return sb.ToString();
    }

    /// <summary>
    /// 嵌入式样式表。
    ///
    /// ⚠️ 插件窗口**不支持 CSS 渲染**（用 SkiaSharp 直接绘制），这张样式表只在用户
    /// 把导出的 HTML 拿到浏览器里看时生效 —— 属于「HTML 文件」这一中间产物的完整性问题，
    /// 不影响窗口内渲染结果。颜色与插件窗口的深色主题保持一致。
    ///
    /// ★ 字体用占位符 + 运行时替换，而不是直接插值 ★
    /// CSS 里满是花括号，写成 <c>$"…{…}…"</c> 就得把每一对都转义成 <c>{{</c>/<c>}}</c>，
    /// 极容易漏一处而编译不过（或者更糟：编译过了但样式被吃掉一半）。
    /// 留一个记号再 <c>Replace</c>，样式表可以保持原样的可读性。
    /// </summary>
    private const string FontToken = "/*@FONT@*/";

    private static readonly string StyleSheetTemplate =
        "<style>\n" +
        "  body { background: #1e1e1e; color: #e6e6e6; font-family: " + FontToken + "; font-size: 13px; line-height: 1.6; margin: 18px; }\n" +
        "  h1 { font-size: 20px; } h2 { font-size: 16.5px; } h3 { font-size: 14.5px; }\n" +
        "  code { color: #cee2ce; background: rgba(255,255,255,0.08); padding: 0 3px; }\n" +
        "  pre { background: rgba(255,255,255,0.06); padding: 8px 10px; overflow-x: auto; }\n" +
        "  table { border-collapse: collapse; } th, td { padding: 3px 8px; text-align: left; }\n" +
        "  th { background: rgba(255,255,255,0.12); } thead tr { border-bottom: 1px solid rgba(255,255,255,0.3); }\n" +
        "  blockquote { margin: 6px 0; padding-left: 10px; border-left: 3px solid rgba(255,255,255,0.4); color: #b4b4b4; }\n" +
        "  hr { border: none; border-top: 1px solid rgba(255,255,255,0.3); }\n" +
        "  a { color: #7fb2ff; }\n" +
        "</style>\n";

    /// <summary>
    /// 正文样式表（每次导出时现算，因为用户可能在插件运行期间换了宿主字体）。
    /// </summary>
    private static string StyleSheet => StyleSheetTemplate.Replace(FontToken, BodyFontStack());

    /// <summary>
    /// 正文字体栈：**优先用宿主设置里的自定义字体**。
    ///
    /// 用户的要求是「插件内所有文字统一使用宿主环境内设的自定义字体」——
    /// 教程页是插件产出的一页文字，自然也应当跟随（浏览器里能解析到就生效）。
    /// 字体名取自 <see cref="PluginFonts.UiFontName"/>，与插件窗口、灵动岛**同源**，
    /// 不会出现「窗口用的是 A、教程用的是 B」。
    /// 没设自定义字体、或名字取不到时退回「Microsoft YaHei」，再兜 <c>sans-serif</c>。
    /// </summary>
    private static string BodyFontStack()
    {
        const string fallback = "\"Microsoft YaHei\", sans-serif";
        try
        {
            if (!PluginFonts.UiUsesCustomFont) return fallback;

            // CSS 里含空格/非 ASCII 的字体名必须加引号；字体名里若真有双引号要剔掉，
            // 否则会把这条 font-family 声明提前闭合，后面的兜底字体全部失效。
            var name = PluginFonts.UiFontName.Replace("\"", "").Trim();
            if (name.Length == 0 || name[0] == '（') return fallback;   // 「（未知字体）」
            return $"\"{name}\", {fallback}";
        }
        catch
        {
            return fallback;
        }
    }
}
