using NotchPeninsula.Plugins;
using SkiaSharp;

namespace Nps2FA.SelfTest;

/// <summary>
/// 详情页的**命中范围**（用户 2026-09-27 的反馈）：
/// <b>只有点在验证码那一段才复制，点其他任何位置都不复制</b>（只保证详情页是开着的）。
///
/// ── 用户原话与它对应到代码里的两件事 ────────────────────────────────────
/// 「灵动岛左键触发复制的范围太多了 我想要的是只点击验证码复制即可 点其他的位置均打开详情页」
/// <list type="number">
///   <item>命中范围收窄到「验证码那一段字形」；</item>
///   <item>其余位置落到 <c>OpenDetailPage</c> 这个明确语义上（不是「没写分支所以什么也没发生」）。</item>
/// </list>
///
/// ── 为什么不能只靠「点一下试试」 ────────────────────────────────────────
/// 「点这里会复制 / 点那里不会」只说明了**这一次**的位置对不对，说明不了
/// 「矩形盖住的正是画出来的那串数字」—— 矩形与字形一起算错时，这种测试照样是绿的。
/// 所以本组叠了三层互不依赖的证据：
/// <list type="number">
///   <item><b>位置用两套算法各算一次</b>：一组点击坐标由本文件按「行右缘 − 右侧预留 − 半宽」
///         从字形度量独立推出来（<see cref="CodeCenter"/>），另一组用生产代码的
///         <c>ProbeCodeHitRect</c>；两者都必须能点到复制；</item>
///   <item><b>判别性</b>：每条「不该复制」的断言都在旧实现下变红（已实测：把命中改回整行后，
///         「点别名上不复制」等四条断言全部失败，失败信息里能看到旧实现复制的是哪一条）；</item>
///   <item><b>像素差分</b>：换掉某一条的密钥、看画面差异落在哪 —— 差异的包围盒必须落在那段
///         验证码的命中矩形里。这一条把「矩形」钉在**真实字形**上，与矩形怎么算无关。</item>
/// </list>
///
/// ── 为什么这一组用的是本工程自己那份 <see cref="TwoFactorDetailPage"/> ──
/// 它要读 <c>ProbeCodeHitRect</c>，而集成测试里那个实例是从**分发包 dll** 反射出来的
/// （另一份 <c>TwoFactorDetailPage</c>），跨程序集读不到 internal 探针。
/// 两份类是同一份源码编出来的，所以这里的结论对分发包同样成立；
/// 分发包那条链由 <see cref="HostIntegrationTests"/> 覆盖。
/// </summary>
internal static class DetailHitTests
{
    // ---- 详情页尺寸 ----
    // ★ 高度不再是常量：它随内容条数自适应（2026-09-27）★
    // 本组固定用 8 条账户 → 行数封顶 7 行 → 高度 474，于是「最后一行下方那 12 像素」
    // 与「页脚翻页」这两条路径都存在（旧版 4 行 / 5 条记录时同样成立，现在覆盖面更宽）。
    private const float DetailWidth = TwoFactorDetailPage.PanelWidth;              // 460
    private const int SeededAccounts = 8;
    private static readonly int VisibleRows = TwoFactorDetailPage.RowsFor(SeededAccounts);   // 7（封顶）
    private static readonly float DetailHeight = TwoFactorDetailPage.HeightFor(SeededAccounts); // 474

    // ---- 行几何（与 TwoFactorDetailPage 的私有常量一致；数值抄自那边）----
    private const float PadX = 14f;
    private const float ListTop = 42f;      // HeaderHeight(40) + 2
    private const float RowHeight = 56f;
    private const float RowInset = 4f;
    private const float RowInner = 48f;

    // ---- 验证码的绘制参数（同上；用于**独立**推出点击位置）----
    private const float CodeSize = 15.5f;
    private const float CodeRightInset = 58f;    // 行内边距 14 + 右侧「剩余秒数 / 已复制」44
    private const float CodeBaselineOffset = 21f;

