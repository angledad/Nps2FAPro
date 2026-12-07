using NotchPeninsula.Plugins;
using SkiaSharp;

namespace Nps2FA;

/// <summary>
/// 灵动岛上的 2FA 组件。
///
/// ── 交互契约（用户 2026-09-26 明确要求）──────────────────────────────────
/// <list type="bullet">
///   <item><b>左键</b>：展开详情页看验证码 —— 自己调 <see cref="IPluginHost.ToggleDetailPage"/>。
///         详情页展开期间，宿主的左键根本不会派发到组件上（<c>NotchWindow</c> 的
///         <c>HasActiveDetailPage</c> 分支先把这次点击交给详情页并 return），
///         所以这一条实际表现为「左键 = 展开」，收起由鼠标离开自动完成。</item>
///   <item><b>右键</b>：打开配置窗口 —— 在 <see cref="OnRightClick"/> 里自己调
///         <see cref="ITwoFactorHost.OpenConfigWindow"/>。</item>
/// </list>
///
/// ── ⚠️ 右键「只开配置窗口」，靠的是宿主读 DetailPage 的**两次**读取都不落空 ──────
/// 宿主的右键语义是写死的（<c>Core/NotchWindow.cs</c> 的 <c>WM_RBUTTONDOWN</c> 分支），
/// 它一次右键会读到本组件的 <see cref="DetailPage"/> **两遍**：
/// <code>
/// // ① Render/Renderer.Plugin.cs :: DispatchPluginRightClick
/// try { slot.Widget.OnRightClick(); }                       // ← 先广播给我们（我们在这里开配置窗口）
/// if (slot.Widget.DetailPage != null) detailWidgetId = Id;  // ← 第 1 次读：判「有没有详情页」
///
/// // ② Core/NotchWindow.cs
/// if (detailWidget != null) { ExpandPanel(detailWidget); return; }   // 消费掉这次右键
///     // └─ ExpandPanel → PluginHost.OpenDetailPage(Id) → target.DetailPage   ← 第 2 次读：真正取页
/// </code>
/// 这两次读取的**期望值恰好相反**，这正是「右键只开配置、又不弹宿主设置窗口」的解法：
/// <list type="number">
///   <item>第 1 次必须返回**非 null** —— 否则 <c>detailWidget</c> 为 null，宿主不会消费这次右键，
///         而是继续往下走 <c>NativeRightClickTab</c> → <c>ConsoleWindow.Toggle()</c>，
///         把**宿主自己的设置窗口**弹出来（比多开一块详情页更让用户困惑）；</item>
///   <item>第 2 次返回 **null** 即可 —— <c>OpenDetailPage</c> 见 <c>page == null</c> 直接
///         <c>return false</c>，详情页不会被缓存、也就不会展开。而这次右键**早已被消费**
///         （<c>ExpandPanel</c> 的返回值没人看，紧接着就是 <c>return (IntPtr)0</c>），
///         宿主设置窗口同样不会弹出来。</item>
/// </list>
/// 于是最终效果正是用户 2026-09-26 要的：**右键盾牌 = 只打开插件的配置菜单**，
/// 岛体不动、宿主的设置窗口也不弹。两次读取紧挨着发生在同一段调用栈里（中间没有任何绘制），
/// 所以用「只覆盖紧接着的两次读取」的额度表达它，见 <see cref="_detailPageReadsToSuppress"/>。
///
/// 剩下的风险是「额度没被用完」留下的残留：只有当别的插件组件占了插件行、使第 1 次读取
/// 被 <c>if (detailWidgetId == null)</c> 跳过时才会发生。为此 <see cref="OnLeftClick"/> 与
/// <see cref="OnActivate"/> 一进来就把额度清零 —— 左键是下一次读 <see cref="DetailPage"/> 的
/// 唯一入口，清掉它就不可能出现「左键打不开详情页」。
///
/// ── 详情页高度为什么必须「换实例」才会变（2026-09-27）────────────────────
/// 用户要求「详情页高度随内容多少自适应」。难点不在算高度，而在**宿主什么时候来量**：
/// <c>Renderer.RefreshDetailPageState</c> 只在「详情页实例变了」时才重新
/// <c>MeasureWidth/MeasureHeight</c>（同一个实例直接 return），而且宿主的公开接口里
/// **没有**「请重测详情页」这一项。于是「换实例」是唯一能让高度跟着变的通道，
/// 而宿主每次 <c>OpenDetailPage</c> 都会读一遍 <see cref="DetailPage"/> ——
/// 那就是我们唯一的、也是恰好正确的时机（见 <see cref="EnsureDetailPageShape"/>）。
///
/// ⚠️ 这个替换必须**幂等**：条数没变时绝不能换实例（否则每次点击都会把详情页的滚动位置、
/// 悬停状态重置一遍，还会让宿主每帧重测）。所以比较的是「行数」而不是「条数」——
/// 第 8 条及以后行数都是 7（封顶），此时不换实例也不会让面板尺寸变。
///
/// ── 内容 ────────────────────────────────────────────────────────────────
/// <c>[盾牌] 别名  123 456</c> + 底部一条剩余时间进度线。
/// 显示哪一条由偏好「上岛集合」（<see cref="PluginPrefs.IslandAccountIds"/>）决定：
/// <list type="bullet">
///   <item>勾了多条 —— 按列表顺序每 <see cref="PluginPrefs.IslandRotateSeconds"/> 秒轮换一条
///         （用户 2026-10-05 要求：多选轮播）；</item>
///   <item>恰好一条 —— 只显示勾选的那一条（同上，单选）；</item>
///   <item>一条都没勾 —— 旧行为：显示详情页里选中的那条（老用户升级后岛上显示不变）。</item>
/// </list>
///
/// ── 隐私：悬浮才显示（用户 2026-10-05 要求）────────────────────────────
/// 偏好 <see cref="PluginPrefs.HoverToShowCode"/>（默认开）= 平时验证码格显示遮码样式，
/// 只有鼠标悬浮在**本组件上**才明文，移开即恢复。明文的完整条件是：
/// 「岛内显示」开着 ∧ 没开「隐私遮码」∧（悬浮 或 用户关掉了悬浮才显示）。
/// 也就是说「关显示 / 遮码」两个既有开关的优先级更高 —— 它们要求遮码时，悬浮也不明文。
///
/// ★ 为什么悬浮是「组件级」而不是「验证码文字级」★
/// 宿主给收起态组件的唯一悬浮信号是 <see cref="WidgetFrame.IsHovered"/>（鼠标在本组件矩形内，
/// 每帧由宿主传入）；<see cref="IWidget"/> 没有鼠标移动回调，<c>IPluginHost</c> 也不暴露鼠标位置。
/// 组件本身只有约 150 像素宽，「悬浮在码上」与「悬浮在组件上」的实际体验差异可以忽略，
/// 而为精确到字形去 P/Invoke 光标 + 猜窗口原点，换来的是对宿主内部布局的硬编码依赖 —— 不值。
///
/// ── 点击复制（用户 2026-10-05 要求：收起态的验证码也可以复制）──────────
/// 验证码文字那一段单独命中：点它 = 复制当前这条的验证码（即使此刻是遮码态，复制的是**真实码**），
/// 点其余任何位置 = 照旧展开详情页 —— 与详情页「点码复制、点别处打开」是同一条交互规则。
/// 复制后的反馈（提醒文案、失败文案）与详情页 <see cref="TwoFactorDetailPage.ActivateRow"/> 同源
/// （<see cref="CopyCodeWithFeedback"/>），两处不会各说各话。
///
/// ── 宽度为什么可以缓存 ──────────────────────────────────────────────────
/// 宿主的 <c>MeasureWidth</c> 只在「组件注册表版本」变化时调用一次，返回值会被缓存进后续每一帧。
/// 而本组件的宽度只随**别名 / 位数 / 是否有账户**变化 —— 验证码每 30 秒换一次但宽度不变。
/// 所以只要在真正影响宽度的事情发生时（保存了账户、切换了选中项、**轮播换了一条**）调一次
/// <see cref="IPluginHost.InvalidateWidgetLayout"/> 即可。轮播那次由 <see cref="Draw"/> 在检测到
/// 「显示的条目换了」时触发（渲染线程调用是安全的：宿主实现只是锁内自增一个版本号），
/// 否则下一条的别名比上一条长时会被按旧宽度裁掉。
/// </summary>
internal sealed class TwoFactorWidget : IAutoWidthWidget
{
    // ---- 布局常量（逻辑像素）----
    private const float PadLeft = 4f;
    private const float IconSize = 15f;
    private const float IconGap = 7f;
    private const float TitleCodeGap = 8f;
    private const float PadRight = 8f;
    private const float MaxTitleWidth = 96f;

