using NotchPeninsula.Plugins;
using SkiaSharp;

namespace Nps2FA.SelfTest;

/// <summary>
/// 岛内组件的「上岛选择 / 悬浮显示 / 收起态复制」三件套（用户 2026-10-05）。
///
/// ── 为什么单独一组 ──────────────────────────────────────────────────────
/// 这三条都作用于**收起态组件**（<see cref="TwoFactorWidget"/>），而既有交互组
/// （<see cref="InteractionTests"/>）只验接线、既有的绘制管线组只画面板窗口 ——
/// 「组件真的画过一帧之后 HitTest 才有码区可点」这件事两边都够不着，落在本组。
///
/// ── 判别力来自哪里 ──────────────────────────────────────────────────────
/// <list type="bullet">
///   <item><b>轮播</b>：对 <see cref="TwoFactorWidget.ComposeCodeText"/> 传**确定时刻**
///         （它已改成由 (now, hovered) 完全决定的纯函数），把「哪个 5 秒窗口显示哪条」
///         逐窗口对上 —— 不靠真实时钟等 5 秒；</item>
///   <item><b>悬浮</b>：同一时刻只翻 hovered 一个布尔，文本必须在遮码 / 明文之间切换；
///         再叠上「遮码」「关岛内显示」两个更高优先级开关，断言优先级不是靠猜的；</item>
///   <item><b>复制</b>：组件**真的画一帧**（SKSurface）产生命中矩形，再从右往左扫 HitTest，
///         断言「点码 = 复制、点别处 = 展开」两种落点互不重叠、且遮码态复制的是**真实码**。</item>
/// </list>
/// </summary>
internal static class IslandDisplayTests
{
    public static void Run(TestRunner t)
    {
        t.Group("岛上显示：上岛轮播 / 悬浮才显示 / 收起态点码复制");

        var owner = new FakeTwoFactorHost();
        var github = Make("GitHub", "JBSWY3DPEHPK3PXP");
        var gitlab = Make("GitLab", "GEZDGNBVGY3TQOJQ");
        var gitee = Make("Gitee", "MFRGGZDFMZTWQ2LK");
        owner.Store.Commit(new[] { github, gitlab, gitee }, new PluginPrefs(), out string commitError);
        owner.BumpDataVersion();
        t.True(commitError.Length == 0, $"替身库里放了三条账户（错误：{commitError}）");

        var widget = new TwoFactorWidget(owner);

        // ---- 旧行为兜底：一条都没勾 ----
        long wN = AlignWindow(0);
        t.Eq(widget.ComposeCodeText(wN).Text, ExpectCode(github, wN),
            "队列空 + 没有选中项 → 旧行为选中列表第一条（ComposeCodeText 给出第一条的码）");
        t.True(widget.CurrentTitle.Length > 0, "旧行为下别名格不是空的（显示第一条）");

        // ====================================================================
        // ① 上岛单选：只显示勾的那条
        // ====================================================================
        SetIsland(owner, github.Id);
        long w0 = AlignWindow(0);
        t.True(widget.CurrentTitle.Contains("GitHub"),
            "★ 单选：勾谁显示谁 ★（别名格是勾选那条的平台名）");
        t.Eq(widget.ComposeCodeText(w0).Text, ExpectCode(github, w0),
            "单选时验证码格就是勾选那条的码（与 RFC 6238 逐位对上）");
        t.False(widget.ComposeCodeText(w0).Text == ExpectCode(gitlab, w0),
            "没勾的条目不会漏出来");

        // ====================================================================
        // ② 上岛多选：按列表顺序每 5 秒轮换（对齐窗口逐个验，不等真实时钟）
        // ====================================================================
        SetIsland(owner, $"{github.Id},{gitee.Id}");
        long w1 = AlignWindow(0);
        long w2 = AlignWindow(PluginPrefs.IslandRotateSeconds);
        long w3 = AlignWindow(2 * PluginPrefs.IslandRotateSeconds);
        t.Eq(widget.ComposeCodeText(w1).Text, ExpectRotated(github, gitee, w1),
            "★ 多选轮播：窗口交替显示两条（起始奇偶取决于当前时刻，期望按同一公式算出）★");
        t.Eq(widget.ComposeCodeText(w2).Text, ExpectRotated(github, gitee, w2),
            "★ 相邻窗口轮到另一条 ★");
        t.Eq(widget.ComposeCodeText(w3).Text, ExpectRotated(github, gitee, w3),
            "★ 第 3 个窗口绕回第一条（轮播是循环的）★");

        // 同一个窗口内的时刻必须稳定（轮播切换不该在窗口中间跳动）
        t.Eq(widget.ComposeCodeText(w2 + 2).Text, ExpectRotated(github, gitee, w2 + 2),
            "同一个轮播窗口内（第 2 秒）仍显示同一条 —— 切换只发生在窗口边界");

        // ---- 布局重测请求 ----
        // 把队列换成 gitlab：无论当前窗口显示的是 github 还是 gitee，新条目**必然**不同，
        // 所以下一次画帧必须发出重测请求（这是无窗口竞态的稳态断言；前置的 CurrentTitle
        // 读取会把呈现状态刷新到「此刻」，所以不能拿「第一次画帧」来做这条断言）。
        SetIsland(owner, gitlab.Id);
        t.Eq(owner.Fake.InvalidateLayoutCalls, 0,
            "数据还没被画出来之前不该提前重测（重测由 Draw 在发现条目变化时触发）");
        DrawOneFrame(widget, hovered: false);
        t.Eq(owner.Fake.InvalidateLayoutCalls, 1,
            "★ 画帧发现条目变了 → 请求宿主重测布局 ★（渲染线程调用；不请求的话长别名会被按旧宽度裁掉）");

        // ====================================================================
        // ③ 悬浮才显示（优先级：关岛内显示 ≥ 隐私遮码 > 悬浮开关）
        // ====================================================================
        // 当前 HoverToShowCode 默认为 true（用户 2026-10-05 的要求就是开）
        t.True(owner.Store.PrefsSnapshot().HoverToShowCode, "「悬浮才显示」默认开启（用户要求的本体行为）");

        // [诊断] 若下方「未悬浮 = 遮码」失败，先看清组件缓存里的三个开关各是什么
        {
            var f = typeof(TwoFactorWidget).GetField("_prefs",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var cached = (PluginPrefs?)f?.GetValue(widget);
            t.Info(cached is null
                ? "诊断：widget 的 prefs 缓存为 null"
                : $"诊断：缓存 IslandShowCode={cached.IslandShowCode} MaskCodes={cached.MaskCodes} HoverToShowCode={cached.HoverToShowCode}；"
                  + $"Store 里 HoverToShowCode={owner.Store.PrefsSnapshot().HoverToShowCode}");
        }

        long sample = w1;
        t.Eq(widget.ComposeCodeText(sample, widgetHovered: false).Tone, TwoFactorWidget.CodeTone.Masked,
            "★ 未悬浮 = 遮码 ★");
        t.Eq(widget.ComposeCodeText(sample, widgetHovered: true).Tone, TwoFactorWidget.CodeTone.Normal,
            "★ 悬浮 = 明文 ★（同一时刻只翻悬浮这一个布尔）");

        owner.UpdatePrefs(p => p.MaskCodes = true);
        t.Eq(widget.ComposeCodeText(sample, widgetHovered: true).Tone, TwoFactorWidget.CodeTone.Masked,
            "★ 隐私遮码优先级更高 ★：开着遮码时悬浮也不明文");
        owner.UpdatePrefs(p => p.MaskCodes = false);

        owner.UpdatePrefs(p => p.HoverToShowCode = false);
        t.Eq(widget.ComposeCodeText(sample, widgetHovered: false).Tone, TwoFactorWidget.CodeTone.Normal,
            "★ 关掉悬浮开关 = 恢复常显 ★（未悬浮也明文）");
        owner.UpdatePrefs(p => p.HoverToShowCode = true);

        owner.UpdatePrefs(p => p.IslandShowCode = false);
        t.Eq(widget.ComposeCodeText(sample, widgetHovered: true).Tone, TwoFactorWidget.CodeTone.Masked,
            "★ 关掉岛内显示优先级更高 ★：悬浮也不明文");
        owner.UpdatePrefs(p => p.IslandShowCode = true);

        // ====================================================================
        // ④ 收起态点码复制（组件真的画一帧 → 命中矩形才存在）
        // ====================================================================
        // ---- 遮码态复制：先收成单选（消除轮播窗口竞态），再开遮码画帧 ----
        SetIsland(owner, github.Id);
        owner.UpdatePrefs(p => p.MaskCodes = true);
        DrawOneFrame(widget, hovered: false);
        var hit = ProbeCodeHit(widget);
        t.True(hit.HasValue, "★ 画过一帧后组件有验证码命中区 ★（没有它「点码复制」就是死按钮）");

        if (hit.HasValue)
        {
            var box = hit.Value;
            t.True(box.Right > box.Left && box.Width >= 30f,
                $"命中区有真实宽度（{box.Width:0.#} 像素）—— 太窄说明采样/测量出了问题");

            // 遮码态（未悬浮）复制的是**真实码**：遮码防的是「被看见」，不是「被使用」。
            // 剪贴板里是原始码（无分组空格）—— 与详情页复制同一格式；分组形式只出现在提醒正文里。
            // 期望值容 now 与 now+1 两种：CopyCurrentCode 内部取的是它自己的「当前秒」，
            // 恰好跨 30 秒边界时会是下一个码 —— 这两条都是「真实码」，断言不该因此抖动。
            long now = Totp.NowUnixSeconds();
            var shown = owner.Store.Snapshot().First(a => a.Id == github.Id);
            string expectNow = shown.CodeAt(now);
            string expectNext = shown.CodeAt(now + 1);
            owner.LastClipboard = "";
            owner.Notices.Clear();
            widget.OnLeftClick(TwoFactorWidget.CopyCodeAction, box.MidX, box.MidY);
            t.True(owner.LastClipboard == expectNow || owner.LastClipboard == expectNext,
                $"★ 遮码态点码复制进剪贴板的是**真实码** ★（实际「{owner.LastClipboard}」，不是一串圆点）");
            t.True(owner.Notices.Count > 0 && owner.Notices[^1].Contains("验证码已复制"),
                "复制后有提醒（文案与详情页复制同源；正文才是分组形式）");
            t.Eq(owner.Fake.ToggledDetailPages.Count, 0,
                "★ 点码复制**不会**顺手切换详情页 ★（展开是「点别处」的事）");

            // 点别处 = 展开详情页（旧契约不变）
            owner.Fake.ToggledDetailPages.Clear();
            widget.OnLeftClick("toggle", 5f, 5f);
            t.Eq(owner.Fake.ToggledDetailPages.Count, 1, "点在盾牌/别名上仍走「展开详情页」（旧契约不回退）");

            // 命中区与「别处」互不重叠：命中区左边界右边的点全都是 copy-code、左边全是 toggle
            bool leftAllToggle = true, rightAllCopy = true;
            for (float x = 2f; x < box.Left - 2f; x += 3f)
                if (widget.HitTest(x, box.MidY, new SKRect(0, 0, 220, 30)).Action == TwoFactorWidget.CopyCodeAction)
                    leftAllToggle = false;
            for (float x = box.Left + 2f; x <= box.Right - 2f; x += 3f)
                if (widget.HitTest(x, box.MidY, new SKRect(0, 0, 220, 30)).Action != TwoFactorWidget.CopyCodeAction)
                    rightAllCopy = false;
            t.True(leftAllToggle, "命中区**左边**任何位置都是「展开详情页」（码区没有向左越界）");
            t.True(rightAllCopy, "命中区**内部**任何位置都是「复制」（没有半个像素的缝隙让点击落空）");
        }

        // ====================================================================
        // ⑤ 与详情页共用一份复制反馈（文案只此一份）
        // ====================================================================
        owner.UpdatePrefs(p => p.MaskCodes = false);   // 收尾：把上面验证用的遮码关掉
        owner.Notices.Clear();
        var account = owner.Store.Snapshot()[0];
        TwoFactorWidget.CopyCodeWithFeedback(owner, account, Totp.NowUnixSeconds());
        string islandNotice = owner.Notices[^1];

        owner.Notices.Clear();
        var page = new TwoFactorDetailPage(owner, 1);
        owner.UpdatePrefs(p => p.SelectedAccountId = account.Id);
        page.ActivateRowForTest(account);
        t.Eq(owner.Notices[^1], islandNotice,
            "★ 详情页点行复制与岛组件点码复制给出**逐字相同**的提醒 ★（同一份 CopyCodeWithFeedback）");
    }

    // ====================================================================
    // 辅助
    // ====================================================================

    private static TwoFactorAccount Make(string issuer, string secret) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Issuer = issuer,
        Name = "alice",
        Secret = secret,
        Algorithm = OtpAlgorithm.Sha1,
        Kind = OtpKind.Totp,
        Digits = 6,
        Period = 30,
        CreatedUtc = 0,
    };

