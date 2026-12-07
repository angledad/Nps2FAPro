using NotchPeninsula.Plugins;

namespace Nps2FA.SelfTest;

/// <summary>
/// 岛内组件的**交互契约**（用户 2026-09-26 改版）：
/// <b>左键 = 展开详情页看验证码 / 右键 = 打开配置窗口</b>。
///
/// ── 为什么单独一组、而且必须用替身 ──────────────────────────────────────
/// 这一组验的是「组件把哪只手势接到了哪个动作上」，属于纯接线逻辑，
/// 不需要真宿主、也不需要真窗口（见 <see cref="FakeTwoFactorHost"/>）。
/// 真正的端到端证据在 <see cref="HostIntegrationTests"/>：那边加载**要发出去的那个 dll**，
/// 验的是「点一行真的写进了系统剪贴板」这类必须落到真实系统上的行为。
///
/// ── 编的是同一批源文件 ────────────────────────────────────────────────
/// 本工程用 <c>&lt;Compile Include="..\..\src\*.cs"&gt;</c> 直接编插件源码（见 SelfTest.csproj），
/// 所以这里断言的 <see cref="TwoFactorWidget"/> 与打进 dll 的是**同一份文件**。
/// </summary>
internal static class InteractionTests
{
    public static void Run(TestRunner t)
    {
        t.Group("岛内组件交互：左键展开详情页 / 右键打开配置窗口");

        var owner = new FakeTwoFactorHost();
        var widget = new TwoFactorWidget(owner);

        t.Eq(widget.Id, TwoFactorWidget.WidgetId, "组件的 Id 就是详情页开合用的那个 Id（两处字符串不允许各写一份）");
        t.True(widget.DetailPage != null, "组件提供详情页 —— 左键展开与宿主的右键展开都靠它");
        t.False(widget.AcceptsFileDropWhenCollapsed, "不接收文件拖入（往验证码组件上拖文件没有语义）");

        // ---- 左键：展开详情页 ----
        owner.Fake.ToggledDetailPages.Clear();
        widget.OnLeftClick("toggle", 5f, 5f);
        t.Eq(owner.Fake.ToggledDetailPages.Count, 1, "左键点组件**恰好一次** ToggleDetailPage（不多调、不漏调）");
        t.Eq(owner.Fake.ToggledDetailPages[0], widget.Id, "切换的是自己的详情页（绝不抢别的组件的）");

        // ---- 右键：打开配置窗口，并且**只**开它 ----
        t.Eq(owner.OpenConfigCalls, 0, "还没点右键的时候不该打开配置窗口（不能一加载就弹窗）");

        // 走一遍宿主的完整右键时序（它自己会调 OnRightClick 一次）
        var seq = HostRightClickSequence(widget);
        t.Eq(owner.OpenConfigCalls, 1,
            "★ 右键点组件打开了配置窗口 ★ —— 这正是用户 2026-09-26 要求的新交互（此前右键只会展开详情页）");
        t.False(seq.RightClickThrew, "右键回调不抛异常（异常会打断宿主的消息循环）");
        t.Eq(owner.Notices.Count, 0, "一次正常的右键不该产生任何失败提醒");

        // ---- 右键「只开配置」的关键：宿主那两次 DetailPage 读取必须一真一假 ----
        // 时序见 TwoFactorWidget 的类注释（两次读取紧挨着发生在同一段调用栈里）。
        t.True(seq.FirstReadNonNull,
            "★ 宿主第 1 次读 DetailPage 必须是「有详情页」★ —— 否则它不消费这次右键，"
            + "会转而弹出**宿主自己的设置窗口**（那就不是「只打开配置菜单」了）");
        t.True(seq.RightClickConsumed,
            "这次右键被宿主消费掉（不再往下走 NativeRightClickTab → ConsoleWindow.Toggle）");
        t.True(seq.SecondReadNull,
            "★ 宿主第 2 次读 DetailPage（OpenDetailPage 取页）必须读到 null ★ —— 详情页因此不会展开");

        // 抑制只覆盖紧接着的两次读取，不能有残留：之后任何一次读取都要恢复正常。
        t.True(widget.DetailPage != null,
            "★ 抑制没有残留 ★ 第三次读 DetailPage 又拿到真页 —— 否则用户接下来点左键就打不开详情页了");

        // 右键**不自己**切换详情页：宿主会为这次右键自己决定开什么，组件再来一次会打乱它。
        t.Eq(owner.Fake.ToggledDetailPages.Count, 1,
            "右键**不会**由组件自己再切一次详情页（展开与否是宿主紧接着的动作，组件不该替它做决定）");

        // ---- 左键仍然能打开详情页（右键跑过一轮之后也要能）----
        owner.Fake.ToggledDetailPages.Clear();
        t.NoThrow(() => widget.OnLeftClick("toggle", 5f, 5f), "右键之后再点左键仍然不抛异常");
        t.Eq(owner.Fake.ToggledDetailPages.Count, 1, "右键之后的左键仍然恰好 ToggleDetailPage 一次");
        t.True(widget.DetailPage != null,
            "★ 左键路径上读 DetailPage 拿到的是真页 ★ —— 这是「右键的抑制额度必须先清零」的守门断言");

        // ---- 再右键一次：每次都该把配置窗口叫起来，且每次都只开它 ----
        // （实现里「已开着就 Activate」，所以这里关心的是「组件每次都如实转发」而不是「只转发一次」。）
        var seq2 = HostRightClickSequence(widget);
        t.Eq(owner.OpenConfigCalls, 2, "再点一次右键仍然转发了「打开配置窗口」（已开着时由插件内部改成提到前台）");
        t.True(seq2.FirstReadNonNull && seq2.SecondReadNull,
            "连点第二次右键同样只开配置窗口、不展开详情页（抑制额度每次右键都重置）");

        // ---- 详情页的自动收起时长 ----
        // 用户原话：「失去焦点的情况下只需要持续3秒即可」。
        // 宿主会把正值夹在 500ms ~ 60s 之间（Renderer.ActiveDetailCollapseDelayMs），
        // 所以这里必须同时钉住「恰好 3 秒」与「落在宿主认可的自定义区间内」——
        // 后者防的是将来有人改成 TimeSpan.Zero（宿主语义 = 用内置的 0.9 秒）或负值（永不收起）。
        IDetailPage page = widget.DetailPage!;
        t.Eq(page.AutoCollapseDelay, TimeSpan.FromSeconds(3),
            "详情页失焦后 3 秒自动收起（用户 2026-09-26 明确要求；原实现是 20 秒，被反馈「持续时间很长」）");
        t.True(page.AutoCollapseDelay > TimeSpan.Zero,
            "不是 TimeSpan.Zero —— 那一档的宿主语义是「改用宿主内置的 0.9 秒」，与「3 秒」完全不是一回事");
        t.False(page.AutoCollapseDelay < TimeSpan.Zero,
            "不是负值 —— 那一档的宿主语义是「鼠标离开也不收起」，面板会一直挂在屏幕上");
        t.True(page.AutoCollapseDelay.TotalMilliseconds is >= 500d and <= 60000d,
            "3 秒落在宿主允许的自定义区间 [0.5s, 60s] 内，会被原样采用而不是被夹到边界");
    }