    private const float TitleSize = 12.5f;
    private const float CodeSize = 13.5f;

    private readonly ITwoFactorHost _owner;

    /// <summary>
    /// 详情页实例。★ 不是只读 ★ 内容条数变化时要换一个（见 <see cref="EnsureDetailPageShape"/>）。
    /// </summary>
    private IDetailPage _detailPage;

    /// <summary>当前 <see cref="_detailPage"/> 是按几行造的（-1 = 还没造过）。用来判断要不要换实例。</summary>
    private int _detailRows = -1;

    // 缓存分两层：
    //   数据层（_accounts / _prefs / _islandQueue）—— 按 DataVersion 重建，稳态零分配；
    //   呈现层（_current / _titleText / _codeWidth …）—— 跟随「此刻轮到哪条」（轮播是时间驱动的，
    //   不能挂进 DataVersion 缓存），条目没换时立即返回。
    // 两层都在 _sync 锁内：Draw / MeasureWidth 在渲染线程调用，HitTest / OnLeftClick 在 UI 线程调用，
    // 深拷贝账户数组期间不允许被另一线程看到半成品。临界区都只有取字段与少量字符串操作，无竞争风险。
    private readonly object _sync = new();
    private int _cacheVersion = -1;
    private TwoFactorAccount[] _accounts = Array.Empty<TwoFactorAccount>();
    private PluginPrefs _prefs = new();