    /// <summary>把任意时刻对齐到轮播窗口的起点（这样断言不会踩在窗口边界上）。</summary>
    private static long AlignWindow(long offsetSeconds)
        => DateTimeOffset.UtcNow.ToUnixTimeSeconds() / PluginPrefs.IslandRotateSeconds * PluginPrefs.IslandRotateSeconds
           + offsetSeconds;

    private static string ExpectCode(TwoFactorAccount account, long now)
        => IslandDraw.FormatCode(account.CodeAt(now), account.Kind);

    /// <summary>两条队列在 <paramref name="now"/> 所在窗口该显示哪条 —— 与 <see cref="TwoFactorWidget"/> 同一公式。</summary>
    private static string ExpectRotated(TwoFactorAccount first, TwoFactorAccount second, long now)
    {
        var entry = now / PluginPrefs.IslandRotateSeconds % 2 == 0 ? first : second;
        return ExpectCode(entry, now);
    }

    /// <summary>走替身把「上岛集合」写进存储并 bump 版本（面板侧的落库模型另有面板测试）。</summary>
    private static void SetIsland(FakeTwoFactorHost owner, string ids)
        => owner.UpdatePrefs(p => p.IslandAccountIds = ids);

    /// <summary>
    /// 用 SKSurface 真的画一帧 —— 命中矩形由 <see cref="TwoFactorWidget.Draw"/> 产生，
    /// 这是「看起来能点的地方」的唯一生产来源，测试不重算几何。
    /// </summary>
    private static void DrawOneFrame(TwoFactorWidget widget, bool hovered)
    {
        using var surface = SKSurface.Create(new SKImageInfo(240, 32));
        var theme = new RenderTheme(
            new SKColor(255, 255, 255),
            new SKColor(255, 255, 255, 200),
            new SKColor(20, 20, 20),
            GlobalDpi: 1f,
            NotchBottomRadius: 10f);
        var frame = new WidgetFrame(theme, 255, TextOffsetY: 0f, Bars: null, IsHovered: hovered);
        widget.Draw(surface.Canvas, new SKRect(0, 0, 240, 32), frame);
        surface.Canvas.Flush();
    }

    /// <summary>反射读 Draw 写出的命中快照（跨线程不可变对象，读取本身不需要锁）。</summary>
    private static SKRect? ProbeCodeHit(TwoFactorWidget widget)
    {
        var field = typeof(TwoFactorWidget).GetField("_codeHit",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var box = field?.GetValue(widget);
        if (box is null) return null;

        float left = (float)box.GetType().GetField("Left")!.GetValue(box)!;
        float top = (float)box.GetType().GetField("Top")!.GetValue(box)!;
        float right = (float)box.GetType().GetField("Right")!.GetValue(box)!;
        float bottom = (float)box.GetType().GetField("Bottom")!.GetValue(box)!;
        return new SKRect(left, top, right, bottom);
    }
}