    /// <summary>一次右键在宿主里的读取结果。</summary>
    private readonly record struct RightClickProbe(
        bool RightClickThrew, bool FirstReadNonNull, bool SecondReadNull, bool RightClickConsumed);

    /// <summary>
    /// 复刻宿主一次右键对 <see cref="IWidget.DetailPage"/> 的两次读取（顺序与判据逐字对应宿主源码）：
    /// <code>
    /// // ① Render/Renderer.Plugin.cs :: DispatchPluginRightClick（命中区的组件）
    /// slot.Widget.OnRightClick();
    /// if (slot.Widget.DetailPage != null) detailWidgetId = slot.Widget.Id;
    ///
    /// // ② Core/NotchWindow.cs :: WM_RBUTTONDOWN
    /// if (detailWidget != null) { ExpandPanel(detailWidget); return; }   // 消费这次右键
    ///     // └─ PluginHost.OpenDetailPage(id) → target.DetailPage
    /// </code>
    /// ⚠️ 这段「两次读取」是本插件「右键只开配置窗口」的**全部依赖**，宿主一旦改成读一次或读三次，
    /// 它就会失效 —— 所以必须由这条断言把它钉住（失配时此处会直接变红，而不是等用户报障）。
    /// </summary>
    private static RightClickProbe HostRightClickSequence(IWidget widget)
    {
        // 宿主的这一句被 try/catch 包着（异常会被记进日志，消息循环继续）——
        // 这里同样接住，好在断言里如实报出「右键回调抛异常了」这件事。
        bool threw = false;
        try { widget.OnRightClick(); }
        catch { threw = true; }

        bool first = widget.DetailPage != null;
        bool consumed = first;                 // 宿主的判据就是「第 1 次读到了非 null」
        bool secondNull = !consumed;           // 没被消费就不会有第 2 次读

        if (consumed) secondNull = widget.DetailPage == null;   // OpenDetailPage 里的那次读

        return new RightClickProbe(threw, first, secondNull, consumed);
    }
}