    /// <summary>
    /// 「上岛」的记录（勾选集合 ∩ 现有账户，按列表顺序）。空 = 未启用上岛选择，走旧行为
    /// （显示 <see cref="PluginPrefs.SelectedAccountId"/> 指向的那条，没有则第一条）。
    /// </summary>
    private TwoFactorAccount[] _islandQueue = Array.Empty<TwoFactorAccount>();

    private string _currentId = "";          // 呈现层：此刻正在显示的那条（空 = 无）
    private TwoFactorAccount? _current;
    private string _titleText = "";
    private float _titleWidth;
    private float _codeWidth;
    private float _measuredWidth = 60f;

    /// <summary>
    /// 验证码格的命中矩形（相对组件 rect 的逻辑坐标）。
    /// ★ 不可变快照 + volatile 引用 ★：Draw（渲染线程）写、HitTest（UI 线程）读，
    /// 引用赋值是原子的，读到的要么是旧矩形要么是新矩形，绝无撕裂数值 ——
    /// 这是「看起来能点的地方 == 真的能点的地方」在跨线程下的前提。
    /// </summary>
    private sealed class CodeHitBox
    {
        public readonly float Left, Top, Right, Bottom;

        public CodeHitBox(float left, float top, float right, float bottom)
        {
            Left = left; Top = top; Right = right; Bottom = bottom;
        }

        public bool Contains(float x, float y) => x >= Left && x <= Right && y >= Top && y <= Bottom;
    }

    private volatile CodeHitBox? _codeHit;

    public TwoFactorWidget(ITwoFactorHost owner)
    {
        _owner = owner;

        // 构造时就按**当前**条数把详情页的高度定下来。
        // 时钟顺序是安全的：插件 Initialize 里先 _store.Load() 再 new 本组件（见 Nps2FAPlugin）。
        _detailRows = TwoFactorDetailPage.RowsFor(owner.Store.Count);
        _detailPage = new TwoFactorDetailPage(owner, owner.Store.Count);
    }

    /// <summary>
    /// 组件 Id。抽成常量是**刻意**的：详情页的开合要靠 <c>IPluginHost.ToggleDetailPage(Id)</c>，
    /// 而插件类也要把它报给面板（<c>ITwoFactorHost.WidgetId</c>）。
    /// 两处各写一份字符串字面量的话，任何一处手误的症状都是「点了没反应」——这类 bug 极难自查。
    /// </summary>
    public const string WidgetId = "com.nps.twofactor.widget";

    public string Id => WidgetId;

    public string DisplayName => "双因素验证";

    /// <summary>
    /// 详情页。★ 注意它可能是**被刻意压住**的一次读取 ★ 见 <see cref="_detailPageReadsToSuppress"/>；
    /// 另外它会按需要**换一个实例**（内容条数变了 → 面板高度要跟着变）★ 见 <see cref="EnsureDetailPageShape"/>。
    /// </summary>
    public IDetailPage? DetailPage
    {
        get
        {
            EnsureDetailPageShape();

            if (_detailPageReadsToSuppress > 0)
            {
                bool suppress = _detailPageReadsToSuppress == 1;
                _detailPageReadsToSuppress--;

                // 第 1 次读（判「有没有详情页」）返回真页；第 2 次读（OpenDetailPage 取页）返回 null。
                if (suppress) return null;
            }

            return _detailPage;
        }
    }

    /// <summary>
    /// 条数变化时把详情页**换成新实例**，让宿主重新测量尺寸（高度因此随内容自适应）。
    ///
    /// ★ 为什么这件事只能在这里做 ★ 见类注释：宿主只在实例变化时测量一次尺寸，
    /// 而这个属性正是宿主唯一的「取详情页」入口 —— 换在这里，宿主拿到的就是新尺寸，
    /// 面板从展开的第一帧起就是对的，不会出现「先按旧高度撑开、下一帧再跳一下」。
    ///
    /// ★ 为什么不每次读都换 ★ 换实例会丢掉滚动位置与「已复制」之类的瞬时状态，
    /// 还会让宿主重测一次尺寸。所以只在**行数真的变了**时换（行数封顶 7，第 8 条起不再换）。
    ///
    /// ★ 来不及换的那一帧怎么办 ★ 条数变化只可能来自配置窗口（另一个窗口），而那时鼠标早已
    /// 离开岛体、详情页已按 <see cref="TwoFactorDetailPage.AutoCollapseDelay"/> 收起来了；
    /// 万一真的在展开状态下变了，本页绘制时用的行数仍是**实例自己的行数**（而不是当前条数），
    /// 所以画面只会「暂时按旧行数显示 + 分页」，不会被画到岛体之外去。
    /// </summary>
    private void EnsureDetailPageShape()
    {
        RefreshDataCache();

        int rows = TwoFactorDetailPage.RowsFor(_accounts.Length);
        if (rows == _detailRows) return;

        // 滚动位置接着走：条数一变就把列表弹回顶部，用户会以为自己滚错了地方
        int scroll = _detailPage is TwoFactorDetailPage old ? old.ScrollRow : 0;

        _detailRows = rows;
        _detailPage = new TwoFactorDetailPage(_owner, _accounts.Length, scroll);
    }

