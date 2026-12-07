using NotchPeninsula.Plugins;
using SkiaSharp;

namespace Nps2FA.SelfTest;

/// <summary>
/// 详情页的**高度自适应**（用户 2026-09-27 的要求）：
/// 「将详情页的高度由固定改为根据内容自动调节，确保高度随内容多少自适应」。
///
/// ── 这条要求真正难的地方不是算高度，而是「宿主什么时候来量」 ──────────────
/// 宿主 <c>Renderer.RefreshDetailPageState</c> 只在**详情页实例变化**时测量一次尺寸
/// （同一个实例直接 return），而宿主的公开接口里**没有**「请重测详情页」这一项。
/// 于是「内容变了 → 面板高度跟着变」在宿主 API 下只有一条通道：**换实例**。
/// 本组的三层证据正好对应这条链的三个环节：
/// <list type="number">
///   <item><b>公式</b>：<c>HeightFor</c> 随条数单调不减、被宿主的 48~480 夹住、
///         且「4 条 → 306」与改造前的固定高度逐值相同（老样子不能变）；</item>
///   <item><b>实例</b>：按 N 条造出来的详情页，行数与高度就是 N 条对应的那两个值 ——
///         绘制、滚动、命中的行数**全部**来自实例自己的行数，
///         所以「画出来的行数」与「宿主量到的高度」永远一致（不会画到岛体之外被裁）；</item>
///   <item><b>接线</b>：组件在条数跨过行数边界时**换一个新实例**（宿主下一次读
///         <c>DetailPage</c> 就会量到新高度），而条数没跨过边界时**不换**
///         （否则每次点击都会重置滚动位置、还会让宿主反复重测）。</item>
/// </list>
///
/// ★ 判别性 ★ 第 ③ 层那两条断言是**互斥**的：把「换实例」去掉 → 「跨边界必须换」变红；
/// 改成「每次都换」 → 「没跨边界不许换」变红。两边都钉住，才说明这是有意的行为而不是巧合。
/// </summary>
internal static class DetailSizeTests
{
    private const float PadX = 14f;
    private const float ListTop = 42f;      // HeaderHeight(40) + 2
    private const float RowHeight = 56f;
    private const float ListPadBottom = 12f;
    private const float FooterHeight = 28f;