    /// <summary>头部两个按钮的中心（排布见 <c>TwoFactorDetailPage.DrawHeader</c>）。</summary>
    private const float ConfigButtonCenterX = DetailWidth - PadX - 60f / 2f;                        // = 416
    private const float MaskButtonCenterX = DetailWidth - PadX - 60f - 8f - 86f / 2f;               // = 335
    private const float HeaderButtonCenterY = 20f;

    /// <summary>页脚翻页箭头的中心（排布见 <c>TwoFactorDetailPage.DrawFooter</c>）—— 相对页脚顶边算，随高度走。</summary>
    private static readonly float NavButtonCenterY = DetailHeight - 28f + 4f + 10f;                 // = 460
    private const float NavDownCenterX = DetailWidth - PadX - 12f;                                  // = 434

    public static void Run(TestRunner t)
    {
        t.Group("详情页命中范围：只有验证码能复制，其他位置只打开详情页");

        // ★ 把时钟钉死 ★
        // 本组要断言「两帧画面只在验证码那一段不同」，而每一行还画着「剩余秒数」和按剩余比例
        // 伸缩的进度条 —— 不钉时钟的话，跨过一个整秒边界就会合法地多出一片差异，
        // 而那是个与本次改动无关的假失败。本文件只用到本工程这一份 Totp（不涉及分发包），
        // 所以钉一次就够。
        long frozen = Totp.NowUnixSeconds();
        Func<long>? previousClock = Totp.ClockForTesting;
        Totp.ClockForTesting = () => frozen;
        try
        {
            RunCore(t, frozen);
        }
        finally
        {
            Totp.ClockForTesting = previousClock;
        }
    }