    /// <summary>当前详情页实例（验证工程用它断言「换实例 / 没换实例」）。</summary>
    internal IDetailPage ProbeDetailPageInstance => _detailPage;

    /// <summary>
    /// 还允许返回几次「真的详情页」——右键时置为 2，随后每被读一次减 1，见类注释的时序说明。
    /// 值为 2 时第 1 次读返回真页、第 2 次返回 null；为 0 时一切照常。
    /// </summary>
    private int _detailPageReadsToSuppress;

    /// <summary>不接收文件拖入 —— 往一个验证码组件上拖文件没有任何合理语义。</summary>
    public bool AcceptsFileDropWhenCollapsed => false;

    // ====================================================================
    // 测量
    // ====================================================================

    /// <summary>
    /// AutoWidth 协议：扇区只描述「由哪几块组成」—— 盾牌图标、别名、验证码三段，
    /// 宽度由宿主按盒子实测并加两侧留白。文字块用固定宽度盒子（本组件自己量的宽度），
    /// 因为别名要逐字符回退字体，宿主单字体测量与我们的绘制不是同一份口径。
    /// </summary>
    public Box? Layout(float availableHeight)
    {
        RefreshDataCache();
        RefreshPresentation(Totp.NowUnixSeconds());

        lock (_sync)
        {
            // 用真实要画的串来量，而不是估算：中文别名与数字的宽度差得很多，
            // 估算出来的宽度会让文字被裁或留一大块空白。
            using var paint = PluginFonts.TextPaint(TitleSize);
            float titleWidth = string.IsNullOrEmpty(_titleText) ? 0f : MeasureWidthCached(paint, _titleText);

            var parts = new List<Box>(8)
            {
                WidgetKit.Gap(PadLeft),
                WidgetKit.Icon(IconSize),
                WidgetKit.Gap(IconGap),
            };
            if (titleWidth > 0f)
            {
                parts.Add(WidgetKit.Icon(titleWidth));
                parts.Add(WidgetKit.Gap(TitleCodeGap));
            }
            if (_codeWidth > 0f) parts.Add(WidgetKit.Icon(_codeWidth));
            parts.Add(WidgetKit.Gap(PadRight));

            // 极小值兜底：至少能看清盾牌图标
            return WidgetKit.Min(52f, WidgetKit.Row(parts.ToArray()));
        }
    }

    /// <summary>老协议兜底：宿主只在 <see cref="Layout"/> 抛异常时才会问到它，与 AutoWidth 同口径。</summary>
    public float MeasureWidth(float availableHeight)
    {
        float width = WidgetKit.Measure(Layout(availableHeight));
        _measuredWidth = width;
        return width;
    }

    /// <summary>量一个串的宽度（字体先定好，再量 —— 顺序错了会得到另一个字体的宽度）。</summary>
    private static float MeasureWidthCached(SKPaint paint, string text)
    {
        PluginFonts.Fit(paint, text);
        return paint.MeasureText(text);
    }

    // ====================================================================
    // 绘制
    // ====================================================================