    public static void Run(TestRunner t)
    {
        t.Group("详情页高度随内容自适应：1 条矮、多条高，超过 7 行改为列表内滚动");

        // ────────────────────────────────────────────────────────────────
        // ① 公式：单调不减、夹在宿主允许的范围内、4 条时与旧版固定高度一致
        // ────────────────────────────────────────────────────────────────
        float previous = 0f;
        bool monotonic = true;
        bool inRange = true;
        float firstHeight = 0f;

        for (int count = 0; count <= 40; count++)
        {
            float height = TwoFactorDetailPage.HeightFor(count);
            if (count == 0) firstHeight = height;

            if (count > 0 && height < previous) monotonic = false;

            // 宿主把详情页高度夹在 MIN_DETAIL_HEIGHT(48) ~ MAX_DETAIL_HEIGHT(480) 之间；
            // 超出上界的那部分会被宿主编掉，于是「多出来的行」会画到岛体之外被圆角裁掉。
            if (height < 48f || height > 480f) inRange = false;

            previous = height;
        }

        t.True(monotonic, "条数越多高度**不会变矮**（0..40 条逐条比对，单调不减）");
        t.True(inRange,
            $"0..40 条的每一种高度都落在宿主允许的区间里（48 ~ 480）—— "
            + $"封顶值是 {TwoFactorDetailPage.HeightFor(40):0.#}，所以永远不会被宿主编掉");
        t.Eq(TwoFactorDetailPage.HeightFor(1) - firstHeight, 0f,
            "1 条与空库用同一个高度（空库画的是两行提示文案，与一行账户同高）");
        t.True(TwoFactorDetailPage.HeightFor(4) > TwoFactorDetailPage.HeightFor(1),
            $"4 条比 1 条高（{TwoFactorDetailPage.HeightFor(4):0.#} > {TwoFactorDetailPage.HeightFor(1):0.#}）—— 这就是「随内容自适应」本身");
        t.Eq(TwoFactorDetailPage.HeightFor(4), 306f,
            "★ 4 条时的高度与改造前的固定高度（306）**逐值相同** ★ —— 常见情形下的观感一点没变");
        t.Eq(TwoFactorDetailPage.HeightFor(7), TwoFactorDetailPage.HeightFor(8),
            "7 条与 8 条同高：行数封顶 7 之后，多出来的条数走列表内滚动，而不是继续撑高（宿主上限 480 装不下第 8 行）");
        t.Eq(TwoFactorDetailPage.RowsFor(0), 1, "空库也要占 1 行的位置（空库提示画得下）");
        t.Eq(TwoFactorDetailPage.RowsFor(8), TwoFactorDetailPage.MaxRows, "8 条时可见行数封顶");
        t.Eq(TwoFactorDetailPage.PanelWidth, 460f, "宽度与内容无关，仍然是 460");

        // ────────────────────────────────────────────────────────────────
        // ② 实例：行数与高度来自构造时那一刻的条数，且与绘制用的行数是**同一个数**
        // ────────────────────────────────────────────────────────────────
        var lopsided = new[] { 1, 3, 4, 7, 9, 25 };

        foreach (int count in lopsided)
        {
            var owner = new FakeTwoFactorHost();
            Commit(owner, count);

            var page = new TwoFactorDetailPage(owner, count);
            int rows = TwoFactorDetailPage.RowsFor(count);
            float height = TwoFactorDetailPage.HeightFor(count);

            t.Eq(page.Rows, rows, $"{count} 条：实例的可见行数 = {rows}");
            t.Eq(page.Height, height, $"{count} 条：实例的设计高度 = {height:0.#}");
            t.Eq(page.MeasureHeight(), height, $"{count} 条：MeasureHeight() 与实例高度同源（宿主量的就是这个值）");

            // 关键不变量（2026-09-27 改高度自适应时新增）：**最后一行必须完整落在页脚之上**。
            // 这一条把「画出来的行」钉在「宿主量到的高度」之内 —— 少了它，就会出现
            // 「按 8 行画、装进 7 行的高度里」那种「底部一行被岛体圆角裁掉一半」的缺陷。
            //
            // 行的几何**取自生产代码**（ProbeRowRect 就是绘制/悬停/命中共用的那一个 RowRectFor），
            // 不在这里重抄 ListTop / RowHeight / RowInset —— 重抄出来的期望值会与实现各算一套。
            float lastRowBottom = page.ProbeRowRect(rows - 1).Bottom;
            float listBottom = ListTop + rows * RowHeight + ListPadBottom;   // 列表区底边（最后一行下方那 12 像素留白之下）
            t.True(lastRowBottom < listBottom,
                $"{count} 条：最后一行底边 {lastRowBottom:0.#} < 列表区底边 {listBottom:0.#}（这一行完整落在列表区里，不会被页脚压住）");

            // 列表区底边必须**正好接上**页脚顶边：不留缝（会露出一条空背景）、也不能重叠（页脚会盖住行）。
            // 这一条钉的是 HeightForRows 里的加法项：漏掉 ListPadBottom 或 FooterHeight 都会立刻变红。
            t.Eq(height - FooterHeight, listBottom,
                $"{count} 条：列表区底边 {listBottom:0.#} 正好接上页脚顶边 {height - FooterHeight:0.#}"
                + $"（{ListPadBottom} 像素留白 + {FooterHeight} 像素页脚，一项都不能漏）");

            // 每一行都能被画出来、也都能被点中（空库除外：那时没有行）
            if (count > 0)
            {
                var rect = new SKRect(0, 0, TwoFactorDetailPage.PanelWidth, height);
                t.NoThrow(() => Render(page, rect), $"{count} 条：按这个高度渲染一帧不抛异常");
                t.True(page.ProbeCodeHitRect(0).Height > 0f, $"{count} 条：第 1 行的验证码有命中矩形");
                t.True(page.ProbeCodeHitRect(-1).Height <= 0f, $"{count} 条：行下标越界时不给命中矩形（点不中不存在的东西）");
                t.True(page.ProbeCodeHitRect(rows).Height <= 0f,
                    $"{count} 条：第 {rows} 行（刚超出可见范围的那一行）不给命中矩形");
            }
        }

        // 空库：一行都没有，但高度仍然是合法的（面板要能画下那两行提示）
        var emptyOwner = new FakeTwoFactorHost();
        var emptyPage = new TwoFactorDetailPage(emptyOwner, 0);
        t.Eq(emptyPage.Rows, 1, "空库详情页按 1 行算");
        t.NoThrow(() => Render(emptyPage, new SKRect(0, 0, TwoFactorDetailPage.PanelWidth, emptyPage.Height)),
            "空库详情页渲染不抛异常");

        // ────────────────────────────────────────────────────────────────
        // ③ 接线：条数跨过行数边界 → 换实例（宿主才会重新量高度）；
        //          没跨过 → 不换（不能每次都重置滚动位置、也不能让宿主每帧重测）
        // ────────────────────────────────────────────────────────────────
        var switcher = new FakeTwoFactorHost();
        Commit(switcher, 2);

        var widget = new TwoFactorWidget(switcher);
        var detail = widget.DetailPage;
        t.True(detail is TwoFactorDetailPage, "组件提供的详情页就是本插件这份实现");
        t.Eq(((TwoFactorDetailPage)detail!).Rows, 2, "初始 2 条 → 详情页按 2 行造（高度 194）");
        t.Eq(detail!.MeasureHeight(), TwoFactorDetailPage.HeightFor(2), "初始高度 = 2 条对应的高度");

        // 同一条数下反复读：必须是**同一个实例**（否则宿主每帧都会重测尺寸，
        // 而且用户刚滚到的位置会被反复重置）
        t.True(ReferenceEquals(widget.DetailPage, detail),
            "★ 条数没变时不换实例 ★ —— 同一个实例宿主才不会反复重测，滚动位置也不会丢");

        // 3 条：行数从 2 → 3，必须换
        Commit(switcher, 3);
        var after3 = widget.DetailPage;
        t.False(ReferenceEquals(after3, detail), "3 条时换了新实例（行数 2 → 3，宿主必须重新量高度）");
        t.Eq(after3!.MeasureHeight(), TwoFactorDetailPage.HeightFor(3), "换出的新实例高度 = 3 条对应的高度");
        t.True(after3.MeasureHeight() > detail.MeasureHeight(),
            $"面板确实变高了（{detail.MeasureHeight():0.#} → {after3.MeasureHeight():0.#}）");

        // 8 条 → 9 条：行数都是 7（封顶），不该换
        Commit(switcher, 8);
        var at8 = widget.DetailPage;
        t.Eq(at8!.MeasureHeight(), TwoFactorDetailPage.HeightFor(8), "8 条时高度封顶（474）");
        t.True(ReferenceEquals(widget.DetailPage, at8),
            "★ 8 条 → 再读一次不换实例 ★（行数封顶后条数再多也不会改变高度，没有理由换）");

        Commit(switcher, 20);
        t.True(ReferenceEquals(widget.DetailPage, at8),
            "20 条时仍然不换实例：行数封顶 7，高度不变（多出来的靠滚动看）");
        t.Eq(widget.DetailPage!.MeasureHeight(), at8.MeasureHeight(), "20 条的高度与 8 条相同");

        // 20 → 1 条：行数从 7 掉到 1，必须换（而且滚动位置要被夹回合法范围）
        var scrolled = new TwoFactorDetailPage(switcher, 20, scrollRow: 5);
        t.Eq(scrolled.ScrollRow, 5, "带进来的滚动位置在合法范围内时被保留（换实例不该让列表跳回顶部）");

        Commit(switcher, 1);
        var shrunk = widget.DetailPage;
        t.False(ReferenceEquals(shrunk, at8), "1 条时又换了一次实例（行数 7 → 1）");
        t.Eq(shrunk!.MeasureHeight(), TwoFactorDetailPage.HeightFor(1),
            $"1 条时面板变矮（{TwoFactorDetailPage.HeightFor(1):0.#}）");

        // ────────────────────────────────────────────────────────────────
        // ④ 滚动位置：条数骤减时必须被夹回合法范围（否则列表会显示一片空行）
        // ────────────────────────────────────────────────────────────────
        var clamped = new TwoFactorDetailPage(switcher, 1, scrollRow: 5);
        t.Eq(clamped.ScrollRow, 0, "只有 1 条记录时滚动位置被夹回 0（传进来的 5 越界了）");

        var tall = new TwoFactorDetailPage(switcher, 20, scrollRow: 3);
        t.Eq(tall.ScrollRow, 3, "20 条（7 行）时滚动位置 3 是合法的，原样保留");

        // 用真的页脚「▼」滚一行，再断言滚动位置确实变了 —— 走的是与用户完全相同的那条路
        Commit(switcher, 20);
        var scrolling = new TwoFactorDetailPage(switcher, 20);
        Render(scrolling, new SKRect(0, 0, TwoFactorDetailPage.PanelWidth, scrolling.Height));
        t.Eq(scrolling.ScrollRow, 0, "刚打开时停在顶部");
        scrolling.OnMouseDown(TwoFactorDetailPage.PanelWidth - PadX - 12f, scrolling.Height - FooterHeight + 14f);
        scrolling.OnMouseUp(TwoFactorDetailPage.PanelWidth - PadX - 12f, scrolling.Height - FooterHeight + 14f);
        t.Eq(scrolling.ScrollRow, 1, "点页脚「▼」往下滚一行（页脚的位置随高度走，点击点必须跟着算）");
    }

