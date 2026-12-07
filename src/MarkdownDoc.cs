using SkiaSharp;

namespace Nps2FA;

/// <summary>
/// 极简 Markdown 词法/语法解析 —— **纯逻辑、零绘制、零依赖**，可在验证工程里逐条断言。
///
/// ★ 来源 ★
/// 本文件与 <see cref="TutorialDoc"/> / <see cref="MarkdownHtml"/> / <see cref="TutorialHtmlExporter"/>
/// 一同来自本机 NpsPushBridge 插件，按「与那边保持同一实现方式」的要求原样沿用，
/// 只改了命名空间。实现逻辑未动。
///
/// ★ 为什么不用现成的 Markdown 库 ★
/// 1. 插件是**单文件交付**（不引用任何第三方 dll，连 SkiaSharp 都由宿主提供），
///    Markdig 之类的库会引入新的分发负担；
/// 2. 本仓库已有「解析类逻辑必须可被验证工程断言」的既定做法（见 <see cref="MarkdownHtml"/>），
///    保持一致。
///
/// ★ 解析分两趟 ★
/// 第一趟 <see cref="Parse"/>（或经 HTML 中转的 <see cref="ParseHtml"/>）把文本切成**块**
/// （标题 / 段落 / 列表项 / 代码块 / 表格 / 引用 / 分割线）；
/// 第二趟 <see cref="ParseInline"/> 把块内的文字切成**行内片段**（粗体 / 行内代码 / 链接）。
///
/// ★ 曾经的第三趟「折行」已移除（2026-09-21）★
/// 原先还有 <c>Layout</c>（块 → 按宽折行 → 可绘制行）服务于「插件窗口内分屏渲染教程」。
/// 教程已改为「导出 Markdown → 编译 HTML → 浏览器打开」，折行由浏览器负责，
/// 因此该趟连同 <c>Line</c> / <c>LineStyle</c> / <c>IMeasurer</c> / <c>Sizes</c> /
/// <c>Spacings</c> 等只为它存在的类型一并移除，避免留下无人调用的死代码。
/// 本类现在只负责「**文本 → 块 / 片段**」这一层语义解析。
///
/// ★ 覆盖范围 ★
/// 标题（<c>#</c>~<c>######</c>，含 Setext 下划线式）、无序/有序列表（含缩进嵌套）、
/// 围栏代码块（``` 与 ~~~）、表格（含对齐行）、引用（含嵌套 <c>&gt;</c>）、
/// 水平分割线（<c>---</c> / <c>***</c> / <c>___</c>）、行内粗体（<c>**x**</c>）与行内代码（<c>`x`</c>）。
/// 文本中的 HTML 标签**不做解释**（会被转义成实体当普通文字，见 <see cref="MarkdownHtml"/>）。
/// </summary>
internal static class MarkdownDoc
{
    // ====================================================================
    // 一、块模型
    // ====================================================================

    /// <summary>块的种类。绘制侧按这个类型决定字体大小、缩进与背景。</summary>
    public enum BlockKind
    {
        Heading,
        Paragraph,
        ListItem,
        CodeBlock,
        Table,
        Quote,
        Rule,
    }

    /// <summary>行内片段：一段相同样式的连续文字。</summary>
    public readonly struct Span
    {
        /// <summary>可见文字（**未转义的原文**；转义由 <see cref="MarkdownHtml.Escape"/> 负责）。</summary>
        public readonly string Text;

        public readonly bool Bold;
        public readonly bool Code;

        /// <summary>
        /// 链接地址（<c>[文字](地址)</c> 里的「地址」；自动链接 <c>&lt;https://…&gt;</c> 同）。
        ///
        /// ⚠️ 只有 <see cref="Text"/> 是**可见文字**，<see cref="Href"/> 是**目标地址** ——
        /// 链接渲染必须同时用到两者：HTML 里是 <c>&lt;a href="Href"&gt;Text&lt;/a&gt;</c>，
        /// 而**不是**把地址当文字画出来。非链接片段此字段为空串。
        /// </summary>
        public readonly string Href;

        public Span(string text, bool bold = false, bool code = false, string href = "")
        {
            Text = text;
            Bold = bold;
            Code = code;
            Href = href ?? "";
        }

        /// <summary>是否是链接片段。</summary>
        public bool IsLink => Href.Length > 0;

        public override string ToString() => IsLink
            ? $"[{Text}]({Href})"
            : $"{(Bold ? "**" : "")}{(Code ? "`" : "")}{Text}";
    }

    /// <summary>一个 Markdown 块。</summary>
    public sealed class Block
    {
        public BlockKind Kind;

        /// <summary>标题层级（1~6）；非标题为 0。</summary>
        public int Level;

        /// <summary>列表项缩进层级（0 起）；引用嵌套层级（0 起）。</summary>
        public int Depth;

        /// <summary>有序列表项的序号；无序为 0。</summary>
        public int Ordinal;

        /// <summary>正文内容（标题 / 段落 / 列表项 / 引用）：行内片段序列。</summary>
        public List<Span> Spans = new();

        /// <summary>代码块内容：**逐行原样保留**（不折行以外的任何加工）。</summary>
        public List<string> CodeLines = new();

        /// <summary>代码块语言标注（``` 后面的词）；无则空串。</summary>
        public string Language = "";

        /// <summary>表格表头单元格。</summary>
        public List<string> Header = new();

        /// <summary>表格数据行。</summary>
        public List<List<string>> Rows = new();

        /// <summary>
        /// 本块**是否在语义上紧接着上一块**（用于决定「要不要多留一点垂直间距」）。
        /// 同一个列表的相邻项、代码块的相邻行之间为 true。
        /// </summary>
        public bool Tight;
    }

    // ====================================================================
    // 二、第一趟：文本 → 块
    // ====================================================================