    public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
    {
        // 槽位左右各有 AutoPadX 留白：排版统一以内容区为基准，盒子与绘制同一份口径。
        rect = WidgetKit.ContentRect(rect);

        RefreshDataCache();
        long now = Totp.NowUnixSeconds();   // 同一帧里所有时间判定用同一时刻（轮播窗口边界上不许自相矛盾）

        // 轮播换了一条 → 宽度多半变了 → 必须让宿主重测，否则长别名的后几条会被按旧宽度裁掉。
        // 渲染线程调用是安全的（宿主实现只是锁内自增版本号，见 InvalidateWidgetLayout）。
        if (RefreshPresentation(now))
        {
            try { _owner.Host.InvalidateWidgetLayout(); }
            catch { /* 宿主通道异常不该打断绘制；宽度按旧值显示，下一次换条还会再试 */ }
        }

        byte alpha = frame.Alpha;
        // 盾牌、别名、验证码各自按身后的底色取色：三者宽度与位置都不同，背后的背景也可能不同。
        // 取色点交给宿主逐元素网格（PluginTone），实体 / 亚克力 / 液态玻璃同一套口径。
        var textColor = frame.Theme.TextColor.WithAlpha(alpha);
        var subColor = frame.Theme.SubTextColor.WithAlpha(alpha);
        var shieldRect = new SKRect(rect.Left + PadLeft, rect.Top, rect.Left + PadLeft + IconSize, rect.Bottom);

        // 文字基线：按「整块内容自己的包围盒」居中，再叠加宿主的文字偏移
        var textRect = new SKRect(rect.Left, rect.Top + frame.TextOffsetY, rect.Right, rect.Bottom + frame.TextOffsetY);

        float x = rect.Left + PadLeft;

        // ① 盾牌图标：有账户时用绿色系（「有东西在里面」），没账户时用灰色（「还没配」）；
        //    色彩语义保留，只在对比度不够时压暗 / 提亮（AccentColor），不洗成纯黑白
        using (var iconPaint = new SKPaint { IsAntialias = true })
        {
            iconPaint.Color = PluginTone.AccentColor(canvas, shieldRect,
                (_accounts.Length > 0 ? new SKColor(76, 175, 80) : new SKColor(140, 140, 140)).WithAlpha(alpha));
            IslandDraw.DrawShield(canvas, x + IconSize / 2f, rect.MidY + frame.TextOffsetY, IconSize, iconPaint);
        }
        x += IconSize + IconGap;

        // ② 别名
        if (!string.IsNullOrEmpty(_titleText))
        {
            using var titlePaint = PluginFonts.TextPaint(TitleSize);
            titlePaint.Color = textColor;
            PluginFonts.Fit(titlePaint, _titleText);
            PluginTone.DrawText(canvas, frame.Theme, _titleText, x,
                TextLayout.VerticallyCenteredBaseline(titlePaint, textRect, _titleText), titlePaint);
            x += _titleWidth + TitleCodeGap;
        }

        // ③ 验证码 + 剩余时间进度线
        if (_current != null)
        {
            float ratio = Totp.RemainingRatio(_current.Kind, _current.Period, now);

            // ★ 文字与「该用哪种颜色语义」都来自 ComposeCodeText ★
            //   而不是在这里再判一遍：验证工程断言的就是同一个方法，
            //   两处各写一套判断必然会随改动慢慢分叉（而这正是没人会发现的 bug）。
            //   悬浮态用宿主每帧传入的 frame.IsHovered（见类注释：组件级悬浮的取舍）。
            CodeSlot slot = ComposeCodeText(now, frame.IsHovered);

            SKColor codeColor = slot.Tone switch
            {
                CodeTone.Masked => subColor,
                CodeTone.Unavailable => MissingCodeColor.WithAlpha(alpha),
                _ => ratio <= IslandDraw.WarnRatio
                    ? IslandDraw.ProgressColor(ratio).WithAlpha(alpha)
                    : textColor,
            };

            using var codePaint = PluginFonts.TextPaint(CodeSize);
            codePaint.Color = codeColor;
            PluginFonts.Fit(codePaint, slot.Text);
            float baseline = TextLayout.VerticallyCenteredBaseline(codePaint, textRect, slot.Text);
            // 语义色（算不出码的红 / 马上过期的红）保留色相，只修正对比度；常规码与遮码走黑白 / 灰
            if (slot.Tone == CodeTone.Unavailable || (slot.Tone == CodeTone.Normal && ratio <= IslandDraw.WarnRatio))
                PluginTone.DrawAccentText(canvas, frame.Theme, slot.Text, x, baseline, codePaint);
            else
                PluginTone.DrawText(canvas, frame.Theme, slot.Text, x, baseline, codePaint, sub: slot.Tone == CodeTone.Masked);

            // 命中矩形：跨线程交给 HitTest（UI 线程）。不可变快照 + volatile 引用，见字段说明。
            // 条目没换时几何逐字段相同 → 不分配新快照（稳态渲染零垃圾）。
            var fresh = new CodeHitBox(x, rect.Top, x + _codeWidth, rect.Bottom);
            var existing = _codeHit;
            if (existing is null
                || !existing.Left.Equals(fresh.Left) || !existing.Right.Equals(fresh.Right)
                || !existing.Top.Equals(fresh.Top) || !existing.Bottom.Equals(fresh.Bottom))
            {
                _codeHit = fresh;
            }

            // 进度线画在组件的下缘（含一点点内缩，免得压到岛体圆角）
            var lineRect = new SKRect(rect.Left, rect.Bottom - 3f, rect.Right, rect.Bottom);
            IslandDraw.DrawProgressUnderline(canvas, rect, ratio,
                PluginTone.AccentColor(canvas, lineRect, IslandDraw.ProgressColor(ratio).WithAlpha(alpha)), PadLeft);
        }
        else
        {
            _codeHit = null;
        }
    }

    // ====================================================================
    // 内容组装（Draw 与独立验证工程共用同一份判断）
    // ====================================================================

    /// <summary>算不出验证码时的占位符。用破折号而不是留空 —— 空白看起来像「宽度算错了」。</summary>
    private const string MissingCodeMark = "———";

    /// <summary>算不出验证码时的警示色（与 <see cref="IslandDraw.ProgressColor"/> 的「马上过期」同族）。</summary>
    private static readonly SKColor MissingCodeColor = new(255, 99, 113);