    private static void RunCore(TestRunner t, long frozen)
    {
        // ────────────────────────────────────────────────────────────────
        // 八条记录 —— ★ 必须多于可见行数（7）★
        // 三个理由：
        //   1. 只有记录条数超过可见行，最后一行下方那 12 像素的边界情形才真实存在
        //      （不到那个条数时连 index 都不合法，走不到那条分支）；
        //   2. 账户多于可见行时页脚才会画出翻页箭头 —— 「翻页后点验证码复制的是第 2 条」
        //      那条断言要靠它；
        //   3. 高度已随内容自适应（封顶 7 行 = 474，宿主上限 480），8 条正好同时覆盖
        //      「面板变高」与「多出来的靠滚动看」这两种表现。
        // ────────────────────────────────────────────────────────────────
        var aliases = new[] { "公司 GitHub", "个人 GitLab", "云平台 3", "服务器 4", "备用 5", "备用 6", "备用 7", "备用 8" };
        string[] secrets =
        {
            "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ",
            "MZXW6YTBOI",
            "JBSWY3DPEHPK3PXP",
            "KRSXG5CTMVRXEZLU",
            "NBSWY3DPEB3W64TMMQ",
            "MFRGGZDFMZTWQ2LK",
            "ONSWG4TFOQ",
            "PFSXGZLSOI",
        };

        var owner = new FakeTwoFactorHost();
        CommitAccounts(owner, aliases, secrets);
        var page = new TwoFactorDetailPage(owner, aliases.Length);

        Render(page);   // 第一帧：把账户读进缓存（命中判定用的就是这个缓存）

        // ────────────────────────────────────────────────────────────────
        // ① 命中矩形的形状：窄、落在行内、不越到右边那列去
        // ────────────────────────────────────────────────────────────────
        SKRect codeRect = page.ProbeCodeHitRect(0);
        SKRect row = RowRect(0);

        t.True(codeRect.Width > 0f && codeRect.Height > 0f,
            $"第 1 行的验证码有命中矩形（{Describe(codeRect)}）—— 有矩形才谈得上「点得中」");
        t.True(codeRect.Width < row.Width / 2f,
            $"★ 命中宽度只有整行的三分之一左右（{codeRect.Width:0.#} < {row.Width:0.#} 的一半）★ —— 这就是「范围收窄」本身");
        t.True(row.Contains(codeRect.MidX, codeRect.MidY),
            "命中矩形落在它自己那一行里（不会盖到相邻行上）");
        t.True(codeRect.Top >= row.Top && codeRect.Bottom <= row.Bottom,
            $"命中矩形纵向也在行内（{codeRect.Top:0.#}..{codeRect.Bottom:0.#} ⊂ {row.Top:0.#}..{row.Bottom:0.#}）");
        t.True(codeRect.Right <= DetailWidth - PadX - 44f,
            $"命中矩形右缘没有越到「剩余秒数」那一列（{codeRect.Right:0.#} ≤ {DetailWidth - PadX - 44f:0.#}）");

        // ────────────────────────────────────────────────────────────────
        // ② 像素差分：矩形必须真的盖住**画出来的那串数字**（非循环的那一层证据）
        // ────────────────────────────────────────────────────────────────
        // 手段：只把第 1 条的密钥换掉（别名、位数、周期都不变），于是两帧画面的差异
        // **只可能**来自第 1 行那串数字本身。差异的包围盒必须落在命中矩形里 ——
        // 这一条不依赖「矩形是怎么算的」，只依赖「画出来的字在哪儿」，两者独立。
        //
        // ⚠️ 必须放在**任何一次复制之前**：复制之后那一行会显示「已复制」并带 1.5 秒计时，
        //    而计时可能恰好在这两次渲染之间到期 —— 那会在右边那列凭空多出一片差异，
        //    把这条断言变成偶发失败。放在最前面则「已复制」标记根本不存在。
        (string secretA, string secretB, int diffDigits) = PickDifferingSecrets(secrets, frozen);
        t.True(diffDigits >= 2,
            $"找到一对密钥，同一时刻的 6 位码至少有 2 位不同（实际 {diffDigits} 位）—— "
            + "否则「差异包围盒」可能退化成几个像素，这条证据就没意义了");

        CommitAccounts(owner, aliases, secrets, overrideFirst: secretA);
        Render(page);
        SKRect rectA = page.ProbeCodeHitRect(0);
        (byte[] frameA, int strideA) = RenderPixels(page);

        CommitAccounts(owner, aliases, secrets, overrideFirst: secretB);
        Render(page);
        SKRect rectB = page.ProbeCodeHitRect(0);
        (byte[] frameB, int strideB) = RenderPixels(page);

        t.Eq(strideA, strideB, "两次渲染的行跨度一致（同一尺寸的画布，否则像素比对没有意义）");

        (int diffCount, SKRect diffBox) = DiffBounds(frameA, frameB, strideA);
        SKRect expected = Inflate(Union(rectA, rectB), 1f);

        t.True(diffCount > 10,
            $"换掉第 1 条的密钥后画面真的变了（差异像素 {diffCount} 个）—— 否则下面那条包围盒断言无从谈起");
        t.True(Contains(expected, diffBox),
            $"★ 差异**全部**落在验证码的命中矩形里 ★（差异 {Describe(diffBox)} ⊂ 矩形 {Describe(expected)}）—— "
            + "证明这块矩形盖住的正是屏幕上那串数字，而不是旁边的空白或别的行");

        // 换回最初的密钥：后面的断言都建立在「库里就是那八条」之上。
        CommitAccounts(owner, aliases, secrets);
        Render(page);

        // ────────────────────────────────────────────────────────────────
        // ③ 点验证码 → 复制（点击坐标由本文件**独立**推出来，不用生产代码的探针）
        // ────────────────────────────────────────────────────────────────
        int beforeCopy = owner.Notices.Count;
        (float cx, float cy) = CodeCenter(Display(0, aliases, secrets, frozen), slot: 0);

        t.True(page.ProbeCodeHitRect(0).Contains(cx, cy),
            $"独立推出的「验证码中心」落在生产代码的命中矩形内（点 ({cx:0.#}, {cy:0.#}) ⊂ {Describe(page.ProbeCodeHitRect(0))}）"
            + " —— 两套算法对「验证码在哪儿」的判断一致");

        Click(page, cx, cy);
        t.Eq(owner.Notices.Count, beforeCopy + 1,
            $"点验证码弹出一条提醒（实际：{Last(owner)}）");
        t.True(Last(owner).Contains("已复制") && Last(owner).Contains(aliases[0]),
            $"这条提醒说清了「哪一条的码已复制」（实际：{Last(owner)}）");
        t.Eq(owner.Store.PrefsSnapshot().SelectedAccountId, AccountId(0),
            "点验证码同时把这一条设成「岛上显示的那条」（点码 = 选它 + 复制它，两件事一起做）");
        t.Eq(owner.Fake.OpenDetailPageCalls, 0,
            "点验证码**不会**再去「打开详情页」—— 复制与打开是两条互斥的路");

        // ────────────────────────────────────────────────────────────────
        // ④ 点在行内其他位置 → 不复制，只表现为「打开详情页」
        // ────────────────────────────────────────────────────────────────
        // 这四个点覆盖了「同一行里除了验证码之外的所有区域」，每一个在旧实现下都会复制。
        var elsewhere = new (string Where, float X, float Y)[]
        {
            ("别名文字上", row.Left + 14f, row.Top + 20f),
            ("账号文字上", row.Left + 60f, row.Top + 36f),
            ("行内右下方的空白", row.Right - 20f, row.Bottom - 4f),
            ("第 1 行上方的行间空隙", row.MidX, ListTop + 1f),
        };

        foreach ((string where, float x, float y) in elsewhere)
        {
            int opened = owner.Fake.OpenDetailPageCalls;
            int notices = owner.Notices.Count;

            Click(page, x, y);

            t.Eq(owner.Notices.Count - notices, 0,
                $"点{where}**不复制**（提醒数没变；这一条在旧实现下会变红）");
            t.Eq(owner.Fake.OpenDetailPageCalls, opened + 1,
                $"点{where}表现为「打开详情页」（调了一次 OpenDetailPage）");

            // ★ 下标要先判空再取 ★
            // 直接写 ToggledDetailPages[^1] 的话，在「压根没调用」的坏实现上会抛
            // ArgumentOutOfRangeException —— 那会把整组剩下的断言**全部跳过**，
            // 报出来的是「某条路径没兜住」而不是「这里没打开详情页」（反证时实测踩到）。
            t.True(owner.Fake.ToggledDetailPages.Count > 0
                   && owner.Fake.ToggledDetailPages[^1] == TwoFactorWidget.WidgetId,
                "打开的是本组件自己的详情页（不能去开别人的）");
        }

        // ────────────────────────────────────────────────────────────────
        // ⑤ 最后一行下方那一小条：既不该复制，也不该「毫无反应」
        // ────────────────────────────────────────────────────────────────
        // ListBottom = 474 − 28 = 446，而 7 行只占到 42 + 7×56 = 434 ——
        // 中间那 12 像素落在「列表区」里，却没有任何一行画在那儿。
        // 旧实现里这里算出的 slot 等于可见行数，被 slot >= 行数 拦掉 → **点了完全没反应**；
        // 现在它会落到「其他位置」那条路上，表现为打开详情页。
        float ghostY = ListTop + VisibleRows * RowHeight + 10f;   // = 444
        t.True(ghostY > ListTop + VisibleRows * RowHeight && ghostY < DetailHeight - 28f,
            $"取到的点 ({ghostY}) 确实落在最后一行下方、页脚上方那片空白里（{ListTop + VisibleRows * RowHeight}..{DetailHeight - 28f}）");

        int ghostNotices = owner.Notices.Count;
        int ghostOpened = owner.Fake.OpenDetailPageCalls;
        Click(page, DetailWidth / 2f, ghostY);
        t.Eq(owner.Notices.Count - ghostNotices, 0,
            "点最后一行下方的空白不复制任何东西（那里没有任何一行）");
        t.Eq(owner.Fake.OpenDetailPageCalls, ghostOpened + 1,
            "★ 那里也不是「没反应」★ 旧实现会因为 slot 越界而在这一条上直接返回（点了什么都不发生），"
            + "现在它与「其他位置」同一条语义：打开详情页");

        // ────────────────────────────────────────────────────────────────
        // ⑥ 遮码状态下，能点的仍然是「看得见的那串」
        // ────────────────────────────────────────────────────────────────
        // 遮码后画的是遮盖串，宽度与明文不同 —— 命中矩形必须跟着画出来的文本走，
        // 否则会出现「看得见却点不动」。这里用真的按钮去切，不走后门直接改偏好。
        Click(page, MaskButtonCenterX, HeaderButtonCenterY);
        Render(page);
        t.True(owner.Store.PrefsSnapshot().MaskCodes, "点「隐藏验证码」按钮之后偏好确实切到了遮码");

        string masked = IslandDraw.MaskCode(OtpKind.Totp);
        (float mx, float my) = CodeCenter(masked, slot: 0);
        int maskedBase = owner.Notices.Count;
        Click(page, mx, my);
        t.Eq(owner.Notices.Count, maskedBase + 1,
            "★ 遮码状态下点那串遮盖符照样复制 ★ —— 命中矩形量的是**当前画出来的文本**，不是明文宽度");

        Click(page, MaskButtonCenterX, HeaderButtonCenterY);   // 切回明文，后面的断言都按明文算
        Render(page);
        t.False(owner.Store.PrefsSnapshot().MaskCodes, "再点一次切回明文显示");

        // ────────────────────────────────────────────────────────────────
        // ⑦ 页头 / 页脚的两个按钮仍然被吃掉（收窄命中范围只是把「其余位置」改成打开详情页，
        //    不能把这两处的按钮一起改掉）
        // ────────────────────────────────────────────────────────────────
        int configCalls = owner.OpenConfigCalls;
        int openedByButton = owner.Fake.OpenDetailPageCalls;
        Click(page, ConfigButtonCenterX, HeaderButtonCenterY);
        t.Eq(owner.OpenConfigCalls, configCalls + 1, "点头部「配置」按钮打开配置窗口");
        t.Eq(owner.Fake.OpenDetailPageCalls, openedByButton,
            "点头部按钮**不**走「打开详情页」兜底（按钮命中了就不该再落到兜底上）");

        // 页脚「▼」翻一行：翻页后点第 1 个可见行的验证码，复制的应当是**第 2 条**。
        Click(page, NavDownCenterX, NavButtonCenterY);
        Render(page);
        string scrolled = Display(1, aliases, secrets, frozen);

        t.True(page.ProbeCodeHitRect(0).Height > 0f, "滚过一行后第 1 个可见行仍然有命中矩形");

        int scrollBase = owner.Notices.Count;
        (float sx, float sy) = CodeCenter(scrolled, slot: 0);
        Click(page, sx, sy);
        t.Eq(owner.Notices.Count, scrollBase + 1, "翻页之后点验证码仍然复制");
        t.True(Last(owner).Contains(aliases[1]),
            $"翻过一页后点的是**第 2 条**的验证码（实际：{Last(owner)}）—— 「第几个可见行」与「第几条记录」没接错");

        // ────────────────────────────────────────────────────────────────
        // ⑧ 在验证码上按下再拖动 = 滚列表，不算点击（收窄命中范围不能把这个也收掉）
        // ────────────────────────────────────────────────────────────────
        int dragBase = owner.Notices.Count;
        page.OnMouseDown(sx, sy);
        page.OnMouseMove(sx, sy + 40f);
        page.OnMouseUp(sx, sy + 40f);
        t.Eq(owner.Notices.Count, dragBase,
            "★ 在验证码上按下后拖动（滚列表）**不算点击**、不复制 ★ —— 这正是本页自己实现鼠标事件的全部理由");

        // ────────────────────────────────────────────────────────────────
        // ⑨ 页脚提示必须与真实命中范围一致
        // ────────────────────────────────────────────────────────────────
        string hint = page.ProbeFooterHint();
        t.True(hint.Contains("验证码"), $"页脚提示指向「验证码」（实际「{hint}」）");
        t.False(hint.Contains("任意一行"),
            "页脚不再说「点击任意一行」—— 那是整行可点时的话，收窄之后它成了一句误导");
    }