    /// <summary>
    /// 把 Markdown 文本解析成块序列。永不抛异常；任何无法识别的内容都退化为普通段落。
    /// </summary>
    public static List<Block> Parse(string text)
    {
        var blocks = new List<Block>();
        if (string.IsNullOrEmpty(text)) return blocks;

        var lines = SplitLines(text);
        int i = 0;

        while (i < lines.Count)
        {
            string line = lines[i];

            // ── 空行：块的天然分隔 ──
            if (line.Trim().Length == 0) { i++; continue; }

            // ── 围栏代码块 ``` / ~~~ ──
            if (TryFenceStart(line, out string fence, out string language))
            {
                i++;
                var code = new Block { Kind = BlockKind.CodeBlock, Language = language };
                while (i < lines.Count && !IsFenceEnd(lines[i], fence))
                {
                    code.CodeLines.Add(lines[i]);
                    i++;
                }
                if (i < lines.Count) i++; // 吃掉收尾围栏（缺失时也容忍，直接到文末）
                blocks.Add(code);
                continue;
            }

            // ── 水平分割线（必须在列表之前判断，否则 `---` 会被当成列表项）──
            if (IsRule(line))
            {
                blocks.Add(new Block { Kind = BlockKind.Rule });
                i++;
                continue;
            }

            // ── ATX 标题 # ~ ###### ──
            if (TryAtxHeading(line, out int level, out string headingText))
            {
                var h = new Block { Kind = BlockKind.Heading, Level = level };
                h.Spans.AddRange(ParseInline(headingText));
                blocks.Add(h);
                i++;
                continue;
            }

            // ── Setext 标题（下一行是 ===== 或 -----）──
            if (i + 1 < lines.Count && TrySetextUnderline(lines[i + 1], out int setextLevel))
            {
                var h = new Block { Kind = BlockKind.Heading, Level = setextLevel };
                h.Spans.AddRange(ParseInline(line.Trim()));
                blocks.Add(h);
                i += 2;
                continue;
            }

            // ── 表格：本行有 | 且下一行是分隔行 ──
            if (i + 1 < lines.Count && line.Contains('|') && IsTableDelimiter(lines[i + 1]))
            {
                var table = new Block { Kind = BlockKind.Table };
                table.Header = SplitTableRow(line);
                i += 2;
                while (i < lines.Count && lines[i].Trim().Length > 0 && lines[i].Contains('|'))
                {
                    table.Rows.Add(SplitTableRow(lines[i]));
                    i++;
                }
                blocks.Add(table);
                continue;
            }

            // ── 引用（> 开头，含嵌套 / 空行中断）──
            if (TryQuoteStart(line, out _))
            {
                var quote = new Block { Kind = BlockKind.Quote };
                var quoteLines = new List<string>();
                int depth = 0;
                while (i < lines.Count && TryQuoteStart(lines[i], out string body))
                {
                    depth = Math.Max(depth, CountQuoteDepth(lines[i]));
                    quoteLines.Add(body);
                    i++;
                }
                quote.Depth = Math.Max(0, depth - 1);
                // 引用内部按普通段落处理：合并连续行（Markdown 的软换行），保留空行分段
                AppendQuoteSpans(quote, quoteLines);
                blocks.Add(quote);
                continue;
            }

            // ── 列表项（无序 / 有序，含缩进嵌套；连续的项归入各自独立的 Block）──
            if (TryListItem(line, out int listDepth, out int ordinal, out string itemText))
            {
                var item = new Block
                {
                    Kind = BlockKind.ListItem,
                    Depth = listDepth,
                    Ordinal = ordinal,
                };
                item.Spans.AddRange(ParseInline(itemText));

                // 紧接在上一块之后且上一块也是列表项 → 视为同一列表的连续项
                item.Tight = blocks.Count > 0 && blocks[^1].Kind == BlockKind.ListItem;

                // 续行（列表项内的软换行，缩进 ≥ 2 且不是新的列表项 / 其他块起始）
                var extra = new List<string>();
                int j = i + 1;
                while (j < lines.Count && IsListContinuation(lines[j]))
                {
                    extra.Add(lines[j].Trim());
                    j++;
                }
                if (extra.Count > 0)
                {
                    item.Spans.Add(new Span(" "));
                    foreach (var e in extra)
                    {
                        item.Spans.AddRange(ParseInline(e));
                    }
                }

                blocks.Add(item);
                i = j;
                continue;
            }

            // ── 普通段落：吃掉连续的普通行（软换行合并为一个空格）──
            {
                var para = new Block { Kind = BlockKind.Paragraph };
                var buffer = new List<string> { line.Trim() };
                int j = i + 1;
                while (j < lines.Count && IsParagraphContinuation(lines[j]))
                {
                    buffer.Add(lines[j].Trim());
                    j++;
                }
                for (int k = 0; k < buffer.Count; k++)
                {
                    if (k > 0) para.Spans.Add(new Span(" "));
                    para.Spans.AddRange(ParseInline(buffer[k]));
                }
                blocks.Add(para);
                i = j;
                continue;
            }
        }

        return blocks;
    }

    // ====================================================================
    // 二·五、经 HTML 中转：Markdown → 转义 HTML → 块
    //
    // ★ 这是教程导出的**实际入口** ★
    // 教程不再消费 Markdown 的直解结果，而是先把 Markdown 转义成一份完整的
    // HTML 文档（见 MarkdownHtml.RenderDocument），再解析这份 HTML 得到块 / 片段。
    // 这样「HTML 文件」就是唯一中间产物 —— 它会被落盘、被浏览器打开，
    // 因此「转义是否正确」可以在插件之外被独立核对。
    // ====================================================================

    /// <summary>
    /// **Markdown 文本 → 转义后的 HTML 文档文本**（「先把 Markdown 转义为 HTML 文件」这一步）。
    /// </summary>
    public static string ToHtml(string? markdown) => MarkdownHtml.RenderDocument(markdown);