    /// <summary>别名格此刻显示的文本（已按最大宽度截断；验证工程用它断言「岛上显示的是哪一条」）。</summary>
    internal string CurrentTitle
    {
        get
        {
            RefreshDataCache();
            RefreshPresentation(Totp.NowUnixSeconds());
            lock (_sync) return _titleText;
        }
    }

    /// <summary>是否处于「不明文显示验证码」状态（永久遮码：用户关了岛内显示，或开了遮码）。
    /// 「悬浮才显示」带来的暂时遮码不算 —— 它随鼠标进出来去，另有 <see cref="ComposeCodeText"/> 判定。</summary>
    internal bool IsCodeMasked
    {
        get
        {
            RefreshDataCache();
            lock (_sync) return !_prefs.IslandShowCode || _prefs.MaskCodes;
        }
    }

    /// <summary>
    /// 验证码格此刻该显示什么 —— **唯一的组装点**。<see cref="Draw"/> 直接使用它的返回值调
    /// <c>DrawText</c>，所以「验证工程读到的」与「岛上画出来的」必定是同一个字符串。
    ///
    /// ★ 为什么必须留这个观测口 ★ 「岛上显示的是**哪一条**记录的验证码」无法从外部观测：
    /// SkiaSharp 的 <c>SKCanvas.DrawText</c> 不是虚方法（子类覆写不了，已实测），
    /// <c>SKPicture</c> 序列化出的 SKP 也只保留字形、不保留原文（同样实测过）。
    /// 而这恰恰是「算法算对了、绘制也没崩，却画的是另一条记录」这类**接线错误**唯一会暴露的地方，
    /// 所以把组装动作抽成单一方法，而不是让验证工程把它重写一遍（重写的那份一改就失真）。
    ///
    /// <para>
    /// 调用前会先 <see cref="RefreshDataCache"/>（幂等：数据版本没变时立即返回），
    /// 因此不必假定调用方已经先画过一帧。显示哪一条按 <paramref name="nowUnixSeconds"/>
    /// 处于哪个轮播窗口来定（见 <see cref="EntryAt"/>）。
    /// </para>
    /// </summary>
    /// <param name="nowUnixSeconds">要计算的时刻。宿主运行时传当前时刻；验证工程传确定的时刻，
    /// 才能把「画出来的码」与 RFC 6238 算出的码逐位对上。</param>
    /// <param name="widgetHovered">鼠标此刻是否悬浮在本组件上（宿主每帧经 <c>WidgetFrame.IsHovered</c> 传入）。
    /// 「悬浮才显示」开启时，未悬浮 = 遮码。</param>
    internal CodeSlot ComposeCodeText(long nowUnixSeconds, bool widgetHovered)
    {
        RefreshDataCache();

        lock (_sync)
        {
            // ★ 由 (now, hovered) 完全决定，不读呈现缓存里的 _current ★
            // 呈现缓存（别名/宽度）由 Draw 驱动；若这里也用 _current，验证工程不画帧直接调
            // 本方法时「此刻轮到哪条」就会停留在上一次 Draw 的时刻 —— 组装点必须是纯函数。
            var entry = EntryAt(nowUnixSeconds);
            if (entry == null) return new CodeSlot("", CodeTone.Normal);

            if (!_prefs.IslandShowCode || _prefs.MaskCodes)
                return new CodeSlot(IslandDraw.MaskCode(entry.Kind), CodeTone.Masked);
            if (_prefs.HoverToShowCode && !widgetHovered)
                return new CodeSlot(IslandDraw.MaskCode(entry.Kind), CodeTone.Masked);

            string code = entry.CodeAt(nowUnixSeconds);
            return string.IsNullOrEmpty(code)
                ? new CodeSlot(MissingCodeMark, CodeTone.Unavailable)
                : new CodeSlot(IslandDraw.FormatCode(code, entry.Kind), CodeTone.Normal);
        }
    }

    /// <summary>旧签名：等价于「悬浮着」（允许明文）—— 既有断言与「岛内常显」的语义保持一致。</summary>
    internal CodeSlot ComposeCodeText(long nowUnixSeconds) => ComposeCodeText(nowUnixSeconds, widgetHovered: true);

    /// <summary>验证码格该用的**颜色语义**（具体色值由 <see cref="Draw"/> 按当前主题换算）。</summary>
    internal enum CodeTone
    {
        /// <summary>正常显示；颜色随剩余时间在「常规 / 琥珀 / 警示」之间切换。</summary>
        Normal,

        /// <summary>用户主动要求不明文显示（关掉岛内显示或开了遮码），用次要色。</summary>
        Masked,

        /// <summary>这条记录的验证码算不出来（密钥非法），用警示色占位。</summary>
        Unavailable,
    }

    /// <summary>验证码格此刻的绘制内容。</summary>
    internal readonly record struct CodeSlot(string Text, CodeTone Tone);

    // ====================================================================
    // 交互
    // ====================================================================