    // ====================================================================
    // 账户与存储
    // ====================================================================

    /// <summary>把八条记录写进（沙箱里的）存储，并让组件知道数据变了。</summary>
    private static void CommitAccounts(FakeTwoFactorHost owner, string[] aliases, string[] secrets, string? overrideFirst = null)
    {
        var accounts = new List<TwoFactorAccount>();
        for (int i = 0; i < aliases.Length; i++)
        {
            accounts.Add(new TwoFactorAccount
            {
                Id = AccountId(i),
                Alias = aliases[i],
                Issuer = aliases[i],
                Name = "user" + i,
                Secret = i == 0 && overrideFirst != null ? overrideFirst : secrets[i],
                Algorithm = OtpAlgorithm.Sha1,
                Kind = OtpKind.Totp,
                Digits = 6,
                Period = 30,
                CreatedUtc = frozenCreated + i,
            });
        }

        var prefs = owner.Store.PrefsSnapshot();
        prefs.NotifyOnCopy = true;
        prefs.MaskCodes = false;
        prefs.SelectedAccountId = "";

        owner.Store.Commit(accounts, prefs, out _);
        owner.BumpDataVersion();
    }

    private const long frozenCreated = 1758800000;

    /// <summary>
    /// 账户 Id。**刻意写成确定的字符串**而不是 <c>GetHashCode()</c> ——
    /// 字符串哈希在 .NET 里每个进程都不一样，那样「第几条记录」会在两次运行之间漂移，
    /// 而下面有一处断言是靠 Id 比对「选中的是哪一条」。
    /// </summary>
    private static string AccountId(int index) => $"acc-{index}";