    /// <summary>
    /// **从 HTML 文档解析出块序列**（渲染链路的中间产物 → 块）。
    ///
    /// 只识别 <see cref="MarkdownHtml"/> 自己生成的那些标签（语法封闭可控，不需要容错 HTML5 解析）：
    /// <c>h1~h3</c>、<c>p</c>、<c>ul/ol/li</c>、<c>pre&gt;code</c>、<c>table/thead/tbody/tr/th/td</c>、
    /// <c>blockquote</c>、<c>hr</c>、<c>strong</c>、<c>code</c>。
    /// 任何无法识别的标签都**当普通文本**处理，永不抛异常。
    /// </summary>
    public static List<Block> ParseHtml(string? html)
    {
        var blocks = new List<Block>();
        if (string.IsNullOrEmpty(html)) return blocks;

        // ★ 只消费 <body> 里的内容 ★
        // 完整 HTML 文档的 head 里有 <title>/<style>/<meta>，它们**不是渲染内容**；
        // 与其逐个标签去跳过（漏掉任何一个都会让 `<html lang="zh-CN">` 的属性被当成正文），
        // 不如直接切出 body 区间 —— 干净且不会随 head 里新增标签而退化。
        // 没有 body 时（片段输入）原样处理，便于单测直接喂 <p>x</p>。
        string content = html;
        int bodyOpen = IndexOfTag(html, "<body");
        if (bodyOpen >= 0)
        {
            int bodyGt = html.IndexOf('>', bodyOpen);
            int bodyClose = html.IndexOf("</body>", bodyGt < 0 ? bodyOpen : bodyGt, StringComparison.OrdinalIgnoreCase);
            if (bodyGt >= 0)
            {
                content = bodyClose < 0
                    ? html[(bodyGt + 1)..]
                    : html[(bodyGt + 1)..bodyClose];
            }
        }

        int i = 0;
        int guard = 0;   // 兜底：防止任何意外导致的死循环
        while (i < content.Length && guard++ < 200000)
        {
            // 跳过空白
            if (char.IsWhiteSpace(content[i])) { i++; continue; }

            // 游离文本（理论上不该出现）→ 当成段落吃掉
            if (content[i] != '<')
            {
                int next = content.IndexOf('<', i);
                if (next < 0) break;
                string loose = content[i..next].Trim();
                if (loose.Length > 0)
                    blocks.Add(new Block { Kind = BlockKind.Paragraph, Spans = ParseInlineHtml(loose) });
                i = next;
                continue;
            }

            // ── 标题 ──
            if (TryReadHeading(content, i, out int level, out string hInner, out int hEnd))
            {
                var h = new Block { Kind = BlockKind.Heading, Level = level };
                h.Spans.AddRange(ParseInlineHtml(hInner));
                blocks.Add(h);
                i = hEnd;
                continue;
            }

            // ── 分割线 ──
            if (SkipTo(content, i, "<hr", out int afterHr)) { blocks.Add(new Block { Kind = BlockKind.Rule }); i = afterHr; continue; }

            // ── 代码块 <pre><code …>…</code></pre> ──
            if (TryReadPre(content, i, out List<string> codeLines, out string lang, out int preEnd))
            {
                var code = new Block { Kind = BlockKind.CodeBlock, Language = lang, CodeLines = codeLines };
                code.Tight = blocks.Count > 0 && blocks[^1].Kind == BlockKind.CodeBlock;
                blocks.Add(code);
                i = preEnd;
                continue;
            }

            // ── 表格 ──
            if (TryReadTable(content, i, out Block? table, out int tableEnd))
            {
                blocks.Add(table!);
                i = tableEnd;
                continue;
            }

            // ── 引用 ──
            if (TryReadQuote(content, i, out int quoteDepth, out string quoteInner, out int quoteEnd))
            {
                var q = new Block { Kind = BlockKind.Quote, Depth = quoteDepth };
                q.Spans.AddRange(ParseInlineHtml(quoteInner));
                blocks.Add(q);
                i = quoteEnd;
                continue;
            }

            // ── 列表 <ul>/<ol> ──
            if (TryReadList(content, i, out List<Block> items, out int listEnd))
            {
                foreach (var item in items)
                {
                    // 与上一块同为列表项时收紧间距
                    item.Tight = blocks.Count > 0 && blocks[^1].Kind == BlockKind.ListItem;
                    blocks.Add(item);
                }
                i = listEnd;
                continue;
            }

            // ── 段落 ──
            if (TryReadTag(content, i, "p", out string pInner, out int pEnd))
            {
                var p = new Block { Kind = BlockKind.Paragraph };
                p.Spans.AddRange(ParseInlineHtml(pInner));
                blocks.Add(p);
                i = pEnd;
                continue;
            }

            // ── 闭合标签 / 未知标签：跳过 ──
            i++;
        }

        return blocks;
    }

    /// <summary>
    /// **Markdown → 转义 HTML → 块** 的便捷入口（渲染链路实际使用的那个）。
    /// </summary>
    public static List<Block> ParseMarkdownViaHtml(string? markdown) => ParseHtml(ToHtml(markdown));

    /// <summary>解析**已转义的 HTML 行内片段**（<c>strong</c> / <c>code</c> / 实体）。</summary>
    public static List<Span> ParseInlineHtml(string? html)
    {
        var spans = new List<Span>();
        if (string.IsNullOrEmpty(html)) return spans;

        var sb = new System.Text.StringBuilder();
        int i = 0;
        int guard = 0;

        void Flush(bool bold = false, bool code = false)
        {
            if (sb.Length == 0) return;
            spans.Add(new Span(UnescapeHtml(sb.ToString()), bold, code));
            sb.Clear();
        }

        while (i < html.Length && guard++ < 200000)
        {
            if (html[i] == '<')
            {
                // <strong>…</strong>
                if (TryReadTag(html, i, "strong", out string strongInner, out int strongEnd))
                {
                    Flush();
                    spans.Add(new Span(UnescapeHtml(StripTagsToText(strongInner)), bold: true));
                    i = strongEnd;
                    continue;
                }
                // <code>…</code>
                if (TryReadTag(html, i, "code", out string codeInner, out int codeEnd))
                {
                    Flush();
                    spans.Add(new Span(UnescapeHtml(StripTagsToText(codeInner)), code: true));
                    i = codeEnd;
                    continue;
                }
                // <a href="…">…</a>
                if (TryReadAnchor(html, i, out string href, out string label, out int aEnd))
                {
                    Flush();
                    spans.Add(new Span(UnescapeHtml(StripTagsToText(label)), href: href));
                    i = aEnd;
                    continue;
                }
                // <br /> → 空格（HTML 里的显式换行在窗口里按空格处理）
                if (SkipTo(html, i, "<br", out int afterBr)) { sb.Append(' '); i = afterBr; continue; }

                // 其它未知标签：跳过整个标签
                int gt = html.IndexOf('>', i);
                if (gt < 0) break;
                i = gt + 1;
                continue;
            }

            sb.Append(html[i]);
            i++;
        }

        Flush();
        return spans;
    }