    public WidgetHit HitTest(float x, float y, SKRect rect)
    {
        if (x < 0 || x > rect.Width || y < 0 || y > rect.Height) return WidgetHit.None;

        // 验证码那一段单独命中（用户 2026-10-05：收起态的验证码也可以复制）。
        // 矩形由 Draw（渲染线程）以不可变快照写出 —— 「看起来能点的地方 == 真的能点的地方」。
        var hit = _codeHit;
        if (hit is not null && hit.Contains(x, y)) return new WidgetHit("copy-code");

        return new WidgetHit("toggle");
    }

    /// <summary>验证码格的命中动作名。抽成常量：HitTest 与 OnLeftClick 两处各写字面量的话，手误的症状就是「点了没反应」。</summary>
    internal const string CopyCodeAction = "copy-code";

    /// <summary>
    /// 左键：点在验证码上 = 复制当前这条的码；点在其余任何位置 = 展开详情页（已展开则收起 ——
    /// 但详情页开着时宿主的左键不会走到这里，见类注释）。
    /// 用 <c>ToggleDetailPage</c> 而不是 <c>OpenDetailPage</c>：前者是宿主 API 文档里
    /// 钦定的「左键想和右键一样」的写法，也自带「这个组件没详情页」的兜底 false。
    /// </summary>
    public void OnLeftClick(string? action, float x, float y)
    {
        // ★ 先把右键留下的抑制额度清掉 ★ 左键是「下一次读 DetailPage」的唯一入口
        //   （宿主 ToggleDetailPage(Id) → OpenDetailPage(Id) → target.DetailPage）。
        //   不清的话，万一上一次右键的额度没用完，这一次左键就会读到 null、表现为「点了没反应」。
        _detailPageReadsToSuppress = 0;

        if (action == CopyCodeAction)
        {
            try { CopyCurrentCode(); }
            catch (Exception ex) { _owner.Notify("双因素验证", $"复制验证码失败：{ex.Message}"); }
            return;
        }

        try { _owner.Host.ToggleDetailPage(Id); }
        catch (Exception ex) { _owner.Notify("双因素验证", $"打开详情页失败：{ex.Message}"); }
    }

    /// <summary>
    /// 复制「此刻显示的这条」的验证码并给出反馈 —— 独立验证工程对它断言的文案与
    /// 详情页 <see cref="TwoFactorDetailPage.ActivateRow"/> 一字不差（同一份反馈语义）。
    /// ★ 遮码态复制的是**真实码** ★ 界面遮码防的是「被看见」，不是「被使用」。
    /// </summary>
    internal void CopyCurrentCode()
    {
        RefreshDataCache();
        long now = Totp.NowUnixSeconds();
        TwoFactorAccount? account;
        lock (_sync) account = EntryAt(now);
        if (account is null) return;

        CopyCodeWithFeedback(_owner, account, now);
    }

    /// <summary>
    /// 「复制一条验证码 + 反馈」的公共实现：详情页点行复制与岛组件点码复制都走这里，
    /// 文案只此一份 —— 两处各写一套的话，「密钥非法」「剪贴板被占用」迟早说出两种话。
    /// </summary>
    internal static void CopyCodeWithFeedback(ITwoFactorHost owner, TwoFactorAccount account, long now)
    {
        string code = account.CodeAt(now);
        if (string.IsNullOrEmpty(code))
        {
            owner.Notify("双因素验证", $"{account.Title} 的密钥无法解析，请到配置里检查");
            return;
        }

        bool ok = owner.CopyToClipboard(code);

        if (ok && owner.Store.PrefsSnapshot().NotifyOnCopy)
        {
            // 提醒里给出分组后的码，用户能顺便核对剪贴板里的是不是这一条
            owner.Notify($"{account.Title} 验证码已复制", IslandDraw.FormatCode(code, account.Kind));
        }
        else if (!ok)
        {
            owner.Notify("双因素验证", "复制失败：剪贴板被其它程序占用，请稍后再试");
        }
    }

    /// <summary>
    /// 右键：打开（或激活）配置窗口，并且**只**做这一件事。
    ///
    /// 这里先把 <see cref="DetailPage"/> 设成「接下来两次读取：真页、null」，
    /// 宿主紧接着的两次读取正好落在这上面 —— 第 1 次让它消费掉这次右键（不弹宿主的设置窗口），
    /// 第 2 次让详情页不展开。完整时序与理由见类注释的「⚠️」一段。
    ///
    /// <c>OpenConfigWindow</c> 内部已经全程 try/catch 并会弹提醒说明失败原因，
    /// 外面这一层是防它未来被改坏 —— 一次右键不该让宿主的消息循环看到异常。
    /// </summary>
    public void OnRightClick()
    {
        _detailPageReadsToSuppress = 2;

        try { _owner.OpenConfigWindow(); }
        catch (Exception ex) { _owner.Notify("双因素验证", $"打开配置窗口失败：{ex.Message}"); }
    }