    // ====================================================================
    // 几何（本文件独立算一份，用于交叉验证生产代码的命中矩形）
    // ====================================================================

    /// <summary>第 <paramref name="slot"/> 个可见行的矩形（与 <c>TwoFactorDetailPage</c> 的几何一致）。</summary>
    private static SKRect RowRect(int slot)
    {
        float top = ListTop + slot * RowHeight + RowInset;
        return new SKRect(PadX, top, DetailWidth - PadX, top + RowInner);
    }

    /// <summary>
    /// 某一行验证码**文字的中心** —— 由本文件按字形度量独立推出来：
    /// 右缘 = 行右缘 − <see cref="CodeRightInset"/>，左缘 = 右缘 − 文字推进宽度。
    ///
    /// ★ 刻意不用 <c>ProbeCodeHitRect</c> ★ 那样等于拿生产代码给自己出题：
    /// 矩形算错时两边一起错，测试照样绿。这里只共用「字体链路」（<see cref="PluginFonts"/>），
    /// 位置算术是另一套。
    /// </summary>
    private static (float X, float Y) CodeCenter(string display, int slot)
    {
        using var paint = PluginFonts.TextPaint(CodeSize);
        PluginFonts.Fit(paint, display);
        float advance = paint.MeasureText(display);

        float right = DetailWidth - PadX - CodeRightInset;
        float rowTop = ListTop + slot * RowHeight + RowInset;
        return (right - advance / 2f, rowTop + CodeBaselineOffset);
    }