    /// <summary>把 HTML 实体解回转义前的字符（<c>Escape</c> 的逆运算）。</summary>
    public static string UnescapeHtml(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (!text.Contains('&')) return text;

        // ⚠️ &amp; 必须**最后**替换（与转义时相反）—— 否则 `&amp;lt;` 会被先解成 `&lt;`
        // 再解成 `<`，而它本应还原为字面量 `&lt;`。
        return text
            .Replace("&lt;", "<")
            .Replace("&gt;", ">")
            .Replace("&quot;", "\"")
            .Replace("&#39;", "'")
            .Replace("&amp;", "&");
    }

    /// <summary>去掉一段 HTML 里的所有标签，只留文字（用于 <c>strong</c>/<c>code</c> 嵌套时的取值）。</summary>
    private static string StripTagsToText(string html)
    {
        if (html.IndexOf('<') < 0) return html;

        var sb = new System.Text.StringBuilder(html.Length);
        bool inTag = false;
        foreach (char c in html)
        {
            if (c == '<') { inTag = true; continue; }
            if (c == '>') { inTag = false; continue; }
            if (!inTag) sb.Append(c);
        }
        return sb.ToString();
    }

    // ── HTML 读取小工具 ──────────────────────────────────────────────

    /// <summary>若 <paramref name="html"/> 在 <paramref name="at"/> 处正好是 <paramref name="prefix"/>，跳过到该标签结束。</summary>
    private static bool SkipTo(string html, int at, string prefix, out int after)
    {
        after = at;
        if (!StartsAt(html, at, prefix)) return false;
        int gt = html.IndexOf('>', at);
        after = gt < 0 ? html.Length : gt + 1;
        return true;
    }