    public void OnActivate(IPluginHost host)
    {
        // 宿主给了新通道，但本组件通过 <see cref="ITwoFactorHost"/> 拿服务，
        // 这里只做两件事：强制下次重算缓存（插件可能刚热重载过）、清掉右键留下的抑制额度。
        _cacheVersion = -1;
        _detailPageReadsToSuppress = 0;
    }

    public void OnDeactivate()
    {
        // 宿主在插件被禁用 / 重载 / 卸载时会调到这里（PluginHost.UnregisterPlugin 逐个调
        // 已注册组件的 OnDeactivate）。本插件的配置窗口是自己建的、宿主不知道，
        // 必须在这里主动关 —— 否则会作为幽灵窗口留在屏幕上，直到宿主进程退出。
        try { _owner.CloseTransientUi(); } catch { /* 停用流程不该因清理失败而中断 */ }

        // 退订宿主设置事件：宿主的事件是进程级强引用，不退订则禁用后整个插件实例都不会被回收。
        try { _owner.DetachHost(); } catch { /* 同上 */ }

        _detailPageReadsToSuppress = 0;
    }

    // ====================================================================
    // 缓存（数据层 + 呈现层，都在 _sync 锁内 —— 见字段区说明）
    // ====================================================================

    /// <summary>
    /// 数据层：数据没变时**完全不碰存储**（渲染线程每帧调用，深拷贝整个账户数组会白白产生垃圾）。
    /// </summary>
    private void RefreshDataCache()
    {
        lock (_sync)
        {
            int version = _owner.DataVersion;
            if (version == _cacheVersion) return;

            _cacheVersion = version;
            _accounts = _owner.Store.Snapshot();
            _prefs = _owner.Store.PrefsSnapshot();
            _islandQueue = BuildIslandQueue();
        }
    }

    /// <summary>
    /// 把偏好里的逗号分隔 Id 集合解析成「实际存在的账户、按列表顺序」的轮播队列。
    /// 指向已删除账户的 Id 静默忽略；一个都没命中 = 空队列 = 旧行为。
    /// </summary>
    private TwoFactorAccount[] BuildIslandQueue()
    {
        string raw = _prefs.IslandAccountIds;
        if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<TwoFactorAccount>();

        var wanted = new HashSet<string>(
            raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
            StringComparer.Ordinal);

        return _accounts.Where(a => wanted.Contains(a.Id)).ToArray();
    }

    /// <summary>
    /// 「此刻该显示哪一条」—— 轮播与旧行为的**唯一切换点**（锁内调用，调用方必须已持有 _sync）。
    /// <list type="bullet">
    ///   <item>上岛队列非空：按 <see cref="PluginPrefs.IslandRotateSeconds"/> 秒轮换
    ///         （用整数除法对齐时刻，同一个 5 秒窗口内永远返回同一条）；</item>
    ///   <item>队列为空（用户没勾任何条目）：旧行为 —— 详情页选中的那条，没有则第一条。</item>
    /// </list>
    /// </summary>
    private TwoFactorAccount? EntryAt(long nowUnixSeconds)
    {
        if (_islandQueue.Length > 0)
        {
            int index = (int)(nowUnixSeconds / PluginPrefs.IslandRotateSeconds % _islandQueue.Length);
            return _islandQueue[index];
        }

        return _accounts.FirstOrDefault(a => a.Id == _prefs.SelectedAccountId) ?? _accounts.FirstOrDefault();
    }

    /// <summary>
    /// 呈现层：让别名 / 宽度缓存跟上「此刻该显示的那条」。条目没换时立即返回 false（稳态零开销）。
    /// 返回 true = 换了条目（宽度多半变了，调用方应请求宿主重测布局）。
    /// </summary>
    private bool RefreshPresentation(long nowUnixSeconds)
    {
        lock (_sync)
        {
            var entry = EntryAt(nowUnixSeconds);
            string id = entry?.Id ?? "";
            if (id == _currentId) return false;

            _currentId = id;
            _current = entry;

            using var titlePaint = PluginFonts.TextPaint(TitleSize);
            using var codePaint = PluginFonts.TextPaint(CodeSize);

            if (_current == null)
            {
                _titleText = _accounts.Length == 0 ? "2FA 未配置" : "";
                _titleWidth = string.IsNullOrEmpty(_titleText) ? 0f : MeasureWidthCached(titlePaint, _titleText);
                _codeWidth = 0f;
                return true;
            }

            _titleText = IslandDraw.Truncate(titlePaint, _current.Title, MaxTitleWidth);
            _titleWidth = MeasureWidthCached(titlePaint, _titleText);

            // 用「真实位数」的样本串量宽：位数变了宽度就变，而位数只会随账户编辑而变（版本会自增）
            string sample = IslandDraw.FormatCode(
                new string('0', _current.Kind == OtpKind.Steam ? Totp.SteamDigits : _current.Digits),
                _current.Kind);
            _codeWidth = MeasureWidthCached(codePaint, sample);
            return true;
        }
    }
}