    /// <summary>某一条记录此刻画在验证码位上的文本（明文 / 遮盖串）。</summary>
    private static string Display(int index, string[] aliases, string[] secrets, long seconds)
    {
        var account = new TwoFactorAccount
        {
            Alias = aliases[index],
            Issuer = aliases[index],
            Name = "user" + index,
            Secret = secrets[index],
            Algorithm = OtpAlgorithm.Sha1,
            Kind = OtpKind.Totp,
            Digits = 6,
            Period = 30,
        };
        return IslandDraw.FormatCode(account.CodeAt(seconds), OtpKind.Totp);
    }

    /// <summary>
    /// 挑一对密钥：同一时刻的 6 位码至少有 2 位不同。
    /// 目的是让下面的「差异包围盒」不至于退化成一两个像素（那样这条证据就没说服力了）。
    /// </summary>
    private static (string A, string B, int DiffDigits) PickDifferingSecrets(string[] secrets, long frozen)
    {
        for (int i = 0; i < secrets.Length; i++)
        {
            for (int j = 0; j < secrets.Length; j++)
            {
                if (i == j) continue;

                int diff = DifferingDigits(
                    CodeOf(secrets[i], frozen),
                    CodeOf(secrets[j], frozen));

                if (diff >= 2) return (secrets[i], secrets[j], diff);
            }
        }

        return (secrets[0], secrets[1], 0);
    }