    /// <summary>
    /// 查找某个**开标签**（形如 <c>&lt;body</c>）的位置，忽略大小写。
    ///
    /// ⚠️ 不能直接用 <c>string.IndexOf(..., StringComparison.OrdinalIgnoreCase)</c>：
    /// 那会把 <c>&lt;bodyguard</c> 也匹配成 <c>&lt;body</c>，
    /// 所以这里额外要求标签名后面必须跟空白 / <c>&gt;</c> / <c>/</c>。
    /// </summary>
    private static int IndexOfTag(string html, string tagPrefix)
    {
        int scan = 0;
        int guard = 0;
        while (scan < html.Length && guard++ < 200000)
        {
            int at = html.IndexOf(tagPrefix, scan, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return -1;

            int afterName = at + tagPrefix.Length;
            if (afterName >= html.Length) return -1;

            char c = html[afterName];
            if (c == '>' || c == '/' || char.IsWhiteSpace(c)) return at;

            scan = afterName;   // 是 <bodyguard> 这类同前缀标签 → 继续往后找
        }
        return -1;
    }

    private static bool StartsAt(string html, int at, string prefix)
        => at + prefix.Length <= html.Length
           && string.Compare(html, at, prefix, 0, prefix.Length, StringComparison.OrdinalIgnoreCase) == 0;

    /// <summary>读取 <c>&lt;h1&gt;…&lt;/h1&gt;</c>。</summary>
    private static bool TryReadHeading(string html, int at, out int level, out string inner, out int end)
    {
        level = 0; inner = ""; end = at;
        if (at + 3 > html.Length || html[at] != '<') return false;

        char d = html[at + 1];
        if (d != 'h' && d != 'H') return false;
        char n = html[at + 2];
        if (n < '1' || n > '6') return false;
        if (at + 3 >= html.Length || html[at + 3] != '>') return false;

        int lvl = n - '0';
        string close = $"</h{lvl}>";
        int closeAt = html.IndexOf(close, at + 4, StringComparison.OrdinalIgnoreCase);
        if (closeAt < 0) return false;

        level = lvl;
        inner = html[(at + 4)..closeAt];
        end = closeAt + close.Length;
        return true;
    }

    /// <summary>
    /// 读取通用标签 <c>&lt;tag&gt;…&lt;/tag&gt;</c>（tag 无属性）。
    /// </summary>
    private static bool TryReadTag(string html, int at, string tag, out string inner, out int end)
    {
        inner = ""; end = at;
        if (!StartsAtTag(html, at, tag)) return false;

        int gt = html.IndexOf('>', at);
        if (gt < 0) return false;

        string close = "</" + tag + ">";
        int closeAt = html.IndexOf(close, gt + 1, StringComparison.OrdinalIgnoreCase);
        if (closeAt < 0) return false;

        inner = html[(gt + 1)..closeAt];
        end = closeAt + close.Length;
        return true;
    }

    /// <summary>
    /// 在 <paramref name="at"/> 处是否正好是标签 <paramref name="tag"/> 的开标签，且标签名**到此结束**。
    ///
    /// ⚠️ 必须查「标签名边界」，否则 <c>&lt;p</c> 会匹配上 <c>&lt;pre&gt;</c>、
    /// <c>&lt;h1</c> 会匹配上 <c>&lt;h10</c> —— 然后去找 <c>&lt;/p&gt;</c> 就会把后面
    /// 一整段内容全部吞掉（曾导致「段落吞掉代码块」的实测缺陷）。
    /// </summary>
    private static bool StartsAtTag(string html, int at, string tag)
    {
        string prefix = "<" + tag;
        if (!StartsAt(html, at, prefix)) return false;

        int after = at + prefix.Length;
        if (after >= html.Length) return false;

        char c = html[after];
        return c == '>' || c == '/' || char.IsWhiteSpace(c);
    }

    /// <summary>读取 <c>&lt;a href="…"&gt;…&lt;/a&gt;</c>。</summary>
    private static bool TryReadAnchor(string html, int at, out string href, out string label, out int end)
    {
        href = ""; label = ""; end = at;
        if (!StartsAt(html, at, "<a ")) return false;

        int gt = html.IndexOf('>', at);
        if (gt < 0) return false;

        string attrPart = html[(at + 2)..gt];
        int h = attrPart.IndexOf("href=", StringComparison.OrdinalIgnoreCase);
        if (h < 0) return false;

        int q1 = attrPart.IndexOf('"', h);
        if (q1 < 0) return false;
        int q2 = attrPart.IndexOf('"', q1 + 1);
        if (q2 < 0) return false;

        string close = "</a>";
        int closeAt = html.IndexOf(close, gt + 1, StringComparison.OrdinalIgnoreCase);
        if (closeAt < 0) return false;

        href = UnescapeHtml(attrPart[(q1 + 1)..q2]);
        label = html[(gt + 1)..closeAt];
        end = closeAt + close.Length;
        return true;
    }

    /// <summary>读取 <c>&lt;pre&gt;&lt;code …&gt;…&lt;/code&gt;&lt;/pre&gt;</c>（换行**保留**）。</summary>
    private static bool TryReadPre(string html, int at, out List<string> lines, out string language, out int end)
    {
        lines = new List<string>(); language = ""; end = at;
        if (!StartsAtTag(html, at, "pre")) return false;

        int gtPre = html.IndexOf('>', at);
        if (gtPre < 0) return false;

        int codeAt = FindOpenTag(html, "code", gtPre);
        if (codeAt < 0) return false;
        int gtCode = html.IndexOf('>', codeAt);
        if (gtCode < 0) return false;

        // 语言标注 class="language-xxx"
        string attr = html[codeAt..gtCode];
        int lp = attr.IndexOf("language-", StringComparison.OrdinalIgnoreCase);
        if (lp >= 0)
        {
            int s = lp + "language-".Length;
            int e = s;
            while (e < attr.Length && attr[e] != '"' && attr[e] != ' ') e++;
            language = attr[s..e];
        }

        int codeClose = html.IndexOf("</code>", gtCode, StringComparison.OrdinalIgnoreCase);
        if (codeClose < 0) return false;

        string body = html[(gtCode + 1)..codeClose];
        // 代码块内的换行必须**逐行还原**（这是「换行处理正确」的关键：代码块不折叠换行）
        foreach (var line in body.Split('\n'))
            lines.Add(UnescapeHtml(line.TrimEnd('\r')));

        // 收尾 </pre>
        int preClose = html.IndexOf("</pre>", codeClose, StringComparison.OrdinalIgnoreCase);
        end = preClose < 0 ? codeClose + "</code>".Length : preClose + "</pre>".Length;
        return true;
    }

    /// <summary>读取 <c>&lt;ul&gt;/&lt;ol&gt;</c>，产出 <c>li</c> 块序列。</summary>
    private static bool TryReadList(string html, int at, out List<Block> items, out int end)
    {
        items = new List<Block>(); end = at;

        bool ordered;
        string openTag;
        if (StartsAtTag(html, at, "ul")) { ordered = false; openTag = "</ul>"; }
        else if (StartsAtTag(html, at, "ol")) { ordered = true; openTag = "</ol>"; }
        else return false;

        int gt = html.IndexOf('>', at);
        if (gt < 0) return false;

        int listClose = html.IndexOf(openTag, gt, StringComparison.OrdinalIgnoreCase);
        if (listClose < 0) return false;

        string body = html[(gt + 1)..listClose];
        int liAt = 0;
        int ordinal = 1;
        int guard = 0;

        while (liAt < body.Length && guard++ < 20000)
        {
            int liOpen = FindOpenTag(body, "li", liAt);
            if (liOpen < 0) break;
            int liGt = body.IndexOf('>', liOpen);
            if (liGt < 0) break;
            int liClose = body.IndexOf("</li>", liGt, StringComparison.OrdinalIgnoreCase);
            if (liClose < 0) break;

            string attrs = body[liOpen..liGt];
            string inner = body[(liGt + 1)..liClose];

            var item = new Block { Kind = BlockKind.ListItem };
            item.Depth = ReadIntAttr(attrs, "data-depth", 0);
            item.Ordinal = ReadIntAttr(attrs, "data-ordinal", ordered ? ordinal : 0);
            item.Spans.AddRange(ParseInlineHtml(inner));
            items.Add(item);

            ordinal++;
            liAt = liClose + "</li>".Length;
        }

        end = listClose + openTag.Length;
        return true;
    }

    /// <summary>读取 <c>&lt;blockquote&gt;</c>（含嵌套）。</summary>
    private static bool TryReadQuote(string html, int at, out int depth, out string inner, out int end)
    {
        depth = 0; inner = ""; end = at;
        if (!StartsAtTag(html, at, "blockquote")) return false;

        int scan = at;
        int opened = 0;
        while (SkipTo(html, scan, "<blockquote", out int next))
        {
            opened++;
            scan = next;
            if (opened > 16) break;   // 防御性上限
        }
        if (opened == 0) return false;

        string close = "</blockquote>";
        int closeAt = html.IndexOf(close, scan, StringComparison.OrdinalIgnoreCase);
        if (closeAt < 0) return false;

        // 逐层剥掉闭合标签
        int endScan = closeAt;
        for (int d = 0; d < opened; d++)
        {
            int c = html.IndexOf(close, endScan, StringComparison.OrdinalIgnoreCase);
            if (c < 0) break;
            endScan = c + close.Length;
        }

        inner = html[scan..closeAt];
        depth = opened - 1;
        end = endScan;
        return true;
    }

    /// <summary>读取 <c>&lt;table&gt;</c>。</summary>
    private static bool TryReadTable(string html, int at, out Block? table, out int end)
    {
        table = null; end = at;
        if (!StartsAtTag(html, at, "table")) return false;

        int tableClose = html.IndexOf("</table>", at, StringComparison.OrdinalIgnoreCase);
        if (tableClose < 0) return false;

        string body = html[at..tableClose];
        var t = new Block { Kind = BlockKind.Table };

        t.Header = ReadTableRow(body, "th", 0);
        t.Rows = new List<List<string>>();
        int scan = 0;
        int guard = 0;
        while (guard++ < 20000)
        {
            int tr = FindOpenTag(body, "tr", scan);
            if (tr < 0) break;
            int trClose = body.IndexOf("</tr>", tr, StringComparison.OrdinalIgnoreCase);
            if (trClose < 0) break;
            string rowHtml = body[tr..trClose];
            if (FindOpenTag(rowHtml, "th", 0) < 0)
                t.Rows.Add(ReadTableRow(rowHtml, "td", 0));
            scan = trClose + "</tr>".Length;
        }

        table = t;
        end = tableClose + "</table>".Length;
        return true;
    }

    /// <summary>读取一行表格里的所有单元格（<c>th</c> 或 <c>td</c>）。</summary>
    private static List<string> ReadTableRow(string html, string cellTag, int from)
    {
        var cells = new List<string>();
        string close = "</" + cellTag + ">";

        int scan = from;
        int guard = 0;
        while (scan < html.Length && guard++ < 20000)
        {
            // ⚠️ 必须做标签名边界检查：`<th` 会匹配上 `<thead>`、`<td` 会匹配上 `<tdead>`，
            // 否则取到的「单元格内容」实际是从 <thead> 到第一个 </th> 之间的脏文本。
            int o = FindOpenTag(html, cellTag, scan);
            if (o < 0) break;
            int gt = html.IndexOf('>', o);
            if (gt < 0) break;
            int c = html.IndexOf(close, gt, StringComparison.OrdinalIgnoreCase);
            if (c < 0) break;
            cells.Add(html[(gt + 1)..c]);
            scan = c + close.Length;
        }
        return cells;
    }

    /// <summary>查找某个开标签（带标签名边界），忽略大小写。</summary>
    private static int FindOpenTag(string html, string tag, int from)
    {
        string prefix = "<" + tag;
        int scan = from;
        int guard = 0;
        while (scan < html.Length && guard++ < 200000)
        {
            int at = html.IndexOf(prefix, scan, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return -1;

            int after = at + prefix.Length;
            if (after >= html.Length) return -1;

            char c = html[after];
            if (c == '>' || c == '/' || char.IsWhiteSpace(c)) return at;

            scan = after;
        }
        return -1;
    }

    private static int ReadIntAttr(string attrs, string name, int fallback)
    {
        int p = attrs.IndexOf(name + "=", StringComparison.OrdinalIgnoreCase);
        if (p < 0) return fallback;

        int q1 = attrs.IndexOf('"', p);
        if (q1 < 0) return fallback;
        int q2 = attrs.IndexOf('"', q1 + 1);
        if (q2 < 0) return fallback;

        return int.TryParse(attrs[(q1 + 1)..q2], out int v) ? v : fallback;
    }

    /// <summary>
    /// 把一段文字切成「折行的最小单位」：ASCII 单词整体不拆开，中日韩字符逐字可断。
    ///
    /// 这条规则最初服务于面板内的折行渲染；折行虽已移除（教程改由浏览器呈现），
    /// 但「按词/字切分」本身是通用的文本处理能力，且验证工程对它有断言，故保留。
    /// </summary>
    public static IEnumerable<string> SplitChunks(string text)
    {
        if (string.IsNullOrEmpty(text)) yield break;

        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];

            // 空格：单独成块（可被丢弃 / 作为断点）
            if (c == ' ')
            {
                int s = i;
                while (i < text.Length && text[i] == ' ') i++;
                yield return text[s..i];
                continue;
            }

            // ASCII 单词 / 数字 / 路径类：连续非中日韩、非空白视为一个整体
            if (IsWordChar(c))
            {
                int s = i;
                while (i < text.Length && IsWordChar(text[i])) i++;
                yield return text[s..i];
                continue;
            }

            // 其余（CJK、标点）逐字符成块
            yield return text.Substring(i, 1);
            i++;
        }
    }