    // ====================================================================
    // 工具
    // ====================================================================

    /// <summary>往（沙箱里的）存储里写 <paramref name="count"/> 条记录，并让组件知道数据变了。</summary>
    private static void Commit(FakeTwoFactorHost owner, int count)
    {
        var accounts = new List<TwoFactorAccount>();
        for (int i = 0; i < count; i++)
        {
            accounts.Add(new TwoFactorAccount
            {
                Id = $"acc-{i}",
                Alias = $"账户 {i + 1}",
                Issuer = "GitHub",
                Name = "user" + i,
                Secret = "JBSWY3DPEHPK3PXP",
                Algorithm = OtpAlgorithm.Sha1,
                Kind = OtpKind.Totp,
                Digits = 6,
                Period = 30,
                CreatedUtc = 1758800000 + i,
            });
        }

        owner.Store.Commit(accounts, owner.Store.PrefsSnapshot(), out _);
        owner.BumpDataVersion();
    }

    private static void Render(TwoFactorDetailPage page, SKRect rect)
    {
        var info = new SKImageInfo((int)rect.Width, (int)rect.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.Transparent);
        page.Draw(surface.Canvas, rect, Frame());
    }

    private static WidgetFrame Frame() => new(
        new RenderTheme(
            new SKColor(240, 240, 240),
            new SKColor(160, 160, 160),
            new SKColor(32, 32, 32),
            1f,
            12f),
        255,
        0f,
        null,
        false);
}