    private static string CodeOf(string secret, long seconds)
    {
        var account = new TwoFactorAccount
        {
            Secret = secret,
            Algorithm = OtpAlgorithm.Sha1,
            Kind = OtpKind.Totp,
            Digits = 6,
            Period = 30,
        };
        return account.CodeAt(seconds);
    }

    private static int DifferingDigits(string a, string b)
    {
        if (a.Length != b.Length) return -1;

        int diff = 0;
        for (int i = 0; i < a.Length; i++)
            if (a[i] != b[i]) diff++;
        return diff;
    }

    // ====================================================================
    // 渲染
    // ====================================================================

    private static void Click(TwoFactorDetailPage page, float x, float y)
    {
        page.OnMouseDown(x, y);
        page.OnMouseUp(x, y);
    }

    /// <summary>
    /// 把详情页按**稳态矩形**（(0,0,460,<see cref="DetailHeight"/>)）画一帧 ——
    /// 此后鼠标坐标的换算就是恒等的（scale = 1）。
    /// 画布高度取生产代码算出的那个值，而不是写死数字：高度一旦不再等于它，
    /// 这里就会变成「按错的高度渲染」，下面所有坐标断言会一起失真。
    /// </summary>
    private static void Render(TwoFactorDetailPage page)
        => _ = RenderPixels(page);

    private static (byte[] Bytes, int Stride) RenderPixels(TwoFactorDetailPage page)
    {
        var info = new SKImageInfo((int)DetailWidth, (int)DetailHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.Transparent);
        page.Draw(surface.Canvas, new SKRect(0, 0, DetailWidth, DetailHeight), Frame());
        using var image = surface.Snapshot();
        using var bitmap = SKBitmap.FromImage(image);
        return (bitmap.Bytes, bitmap.RowBytes);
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

    // ====================================================================
    // 像素比对
    // ====================================================================

    /// <summary>两幅 BGRA 画面的差异像素数与**包围盒**（没有差异时包围盒为空）。</summary>
    private static (int Count, SKRect Box) DiffBounds(byte[] a, byte[] b, int stride)
    {
        if (a.Length != b.Length) return (0, SKRect.Empty);

        int height = a.Length / stride;
        int width = stride / 4;

        int count = 0, left = int.MaxValue, top = int.MaxValue, right = int.MinValue, bottom = int.MinValue;

        for (int y = 0; y < height; y++)
        {
            int rowStart = y * stride;
            for (int x = 0; x < width; x++)
            {
                int i = rowStart + x * 4;
                if (a[i] == b[i] && a[i + 1] == b[i + 1] && a[i + 2] == b[i + 2] && a[i + 3] == b[i + 3]) continue;

                count++;
                if (x < left) left = x;
                if (x > right) right = x;
                if (y < top) top = y;
                if (y > bottom) bottom = y;
            }
        }

        return count == 0
            ? (0, SKRect.Empty)
            : (count, new SKRect(left, top, right + 1, bottom + 1));
    }

    private static SKRect Union(SKRect a, SKRect b) => new(
        Math.Min(a.Left, b.Left), Math.Min(a.Top, b.Top),
        Math.Max(a.Right, b.Right), Math.Max(a.Bottom, b.Bottom));

    private static SKRect Inflate(SKRect rect, float amount)
        => new(rect.Left - amount, rect.Top - amount, rect.Right + amount, rect.Bottom + amount);

    /// <summary><paramref name="inner"/> 是否完全落在 <paramref name="outer"/> 里（空矩形视为「没有结论之外的差异」）。</summary>
    private static bool Contains(SKRect outer, SKRect inner)
        => inner.Width <= 0f
           || (inner.Left >= outer.Left && inner.Right <= outer.Right
               && inner.Top >= outer.Top && inner.Bottom <= outer.Bottom);

    private static string Describe(SKRect rect)
        => rect.Width <= 0f
            ? "(空)"
            : $"x {rect.Left:0.#}..{rect.Right:0.#} / y {rect.Top:0.#}..{rect.Bottom:0.#}";

    private static string Last(FakeTwoFactorHost owner)
        => owner.Notices.Count == 0 ? "(一条提醒都没有)" : owner.Notices[^1];
}