    /// <summary>可否作为「不可拆分单词」的一部分：ASCII 字母数字与常见路径/代码字符。</summary>
    private static bool IsWordChar(char c)
    {
        if (c >= 'a' && c <= 'z') return true;
        if (c >= 'A' && c <= 'Z') return true;
        if (c >= '0' && c <= '9') return true;
        return c is '_' or '-' or '.' or '/' or '\\' or ':' or '@' or '%' or '=' or '&' or '?' or '#'
            or '+' or '~' or '$' or '\'' or '"' or '<' or '>' or '[' or ']' or '{' or '}' or '(' or ')'
            or '|' or '*' or ',' or ';' or '!' or '^';
    }


    // ====================================================================
    // 四、行内解析
    // ====================================================================

    /// <summary>
    /// 解析行内格式：<c>**粗体**</c>、<c>`行内代码`</c>、<c>[文字](地址)</c> 链接、
    /// <c>&lt;https://…&gt;</c> 自动链接，以及 <c>*斜体*</c>（按普通文字处理）。
    /// 未闭合的标记**原样保留**（宁可显示两个星号，也不要把用户内容吃掉）。
    ///
    /// ★ 产出的片段是**语义化**的，不含任何 HTML ★
    /// 粗体是「Bold 标记」、代码是「Code 标记」、链接是「Text + Href 两个字段」。
    /// 把它变成 HTML（转义 + 拼标签）是 <see cref="MarkdownHtml.RenderInline(IReadOnlyList{Span}, bool)"/>
    /// 的职责 —— 这样「语法解析」与「HTML 转义」分开，任一侧都能被独立断言。
    /// </summary>
    public static List<Span> ParseInline(string text)
    {
        var spans = new List<Span>();
        if (string.IsNullOrEmpty(text)) return spans;

        var sb = new System.Text.StringBuilder();
        int i = 0;

        void Flush(bool bold = false, bool code = false)
        {
            if (sb.Length == 0) return;
            spans.Add(new Span(sb.ToString(), bold, code));
            sb.Clear();
        }

        while (i < text.Length)
        {
            char c = text[i];

            // 转义：\* \` \_ \| 等 → 原样输出该字符
            if (c == '\\' && i + 1 < text.Length)
            {
                sb.Append(text[i + 1]);
                i += 2;
                continue;
            }

            // 行内代码 `...`（**优先级最高**：代码里的一切都是字面量，不解析链接/粗体）
            if (c == '`')
            {
                int end = text.IndexOf('`', i + 1);
                if (end > i + 1)
                {
                    Flush();
                    spans.Add(new Span(text[(i + 1)..end], code: true));
                    i = end + 1;
                    continue;
                }
                // 未闭合：当普通字符
                sb.Append(c);
                i++;
                continue;
            }

            // 链接 [文字](地址) —— 必须在粗体之前判断：`[**x**](u)` 是链接而非粗体
            if (c == '[' && TryParseLink(text, i, out int linkEnd, out string linkText, out string linkHref))
            {
                Flush();
                // ⚠️ 链接文字内部仍可能有 `行内代码` —— 递归解析，但不再嵌套链接
                foreach (var inner in ParseInline(linkText))
                    spans.Add(inner.IsLink ? inner : new Span(inner.Text, inner.Bold, inner.Code, linkHref));

                i = linkEnd;
                continue;
            }

            // 自动链接 <https://…>（尖括号形式；两个尖括号都在才算，避免把 `<电脑IP>` 误判）
            if (c == '<' && TryParseAutolink(text, i, out int autoEnd, out string autoHref))
            {
                Flush();
                spans.Add(new Span(autoHref, href: autoHref));
                i = autoEnd;
                continue;
            }

            // 粗体 **...**
            if (c == '*' && i + 1 < text.Length && text[i + 1] == '*')
            {
                int end = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    Flush();
                    spans.Add(new Span(text[(i + 2)..end], bold: true));
                    i = end + 2;
                    continue;
                }
                sb.Append("**");
                i += 2;
                continue;
            }

            sb.Append(c);
            i++;
        }

        Flush();
        return spans;
    }

    /// <summary>
    /// 尝试在 <paramref name="start"/> 处解析 <c>[文字](地址)</c>。
    ///
    /// 严格性要求：中括号与小括号都**必须闭合**，且地址非空 ——
    /// 否则一律**原样保留**（教程里 `[＋最近来源]` 这种界面按钮描述必须原样显示，
    /// 不能被误当成未闭合链接而吃掉方括号）。
    /// </summary>
    private static bool TryParseLink(string text, int start, out int end, out string label, out string href)
    {
        end = start; label = ""; href = "";

        int closeBracket = text.IndexOf(']', start + 1);
        if (closeBracket < 0) return false;
        if (closeBracket + 1 >= text.Length || text[closeBracket + 1] != '(') return false;

        int closeParen = text.IndexOf(')', closeBracket + 2);
        if (closeParen < 0) return false;

        string text0 = text[(start + 1)..closeBracket];            // 可见文字
        string addr = text[(closeBracket + 2)..closeParen].Trim(); // 目标地址

        if (text0.Length == 0 || addr.Length == 0) return false;
        // 地址里出现空格 / 中括号说明这不是一个像样的链接（如 `[a] (说明文字)`）
        if (addr.Contains(' ') || addr.Contains('[')) return false;

        end = closeParen + 1;
        label = text0;
        href = addr;
        return true;
    }

    /// <summary>
    /// 尝试在 <paramref name="start"/> 处解析自动链接 <c>&lt;scheme:…&gt;</c>。
    /// 只认 <c>http</c> / <c>https</c> / <c>mailto</c> 三种 scheme，
    /// 因此 `<NPS 安装目录>`、`<电脑IP>` 这类占位符**不会**被误当成链接。
    /// </summary>
    private static bool TryParseAutolink(string text, int start, out int end, out string href)
    {
        end = start; href = "";

        int close = text.IndexOf('>', start + 1);
        if (close < 0) return false;

        string inner = text[(start + 1)..close];
        if (!MarkdownHtml.IsLinkable(inner)) return false;

        end = close + 1;
        href = inner;
        return true;
    }

    // ====================================================================
    // 五、构词小工具
    // ====================================================================

    /// <summary>按行切分，同时把 \r\n 归一为 \n（文件可能是任意换行风格）。</summary>
    public static List<string> SplitLines(string text)
    {
        var result = new List<string>();
        if (text == null) return result;

        // 去掉 BOM（有些编辑器会给 UTF-8 文件加 BOM，否则首个 `#` 前面会多一个不可见字符）
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];

        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n') continue;
            int end = i;
            if (end > start && text[end - 1] == '\r') end--;
            result.Add(text[start..end]);
            start = i + 1;
        }

        // 末尾残留：只有在「最后一个字符不是换行」时才是真正的一行。
        // 若文本以换行结尾（"…\n"），start == Length，不该再补一个空行。
        if (start < text.Length) result.Add(text[start..]);
        return result;
    }

    private static bool TryFenceStart(string line, out string fence, out string language)
    {
        fence = ""; language = "";
        string t = line.TrimStart();
        if (t.Length < 3) return false;

        char marker = t[0];
        if (marker != '`' && marker != '~') return false;

        int n = 0;
        while (n < t.Length && t[n] == marker) n++;
        if (n < 3) return false;

        fence = t[..n];
        language = t[n..].Trim();
        return true;
    }

    private static bool IsFenceEnd(string line, string fence)
    {
        string t = line.Trim();
        if (t.Length < fence.Length) return false;
        char marker = fence[0];
        int n = 0;
        while (n < t.Length && t[n] == marker) n++;
        return n >= fence.Length && t[n..].Trim().Length == 0;
    }

    /// <summary>水平分割线：同一字符（- * _）出现 ≥ 3 次，且只含该字符与空白。</summary>
    public static bool IsRule(string line)
    {
        string t = line.Trim();
        if (t.Length < 3) return false;

        char marker = t[0];
        if (marker != '-' && marker != '*' && marker != '_') return false;

        int count = 0;
        foreach (char c in t)
        {
            if (c == marker) count++;
            else if (c != ' ' && c != '\t') return false;
        }
        return count >= 3;
    }

    private static bool TryAtxHeading(string line, out int level, out string text)
    {
        level = 0; text = "";
        string t = line.TrimStart();
        if (t.Length == 0 || t[0] != '#') return false;

        int n = 0;
        while (n < t.Length && t[n] == '#') n++;
        if (n > 6) return false;
        // `#` 后面必须是空白或行尾，否则 `#tag` 会被误判为标题
        if (n < t.Length && t[n] != ' ' && t[n] != '\t') return false;

        level = n;
        text = t[n..].Trim();
        // 去掉可选的收尾井号：`## 标题 ##`
        int end = text.Length;
        while (end > 0 && text[end - 1] == '#') end--;
        if (end < text.Length && (end == 0 || text[end - 1] == ' ')) text = text[..end].TrimEnd();
        return true;
    }

    private static bool TrySetextUnderline(string line, out int level)
    {
        level = 0;
        string t = line.Trim();
        if (t.Length == 0) return false;

        char marker = t[0];
        if (marker != '=' && marker != '-') return false;

        foreach (char c in t) if (c != marker) return false;

        // `---` 同时是分割线。按 Markdown 规范，Setext 需要它前面是**普通文字行**，
        // 而调用方已确保这一点（只在「上行非空且非块起始」时才走到这里），
        // 因此这里加一条：`-` 至少 2 个才算 Setext，单个 `-` 太容易与分割线混淆。
        if (marker == '-' && t.Length < 2) return false;

        level = marker == '=' ? 1 : 2;
        return true;
    }

    private static bool TryQuoteStart(string line, out string body)
    {
        body = "";
        string t = line.TrimStart();
        if (t.Length == 0 || t[0] != '>') return false;

        int i = 0;
        while (i < t.Length && t[i] == '>')
        {
            i++;
            if (i < t.Length && t[i] == ' ') i++;
        }
        body = t[i..];
        return true;
    }

    private static int CountQuoteDepth(string line)
    {
        string t = line.TrimStart();
        int depth = 0;
        int i = 0;
        while (i < t.Length && t[i] == '>')
        {
            depth++;
            i++;
            if (i < t.Length && t[i] == ' ') i++;
        }
        return depth;
    }

    /// <summary>引用的正文：空行分段，非空行合并（与段落同一策略）。</summary>
    private static void AppendQuoteSpans(Block quote, List<string> quoteLines)
    {
        bool first = true;
        foreach (var raw in quoteLines)
        {
            string t = raw.Trim();
            if (t.Length == 0)
            {
                quote.Spans.Add(new Span("\n"));
                first = true;
                continue;
            }
            if (!first) quote.Spans.Add(new Span(" "));
            quote.Spans.AddRange(ParseInline(t));
            first = false;
        }
    }

    /// <summary>列表项：<c>- x</c>、<c>* x</c>、<c>+ x</c>、<c>1. x</c>、<c>1) x</c>，缩进决定层级。</summary>
    public static bool TryListItem(string line, out int depth, out int ordinal, out string text)
    {
        depth = 0; ordinal = 0; text = "";
        if (line.Length == 0) return false;

        // 缩进层级：每 2 个空格算一级（Tab 按 4 空格算）
        int indent = 0;
        int i = 0;
        while (i < line.Length && (line[i] == ' ' || line[i] == '\t'))
        {
            indent += line[i] == '\t' ? 4 : 1;
            i++;
        }
        depth = Math.Min(indent / 2, 5);

        if (i >= line.Length) return false;

        char c = line[i];

        // 无序：- * +  后面必须跟空白
        if (c is '-' or '*' or '+')
        {
            if (i + 1 >= line.Length || (line[i + 1] != ' ' && line[i + 1] != '\t')) return false;
            // `---` 是分割线而非列表项
            if (IsRule(line)) return false;
            text = line[(i + 1)..].Trim();
            return true;
        }

        // 有序：数字 + . 或 ) + 空白
        if (c >= '0' && c <= '9')
        {
            int j = i;
            while (j < line.Length && line[j] >= '0' && line[j] <= '9') j++;
            if (j >= line.Length || (line[j] != '.' && line[j] != ')')) return false;
            if (j + 1 >= line.Length || (line[j + 1] != ' ' && line[j + 1] != '\t')) return false;

            if (int.TryParse(line[i..j], out int n)) ordinal = n;
            text = line[(j + 1)..].Trim();
            return true;
        }

        return false;
    }

    private static bool IsListContinuation(string line)
    {
        if (line.Trim().Length == 0) return false;
        // 缩进 ≥ 2 且本身不是新块起始
        int indent = 0;
        foreach (char c in line)
        {
            if (c == ' ') indent++;
            else if (c == '\t') indent += 4;
            else break;
        }
        if (indent < 2) return false;
        if (TryListItem(line, out _, out _, out _)) return false;
        if (TryAtxHeading(line, out _, out _)) return false;
        if (IsRule(line)) return false;
        if (TryFenceStart(line, out _, out _)) return false;
        if (TryQuoteStart(line, out _)) return false;
        return true;
    }

    private static bool IsParagraphContinuation(string line)
    {
        if (line.Trim().Length == 0) return false;
        if (TryListItem(line, out _, out _, out _)) return false;
        if (TryAtxHeading(line, out _, out _)) return false;
        if (IsRule(line)) return false;
        if (TryFenceStart(line, out _, out _)) return false;
        if (TryQuoteStart(line, out _)) return false;
        return true;
    }

    /// <summary>表格分隔行：<c>| --- | :--: |</c>（每格只含 - : 与空白）。</summary>
    public static bool IsTableDelimiter(string line)
    {
        string t = line.Trim();
        if (t.Length == 0) return false;
        if (!t.Contains('-')) return false;

        foreach (char c in t)
        {
            if (c != '-' && c != ':' && c != '|' && c != ' ' && c != '\t') return false;
        }

        // 至少要有一个 `-`，且去掉 | 后每格都得有 `-`
        var cells = SplitTableRow(t);
        if (cells.Count == 0) return false;
        foreach (var cell in cells)
        {
            string cc = cell.Trim();
            if (cc.Length == 0) return false;
            bool hasDash = false;
            foreach (char c in cc) if (c == '-') { hasDash = true; break; }
            if (!hasDash) return false;
        }
        return true;
    }

    /// <summary>按 <c>|</c> 切分表格行，并去掉首尾的空格与 `|`；支持 <c>\|</c> 转义。</summary>
    public static List<string> SplitTableRow(string line)
    {
        var cells = new List<string>();
        string t = line.Trim();
        if (t.StartsWith('|')) t = t[1..];
        if (t.EndsWith('|')) t = t[..^1];

        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < t.Length; i++)
        {
            char c = t[i];
            if (c == '\\' && i + 1 < t.Length && t[i + 1] == '|')
            {
                sb.Append('|');
                i++;
                continue;
            }
            if (c == '|')
            {
                cells.Add(sb.ToString().Trim());
                sb.Clear();
                continue;
            }
            sb.Append(c);
        }
        cells.Add(sb.ToString().Trim());
        return cells;
    }
}
