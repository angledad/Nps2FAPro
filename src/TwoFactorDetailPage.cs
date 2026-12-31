using NotchPeninsula.Plugins;
using SkiaSharp;

namespace Nps2FA;

/// <summary>
/// **左键**点岛内组件后展开的**详情页** —— 「查看多个 2FA 验证码」就在这里。
///
/// ── 为什么必须用详情页而不是配置窗口（用户明确要求）──────────────────────
/// 配置窗口是「编辑密钥」的地方，属于低频、需要键盘的操作；
/// 而「看一眼验证码」是**每次登录都要做、要求三步之内完成**的高频操作。
/// 详情页挂在岛体上、左键即出、鼠标离开自动收起，正好匹配这个节奏；
/// 让它去开一个独立窗口（哪怕再加一个「关闭」动作）就是多一步、多一份注意力成本。
///
/// ── 坐标契约（踩过的坑，务必先读）──────────────────────────────────────
/// <see cref="Draw"/> 收到的 <c>rect</c> 是**窗口绝对坐标**，不是 (0,0) 起：
/// 宿主 <c>Renderer.cs</c> 的详情页分支是
/// <c>new SKRect(left, 0f, left + currentWidth, currentHeight)</c>，其中
/// <c>left = islandLeft + leftPluginBlock</c>、<c>islandLeft = (WINDOW_WIDTH - currentWidth) / 2</c>。
/// 岛体窗口宽 2000（<c>MAX_ISLAND_WIDTH</c> 1920 + 80），展开成 460 时 <c>left</c> 就是 <b>770</b>。
/// 而宿主紧接着就 <c>ClipPath</c> 到岛体圆角路径上 —— 内容必须画在 rect 内部，
/// 画在 rect 外面（比如从画布原点开始）会被**整块剪掉**。
/// 这正是「岛体确实撑成了 460×306、里面却什么都没有」的成因，见 <see cref="ComputeTransform"/>。
///
/// ── 为什么自己实现点击而不用 HitTest / OnAction ──────────────────────────
/// 宿主在左键**按下**时会同时调 <c>HitTest/OnAction</c> 与 <c>OnMouseDown</c>。
/// 若用 <c>OnAction</c> 触发「复制」，那么「按下 → 拖动滚动列表」这个动作会在按下的瞬间
/// 就把当前行复制走 —— 用户只是想滚一下列表，剪贴板却被换掉了。
/// 所以这里让 <see cref="HitTest"/> 恒返回 <see cref="WidgetHit.None"/>（自动退出老那套），
/// 全部走 <c>OnMouseDown/Move/Up</c>：按下只记位置，抬起时才判定「是点击还是拖动」。
///
/// ── 命中范围：**只有验证码那一段**（用户 2026-09-27 明确要求）────────────────
/// 用户原话：「左键触发复制的范围太多了 我想要的是只点击验证码复制即可 点其他的位置均打开详情页」。
/// 原实现是「落点落在某个 slot 里就算点了那一行」，而 slot 是用
/// <c>(int)((y - ListTop) / RowHeight)</c> 算出来的 —— 这个划分比**看见的那一行大一圈**：
/// 行与行之间的 4 像素空隙、每一行上下各 4 像素的边距，全都算「点在那一行上」。
/// 于是点在别名 / 账号旁边的空白里，验证码也会被复制走（用户说的「范围太多」）。
///
/// 同一段逻辑的另一面是「该有反应的地方没反应」：最后一行下方还有 12 像素
/// （以旧版 4 行为例：<c>ListBottom</c> = 278 减去 4×<c>RowHeight</c> = 224、再减去 <c>ListTop</c> = 42），
/// 落在那一小条上算出的 <c>slot</c> 等于行数、被 <c>slot &gt;= _rows</c> 拦掉 —— 那里什么都不会发生。
/// 现在它会落到下面的规则 ② 上，表现为「打开详情页」。
///
/// 现在的规则只有两条：
/// <list type="number">
///   <item>落在验证码那一段**字形**上（含一点点内边距）→ 复制这一条，并把它设为岛上显示；</item>
///   <item>其余任何位置（别名、账号、行内空白、行间空隙、页头页脚的非按钮区）→
///        不复制任何东西，只保证「详情页是开着的」（<see cref="IPluginHost.OpenDetailPage"/>，
///        本页已开着时宿主直接返回、不会重放展开动画）。</item>
/// </list>
/// ★ 关键约束：「看起来能点的地方」必须等于「真的能点的地方」★
/// 所以这段矩形的计算只有一处 —— <see cref="LayoutCode"/>，绘制时的悬停底衬、
/// 绘制文字的位置、命中判定三件事都用它的返回值。分头算的结果是没有报错、
/// 只是用户点不动（见 <see cref="DrawRows"/> 里那段说明）。
///
/// ── 尺寸与动画（2026-09-27 改：高度随内容自适应）────────────────────────
/// <list type="bullet">
///   <item><b>宽度固定 460</b>：宽度由「别名 + 验证码 + 剩余秒数」这几列决定，与条数无关；</item>
///   <item><b>高度按条数算</b>：<see cref="HeightFor"/> = 表头 + 条数 × 行高 + 页脚余量，
///         1 条时矮（138）、4 条时与旧版固定高度一致（306）、7 条及以上封顶 474
///         （宿主把详情页高度夹在 48~480 之间，而 7 行正好是 480 装得下的最大行数）。</item>
/// </list>
///
/// ★ 自适应该怎么落地：容量随实例固定，而不是每帧重算 ★
/// 宿主只在「详情页**实例**变化」时测量一次尺寸（<c>Renderer.RefreshDetailPageState</c>：
/// 同一个实例直接 return，只有变成 null 或换了个实例才重新 Measure），
/// 而且宿主的公开接口里**没有**「请重测详情页」这一项。于是：
/// <list type="number">
///   <item>本页把「能显示几行」在**构造时定死**（<see cref="Rows"/>），绘制、滚动、命中的行数
///         全部用它 —— 于是「画出来的行数」与「宿主量到的高度」永远一致，
///         不会出现「按新条数画、装进旧高度里」而被岛体圆角裁掉一半；</item>
///   <item>条数变化时由 <see cref="TwoFactorWidget"/> **换一个新实例**（并带上原来的滚动位置），
///         宿主下一次读 <c>DetailPage</c> 就会量到新高度。这是宿主 API 下唯一能让尺寸跟着变的通道。</item>
/// </list>
/// 因此「条数超过 <see cref="MaxRows"/>」的表现是**在列表内滚动**（页脚出现翻页箭头 + 页码），
/// 而不是继续把面板撑高。
///
/// 展开动画期间 <c>rect</c> 是插值尺寸，因此排版一律按设计尺寸算、绘制时整体缩放
/// （见 <see cref="ComputeTransform"/>），否则每帧重排会让展开动画看起来在「跳」。
/// </summary>
internal sealed class TwoFactorDetailPage : IDetailPage
{
    // ---- 设计尺寸（逻辑像素）----
    /// <summary>面板宽度（固定，与内容无关；为「三连」快捷按钮预留空间）。</summary>
    public const float PanelWidth = 500f;

    private const float PadX = 14f;
    private const float HeaderHeight = 40f;
    private const float RowHeight = 56f;
    private const float RowInner = 48f;
    private const float FooterHeight = 28f;
    private const float ListTop = HeaderHeight + 2f;

    /// <summary>每行「三连」快捷按钮几何（位于验证码左侧，不与验证码点击区重叠）。</summary>
    private const float ComboButtonWidth = 44f;
    private const float ComboButtonHeight = 24f;
    private const float ComboButtonRightInset = 140f;

    /// <summary>最后一行下方到列表区底部的额外留白（旧版固定高度里那 12 像素，原样保留）。</summary>
    private const float ListPadBottom = 12f;

    /// <summary>
    /// 最多同时显示几行。★ 由宿主的硬上限反推得到 ★
    /// 宿主把详情页高度夹在 <c>MIN_DETAIL_HEIGHT</c>(48) ~ <c>MAX_DETAIL_HEIGHT</c>(480) 之间，
    /// 而 7 行需要 474 —— 8 行就会超过 480 被宿主编掉，那时候「多出来的第 8 行」会画在面板之外
    /// 被岛体圆角整块裁掉（不是崩溃，但看起来像渲染坏了）。所以封顶 7 行，再多的靠滚动看。
    /// </summary>
    public const int MaxRows = 7;

    /// <summary>行矩形相对 <see cref="ListTop"/> 的下移量 —— 上下各留 4 像素行间距。</summary>
    private const float RowInset = 4f;

    // ---- 验证码那一段的几何（★ 绘制与命中共用，必须只有一份 ★）----
    /// <summary>
    /// 验证码右边缘到行右边缘的距离 = 14（行内边距）+ 44（让出右侧那列「剩余秒数 / 已复制」）。
    /// 绘制文字与算命中矩形都必须用它，否则「画在哪」与「点得中在哪」会各算一套。
    /// </summary>
    private const float CodeRightInset = 58f;

    /// <summary>验证码基线相对行顶的偏移（绘制与命中都用它）。</summary>
    private const float CodeBaselineOffset = 21f;

    /// <summary>
    /// 命中矩形在验证码**左侧**再外扩这么多。
    /// ★ 右侧刻意不外扩 ★ 外扩会碰到右边那列「剩余秒数」——而按用户的要求，
    /// 点秒数应当算「其他位置」（打开详情页），不是复制。
    /// </summary>
    private const float CodeHitPadX = 8f;

    /// <summary>命中矩形在字形上下各外扩这么多 —— 手点得容易些，又不会溢出到相邻行。</summary>
    private const float CodeHitPadY = 6f;

    /// <summary>
    /// 密钥不可解析时画在验证码位上的占位文本。
    /// 提成常量是为了让命中矩形能跟着它算（否则「点不到那三个字」又是一处点不动）。
    /// </summary>
    private const string InvalidCodeText = "密钥无效";
    private const string NoTwoFactorText = "无 2FA";

    /// <summary>占位文本与「快过期」同一族红色，用户一眼能认出是「这条坏了」。</summary>
    private static readonly SKColor InvalidCodeColor = new(255, 99, 113);

    // ---- 按钮几何 ----
    private const float ButtonHeight = 24f;
    private const float ConfigButtonWidth = 60f;
    private const float MaskButtonWidth = 86f;
    private const float ButtonGap = 8f;
    private const float NavButtonWidth = 24f;
    private const float NavButtonHeight = 20f;

    // ---- 字号 ----
    private const float TitleSize = 13.5f;
    private const float RowTitleSize = 12.5f;
    private const float RowSubSize = 10.5f;
    private const float CodeSize = 15.5f;
    private const float SmallSize = 10.5f;

    /// <summary>拖动超过这个距离就算「滚动」，不再当作点击。</summary>
    private const float DragThreshold = 6f;

    /// <summary>
    /// 鼠标离开后多久自动收起 —— **3 秒**（用户 2026-09-26 明确要求：「失去焦点的情况下只需要持续3秒即可」）。
    ///
    /// 宿主默认只有 0.9 秒，对「看一眼码 / 顺手复制」这类动作来说鼠标刚移开就没了；
    /// 3 秒足够完成「看码 → 抬手去点浏览器」，又不至于在屏幕上挂着碍事。
    /// 宿主会把正值夹在 500ms ~ 60s 之间（<c>Renderer.ActiveDetailCollapseDelayMs</c>），3 秒落在区间内、原样生效。
    ///
    /// 也不选「永不收起」：那一档会连「点到岛外」都不收，用户点浏览器时面板会一直挂着，
    /// 既挡住内容又不会自己消失，只能回岛上右键才能关掉。
    ///
    /// 另外这一档顺带收敛了右键的副作用：右键会同时打开配置窗口（并因宿主语义再展开本详情页，
    /// 见 <see cref="TwoFactorWidget"/> 类注释），用户鼠标移向配置窗口后 3 秒岛体就自己收干净了。
    /// </summary>
    public TimeSpan AutoCollapseDelay => TimeSpan.FromSeconds(3);

    private readonly ITwoFactorHost _owner;

    /// <summary>
    /// 本实例**能显示几行**（1..<see cref="MaxRows"/>，构造时按当时的条数定死）。
    ///
    /// ★ 为什么是实例字段而不是「每帧读一次条数」★ 见类注释：宿主只在实例变化时量一次尺寸，
    /// 所以「行数」必须与「高度」同源、且在同一时刻冻结。若绘制时按**当前**条数算行数、
    /// 高度却还是宿主缓存里的旧值，多出来的行就会画到岛体之外被裁掉。
    /// </summary>
    private readonly int _rows;

    /// <summary>本实例的设计高度 —— 由 <see cref="_rows"/> 唯一决定，绘制与测量共用。</summary>
    private readonly float _height;

    // 缓存
    private int _cacheVersion = -1;
    private TwoFactorAccount[] _accounts = Array.Empty<TwoFactorAccount>();
    private PluginPrefs _prefs = new();

    // 交互状态
    private int _scrollRow;
    private float _hoverX = -1f, _hoverY = -1f;
    private bool _pressed;
    private bool _dragging;
    private float _pressY;
    private float _dragAccum;

    // ---- 最近一帧的「设计坐标系 ↔ 详情页内坐标」映射 ----
    // 初值是恒等映射：宿主只会把鼠标事件发给**已经画过至少一帧**的详情页
    // （_detailHitPage 是在 Draw 里登记的），所以正常情况下第一件事就是被 ComputeTransform 覆盖。
    private float _transformScale = 1f;
    private float _transformOriginX;
    private float _transformOriginY;

    // 「已复制」反馈
    private string _copiedAccountId = "";
    private long _copiedUntil;

    /// <summary>
    /// 造一个详情页实例，并按 <paramref name="accountCount"/> **把行数（也就是高度）定下来**。
    ///
    /// ★ 为什么要在这里就定死、而不是等到第一次绘制 ★
    /// 宿主是「先读 <c>DetailPage</c>、立刻 <c>MeasureWidth/MeasureHeight</c>」再布置岛体的
    /// （<c>PluginHost.OpenDetailPage</c> → 下一帧 <c>Renderer.RefreshDetailPageState</c>），
    /// 所以构造的这一刻必须已经知道该多高 —— 否则第一帧就会按错的高度撑开岛体。
    ///
    /// <paramref name="scrollRow"/> 只在**换实例**时才有意义：条数变化时本页会被整个替换
    /// （见 <see cref="TwoFactorWidget"/>），带上原来的滚动位置，用户不会看到列表「跳回顶部」。
    /// </summary>
    /// <param name="owner">宿主通道（复制 / 提醒 / 偏好 / 开配置窗口）。</param>
    /// <param name="accountCount">此刻密钥库里的条数（0 视为 1 行，用于空库提示）。</param>
    /// <param name="scrollRow">初始滚动行（夹在合法范围内）。</param>
    public TwoFactorDetailPage(ITwoFactorHost owner, int accountCount, int scrollRow = 0)
    {
        _owner = owner;
        _rows = RowsFor(accountCount);
        _height = HeightForRows(_rows);

        // 先按传进来的条数夹一次；真正的账户数据在第一次 RefreshCache 时才读进来（那时会再夹一次）
        _scrollRow = Math.Clamp(scrollRow, 0, Math.Max(0, accountCount - _rows));
    }

    // ====================================================================
    // 尺寸
    // ====================================================================

    /// <summary>本条数的账户该显示几行（0 条也要占 1 行的位置，空库提示才画得下）。</summary>
    public static int RowsFor(int accountCount) => Math.Clamp(accountCount, 1, MaxRows);

    /// <summary>给定行数时的面板高度 —— **高度与行数的唯一关系式**（测量与绘制共用）。</summary>
    /// <remarks>
    /// 取值：1 行 138 / 2 行 194 / 3 行 250 / 4 行 306 / 5 行 362 / 6 行 418 / 7 行 474。
    /// 其中 4 行 = 306 与改造前的固定高度**逐值相同**，所以「4 条账户」看起来毫无变化。
    /// </remarks>
    public static float HeightForRows(int rows)
        => ListTop + Math.Clamp(rows, 1, MaxRows) * RowHeight + ListPadBottom + FooterHeight;

    /// <summary>
    /// 这么多条账户时面板该多高（<see cref="MeasureHeight"/> 与验证工程共用同一份计算）。
    /// 加一个「按条数」的入口是为了让「1 条矮、多条高」这条要求可以被**直接**断言，
    /// 而不必先去反推行数。
    /// </summary>
    public static float HeightFor(int accountCount) => HeightForRows(RowsFor(accountCount));

    /// <summary>列表区底边（最后一行下方再留 <see cref="ListPadBottom"/> 像素）—— 命中与翻页共用。</summary>
    private float ListBottom => ListTop + _rows * RowHeight + ListPadBottom;

    /// <summary>页脚顶边 —— 翻页箭头与提示都相对它排版。</summary>
    private float FooterTop => _height - FooterHeight;

    public float MeasureWidth() => PanelWidth;

    public float MeasureHeight() => _height;

    /// <summary>本实例能显示的行数（验证工程用它算几何，口径与绘制完全一致）。</summary>
    internal int Rows => _rows;

    /// <summary>本实例的设计高度（验证工程渲染画布用；等于 <see cref="MeasureHeight"/>）。</summary>
    internal float Height => _height;

    /// <summary>当前滚动到第几行 —— 换实例时由 <see cref="TwoFactorWidget"/> 带走。</summary>
    internal int ScrollRow => _scrollRow;

    // ====================================================================
    // 绘制
    // ====================================================================

    public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
    {
        RefreshCache();

        ComputeTransform(rect, out float scale, out float ox, out float oy);

        // ★ 用 !(scale > 0f) 而不是 scale <= 0f ★ 前者连 NaN 一起拦下：
        //   NaN 参与的任何比较都是 false，写成 <= 会漏过它，然后 Scale(NaN) 会把整页画成不可见。
        if (!(scale > 0f)) return;

        canvas.Save();
        canvas.Translate(ox, oy);
        canvas.Scale(scale);
        // 之后的坐标一律落在 (0, 0, PanelWidth, Height) 这个固定设计坐标系里
        DrawContent(canvas, frame);
        canvas.Restore();
    }

    /// <summary>
    /// 把「设计坐标系」映射到「宿主给的当前矩形」，并把这次映射记下来供鼠标事件换算。
    ///
    /// ⚠️ <c>rect</c> 在展开/收起动画期间是**插值尺寸**（目标 460×306，前几帧可能只有 130×34）。
    /// 所以只按它做等比缩放与居中对齐，绝不用它当排版基准 —— 那会导致文字每帧重排、
    /// 动画看起来在跳动（宿主的 API 文档专门警告过这一点）。
    ///
    /// ★ <c>rect.Left / rect.Top</c> 必须加进去 ★
    /// 它们是岛体在宿主窗口里的位置（岛体展开成 460 时约等于 (2000 − 460) / 2 = 770），
    /// 而宿主的绘制是「整窗画布 + 岛体 ClipPath」，所以少了这一项内容就整体左移 770 像素、
    /// 被圆角路径整块剪掉 —— 症状是「面板撑开了但一片空白」。
    /// 之前这里只用了 <c>rect.Width / rect.Height</c> 并默认 <c>rect.Left == 0</c>，
    /// 而验证工程恰恰是用 <c>new SKRect(0, 0, 460, 306)</c> 渲染的，于是缺陷一路漏到了用户手上。
    /// 现在验证工程会专门用「带偏移的宿主真实矩形」再渲染一次（见 HostIntegrationTests）。
    /// </summary>
    private void ComputeTransform(SKRect rect, out float scale, out float ox, out float oy)
    {
        float w = rect.Width, h = rect.Height;

        // 非有限值（NaN / ±∞）与零尺寸：不画，也不破坏上一次记下的映射
        if (!(w > 0f) || !(h > 0f) || float.IsInfinity(w) || float.IsInfinity(h))
        {
            scale = 0f;
            ox = oy = 0f;
            return;
        }

        // 弹簧动画有过冲，封顶 1 免得内容被放大到边缘之外被裁
        scale = Math.Min(Math.Min(w / PanelWidth, h / _height), 1f);
        if (scale < 0.001f) scale = 0.001f;

        // 相对 rect 左上角的居中偏移 —— 鼠标事件给的坐标就是这个口径（宿主传的是 x - rect.Left）
        _transformScale = scale;
        _transformOriginX = (w - PanelWidth * scale) / 2f;
        _transformOriginY = (h - _height * scale) / 2f;

        // 画布坐标 = rect 左上角 + 上面的偏移（漏掉 rect.Left/Top 就是这次的缺陷）
        ox = rect.Left + _transformOriginX;
        oy = rect.Top + _transformOriginY;
    }

    /// <summary>
    /// 把宿主给的「详情页内坐标」换算到设计坐标系。
    ///
    /// 稳态下（rect 恰好等于设计尺寸）这个换算是恒等的；但展开动画期间 <c>scale &lt; 1</c>，
    /// 少了它命中判定就会整体偏 —— 面板已经画到 460 宽了、点击位置却还按动画初期的坐标算。
    /// 换算用**上一帧绘制时记下的映射**：宿主只把鼠标事件发给已经绘制过的详情页，两者天然同源。
    /// </summary>
    private void ToDesign(ref float x, ref float y)
    {
        x = (x - _transformOriginX) / _transformScale;
        y = (y - _transformOriginY) / _transformScale;
    }

    private void DrawContent(SKCanvas canvas, WidgetFrame frame)
    {
        byte alpha = frame.Alpha;
        // 标题区与列表区各自按身后的底色取色（玻璃下上下半页可能是两种亮度）；
        // 取色点用宿主逐元素网格，三种材质同一套口径（PluginTone）
        var headerRect = new SKRect(0f, 0f, PanelWidth, HeaderHeight);
        var text = PluginTone.ColorFor(canvas, headerRect, frame.Theme.TextColor).WithAlpha(alpha);
        var sub = PluginTone.ColorFor(canvas, headerRect, frame.Theme.SubTextColor, sub: true).WithAlpha(alpha);
        var faint = PluginTone.ColorFor(canvas, headerRect, frame.Theme.TextColor, sub: true).WithAlpha((byte)(alpha * 0.35f));

        DrawHeader(canvas, frame, faint);

        if (_accounts.Length == 0)
        {
            DrawEmptyState(canvas, text, sub);
        }
        else
        {
            DrawRows(canvas, frame, alpha);
        }

        DrawFooter(canvas, frame);
    }

    private void DrawHeader(SKCanvas canvas, WidgetFrame frame, SKColor faint)
    {
        using (var iconPaint = new SKPaint { IsAntialias = true, Color = new SKColor(76, 175, 80) })
        {
            // 盾牌是语义色（有账户绿 / 无账户灰）：只在对比度不够时压暗或提亮，不洗成纯黑白
            var shieldRect = new SKRect(PadX, HeaderHeight / 2f - 9f, PadX + 18f, HeaderHeight / 2f + 9f);
            iconPaint.Color = PluginTone.AccentColor(canvas, shieldRect, iconPaint.Color).WithAlpha(frame.Alpha);
            IslandDraw.DrawShield(canvas, PadX + 9f, HeaderHeight / 2f, 18f, iconPaint);
        }

        using var titlePaint = PluginFonts.TextPaint(TitleSize);
        float baseline = HeaderHeight / 2f + 4.5f;
        PluginTone.DrawText(canvas, frame.Theme, "2FA 快捷登录", PadX + 24f, baseline, titlePaint);

        float titleWidth = Measure(titlePaint, "2FA 快捷登录");
        using var subPaint = PluginFonts.TextPaint(SmallSize);
        string summary = _accounts.Length == 0 ? "尚未添加" : $"共 {_accounts.Length} 条";
        PluginTone.DrawText(canvas, frame.Theme, summary, PadX + 24f + titleWidth + 10f, baseline, subPaint, sub: true);

        // 右侧两个按钮 —— 从右往左放，保证「配置」永远贴在最右边（位置稳定，肌肉记忆才有用）
        float right = PanelWidth - PadX;
        float configLeft = right - ConfigButtonWidth;
        DrawButton(canvas, frame, new SKRect(configLeft, (HeaderHeight - ButtonHeight) / 2f, right, (HeaderHeight + ButtonHeight) / 2f),
            "配置", sub: false);

        float maskRight = configLeft - ButtonGap;
        float maskLeft = maskRight - MaskButtonWidth;
        DrawButton(canvas, frame, new SKRect(maskLeft, (HeaderHeight - ButtonHeight) / 2f, maskRight, (HeaderHeight + ButtonHeight) / 2f),
            _prefs.MaskCodes ? "显示验证码" : "隐藏验证码", sub: true);

        // 分隔线
        using var divider = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        divider.Color = faint;
        canvas.DrawRect(new SKRect(PadX, HeaderHeight, PanelWidth - PadX, HeaderHeight + 1f), divider);
    }

    /// <summary>详情页里的按钮：只用一个描边圆角 + 居中文字，浅色/深色主题下都成立。</summary>
    private void DrawButton(SKCanvas canvas, WidgetFrame frame, SKRect rect, string label, bool sub)
    {
        bool hovered = _hoverX >= rect.Left && _hoverX <= rect.Right && _hoverY >= rect.Top && _hoverY <= rect.Bottom;
        SKColor textColor = PluginTone.ColorFor(canvas, rect,
            sub ? frame.Theme.SubTextColor : frame.Theme.TextColor, sub).WithAlpha(frame.Alpha);

        using var fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        fill.Color = textColor.WithAlpha((byte)(hovered ? 40 : 20));
        canvas.DrawRoundRect(rect, 4f, 4f, fill);

        using var textPaint = PluginFonts.TextPaint(11.5f);
        float width = Measure(textPaint, label);
        textPaint.Color = textColor;
        PluginFonts.Fit(textPaint, label);
        canvas.DrawText(label, rect.MidX - width / 2f, TextLayout.VerticallyCenteredBaseline(textPaint, rect, label), textPaint);
    }

    private void DrawRows(SKCanvas canvas, WidgetFrame frame, byte alpha)
    {
        int maxScroll = Math.Max(0, _accounts.Length - _rows);
        if (_scrollRow > maxScroll) _scrollRow = maxScroll;
        if (_scrollRow < 0) _scrollRow = 0;

        long now = Totp.NowUnixSeconds();
        long tickNow = Environment.TickCount64;

        for (int slot = 0; slot < _rows; slot++)
        {
            int index = _scrollRow + slot;
            if (index >= _accounts.Length) break;

            var account = _accounts[index];
            var row = RowRectFor(slot);

            // 每一行按自己那条的底色重新取色：上方压浅色窗口、下方压深色桌面时都看得清
            var text = PluginTone.ColorFor(canvas, row, frame.Theme.TextColor).WithAlpha(alpha);
            var sub = PluginTone.ColorFor(canvas, row, frame.Theme.SubTextColor, sub: true).WithAlpha(alpha);

            // ---- 验证码这一段：文本、颜色、绘制原点、命中矩形 ----
            // ★ 先算它、再画别的 ★ 因为「悬停时整行要不要亮」取决于「鼠标是不是落在验证码上」
            //   （见下面 else if 的条件）—— 若整行照旧亮起，用户会以为整行都能点，
            //   那正是这一轮要消掉的误导。
            bool hasSecret = !string.IsNullOrWhiteSpace(account.Secret);
            string code = hasSecret ? account.CodeAt(now) : "";
            float ratio2 = hasSecret ? Totp.RemainingRatio(account.Kind, account.Period, now) : 0f;
            bool copied = _copiedAccountId == account.Id && tickNow < _copiedUntil;

            var (display, maskedCode, invalidCode) = DescribeCode(account, code, copied);
            var (codeX, codeRect) = LayoutCode(row, display);
            bool hasCombo = HasComboCredentials(account);
            SKRect comboRect = hasCombo ? ComboButtonRectFor(row) : SKRect.Empty;
            var (comboStep, comboTotal) = hasCombo ? _owner.SequentialPasteProgress(account.Id) : (0, 0);
            bool comboActive = comboStep > 0;
            bool comboHovered = hasCombo && comboRect.Contains(_hoverX, _hoverY);

            SKColor codeColor = (maskedCode || !hasSecret) ? sub
                : invalidCode ? InvalidCodeColor.WithAlpha(alpha)
                : ratio2 <= IslandDraw.WarnRatio ? IslandDraw.ProgressColor(ratio2).WithAlpha(alpha)
                : text;

            bool selected = account.Id == _prefs.SelectedAccountId
                            || (_accounts.Length > 0 && string.IsNullOrEmpty(_prefs.SelectedAccountId) && index == 0);
            bool hovered = _hoverY >= row.Top && _hoverY <= row.Bottom && _hoverX >= row.Left && _hoverX <= row.Right;
            bool codeHovered = codeRect.Width > 0f
                               && _hoverX >= codeRect.Left && _hoverX <= codeRect.Right
                               && _hoverY >= codeRect.Top && _hoverY <= codeRect.Bottom;

            using (var rowPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill })
            {
                if (selected)
                {
                    rowPaint.Color = text.WithAlpha((byte)(alpha * 0.10f));
                    canvas.DrawRoundRect(row, 8f, 8f, rowPaint);
                    // 选中行左侧一条强调条：3 像素，用当前验证码的有效色，兼当「还剩多久」的提示
                    float ratio = Totp.RemainingRatio(account.Kind, account.Period, now);
                    rowPaint.Color = IslandDraw.ProgressColor(ratio).WithAlpha(alpha);
                    canvas.DrawRoundRect(new SKRect(row.Left + 3f, row.Top + 8f, row.Left + 6f, row.Bottom - 8f), 1.5f, 1.5f, rowPaint);
                }

                if (codeHovered)
                {
                    // 可点区域的**可见承诺**：鼠标悬到验证码上时，恰好把命中矩形点亮。
                    // 它比「整行亮」诚实 —— 用户看到的框就是能点的地方，点框外面不会有任何复制。
                    rowPaint.Color = text.WithAlpha((byte)(alpha * 0.16f));
                    canvas.DrawRoundRect(codeRect, 5f, 5f, rowPaint);
                }
                else if (hovered && !selected)
                {
                    rowPaint.Color = text.WithAlpha((byte)(alpha * 0.06f));
                    canvas.DrawRoundRect(row, 8f, 8f, rowPaint);
                }
            }

            // 右列预留宽度（[三连] + 验证码 + 剩余秒数），左列文字据此裁剪，避免两者重叠
            float rightReserve = hasCombo ? (ComboButtonRightInset + ComboButtonWidth + 10f) : 134f;
            float leftX = row.Left + 14f;
            float textMaxWidth = row.Right - rightReserve - leftX;

            using var titlePaint = PluginFonts.TextPaint(RowTitleSize);
            string title = IslandDraw.Truncate(titlePaint, account.Title, Math.Max(40f, textMaxWidth));
            titlePaint.Color = selected ? text : text.WithAlpha((byte)(alpha * 0.9f));
            PluginFonts.Fit(titlePaint, title);
            canvas.DrawText(title, leftX, row.Top + 20f, titlePaint);

            using var subPaint = PluginFonts.TextPaint(RowSubSize);
            string subtitle = IslandDraw.Truncate(subPaint, account.Subtitle, Math.Max(40f, textMaxWidth));
            subPaint.Color = sub;
            PluginFonts.Fit(subPaint, subtitle);
            canvas.DrawText(subtitle, leftX, row.Top + 36f, subPaint);

            // 「三连」快捷粘贴按钮（邮箱 → 密码 → 实时 2FA 验证码）
            if (hasCombo)
            {
                string comboLabel = comboActive ? $"{comboStep}/{comboTotal}" : "三连";
                SKColor accentGreen = new SKColor(76, 175, 80);
                using var pillFill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
                pillFill.Color = comboActive
                    ? accentGreen.WithAlpha((byte)(alpha * 0.28f))
                    : text.WithAlpha((byte)(comboHovered ? 48 : 22));
                canvas.DrawRoundRect(comboRect, 5f, 5f, pillFill);

                using var pillText = PluginFonts.TextPaint(11f);
                pillText.Color = comboActive
                    ? PluginTone.AccentColor(canvas, comboRect, accentGreen).WithAlpha(alpha)
                    : (comboHovered ? text : sub);
                float cw = Measure(pillText, comboLabel);
                PluginFonts.Fit(pillText, comboLabel);
                canvas.DrawText(comboLabel, comboRect.MidX - cw / 2f,
                    TextLayout.VerticallyCenteredBaseline(pillText, comboRect, comboLabel), pillText);
            }

            using var codePaint = PluginFonts.TextPaint(CodeSize);
            codePaint.Color = codeColor;
            PluginFonts.Fit(codePaint, display);
            canvas.DrawText(display, codeX, row.Top + CodeBaselineOffset, codePaint);

            // 剩余秒数 / 已复制提示
            using var notePaint = PluginFonts.TextPaint(SmallSize);
            string note = copied ? "已复制" : (hasSecret ? $"{account.RemainingSecondsAt(now)}s" : "");
            notePaint.Color = copied ? IslandDraw.ProgressColor(1f).WithAlpha(alpha) : sub;
            if (note.Length > 0)
            {
                PluginFonts.Fit(notePaint, note);
                float noteWidth = notePaint.MeasureText(note);
                canvas.DrawText(note, row.Right - 14f - noteWidth, row.Top + CodeBaselineOffset, notePaint);
            }

            // 行底进度条
            float barLeft = leftX;
            float barRight = row.Right - 14f;
            var barTop = row.Bottom - 3f;
            using (var barPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill })
            {
                barPaint.Color = text.WithAlpha((byte)(alpha * 0.12f));
                canvas.DrawRoundRect(new SKRect(barLeft, barTop, barRight, barTop + 2.5f), 1.25f, 1.25f, barPaint);
                if (hasSecret)
                {
                    barPaint.Color = IslandDraw.ProgressColor(ratio2).WithAlpha(alpha);
                    canvas.DrawRoundRect(new SKRect(barLeft, barTop, barLeft + (barRight - barLeft) * ratio2, barTop + 2.5f),
                        1.25f, 1.25f, barPaint);
                }
            }
        }

        // 超出可见范围时，右侧给一个「还有更多」的指示
        if (maxScroll > 0)
        {
            using var morePaint = PluginFonts.TextPaint(SmallSize);
            string more = $"{_scrollRow + 1}-{Math.Min(_scrollRow + _rows, _accounts.Length)}/{_accounts.Length}";
            var moreRect = new SKRect(PadX, ListBottom - 18f, PanelWidth - PadX, ListBottom);
            morePaint.Color = PluginTone.ColorFor(canvas, moreRect, frame.Theme.TextColor, sub: true)
                .WithAlpha((byte)(alpha * 0.35f));
            PluginFonts.Fit(morePaint, more);
            canvas.DrawText(more, PadX, ListBottom - 6f, morePaint);
        }
    }

    /// <summary>
    /// 空库时的提示。★ 这里的文案必须是「自己能兑现的」★
    ///
    /// 宿主当前版本会**静默丢弃** <c>ReminderData.OnClick</c>（<c>PluginHost.PostReminder</c>
    /// 只把它转成 <c>ToastData</c>，而 <c>ToastData</c> 根本没有回调字段），
    /// 所以「点那条启动提醒打开配置」是不存在的路。真正能走的入口只有两个：
    /// 右键岛上的盾牌（<see cref="TwoFactorWidget.OnRightClick"/>）与本页右上角的「配置」按钮 ——
    /// 文案只提这两个。
    /// </summary>
    private void DrawEmptyState(SKCanvas canvas, SKColor text, SKColor sub)
    {
        float maxWidth = PanelWidth - PadX * 2f;

        using var paint = PluginFonts.TextPaint(12.5f);
        string line1 = "还没有添加任何 2FA 账户";

        paint.Color = text;
        canvas.DrawText(IslandDraw.Truncate(paint, line1, maxWidth), PadX, ListTop + 30f, paint);

        using var smallPaint = PluginFonts.TextPaint(11f);
        string line2 = "右键岛上的盾牌打开配置（支持 GitHub / Google 等 TOTP 平台）";

        smallPaint.Color = sub;
        canvas.DrawText(IslandDraw.Truncate(smallPaint, line2, maxWidth), PadX, ListTop + 52f, smallPaint);
    }

    /// <summary>
    /// 页脚那一行提示的文案。
    ///
    /// ★ 它必须与真实命中范围一致 ★
    /// 上一版写的是「点击任意一行 = 复制验证码」，而当时的实现确实整行都能点；
    /// 收窄成「只有验证码能点」之后那句话就成了**误导**（用户会继续点空白处，
    /// 然后以为插件坏了）。所以文案与命中一起改，并留了一条断言钉住它
    /// （验证工程读的就是这个方法，不是另抄一份字符串）。
    /// </summary>
    private string FooterHint() => _accounts.Length == 0
        ? "配置窗口里可以随时增删密钥、导出备份"
        : "点「三连」连按 Ctrl+V 依次贴 邮箱→密码→验证码 · 点码仅复制验证码";

    private void DrawFooter(SKCanvas canvas, WidgetFrame frame)
    {
        float y = FooterTop;
        byte alpha = frame.Alpha;
        var footerRect = new SKRect(PadX, y, PanelWidth - PadX, y + 24f);
        var faint = PluginTone.ColorFor(canvas, footerRect, frame.Theme.TextColor, sub: true)
            .WithAlpha((byte)(alpha * 0.35f));
        var sub = PluginTone.ColorFor(canvas, footerRect, frame.Theme.SubTextColor, sub: true).WithAlpha(alpha);

        using var paint = PluginFonts.TextPaint(SmallSize);
        string hint = FooterHint();
        paint.Color = faint;
        PluginFonts.Fit(paint, hint);
        canvas.DrawText(hint, PadX, y + 18f, paint);

        // 条数没超过本实例的行数就没有翻页可言（此时连箭头都不画，免得出现一排点不动的按钮）
        if (_accounts.Length <= _rows) return;

        float right = PanelWidth - PadX;
        var down = new SKRect(right - NavButtonWidth, y + 4f, right, y + 4f + NavButtonHeight);
        var up = new SKRect(right - NavButtonWidth * 2 - 4f, y + 4f, right - NavButtonWidth - 4f, y + 4f + NavButtonHeight);

        DrawNavButton(canvas, up, "▲", sub);
        DrawNavButton(canvas, down, "▼", sub);

        using var pagePaint = PluginFonts.TextPaint(SmallSize);
        string page = $"{_scrollRow + 1}/{Math.Max(1, _accounts.Length - _rows + 1)}";
        pagePaint.Color = faint;
        PluginFonts.Fit(pagePaint, page);
        canvas.DrawText(page, up.Left - pagePaint.MeasureText(page) - 8f, y + 18f, pagePaint);
    }

    private void DrawNavButton(SKCanvas canvas, SKRect rect, string glyph, SKColor color)
    {
        bool hovered = _hoverX >= rect.Left && _hoverX <= rect.Right && _hoverY >= rect.Top && _hoverY <= rect.Bottom;
        using var fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        fill.Color = color.WithAlpha((byte)(hovered ? 40 : 20));
        canvas.DrawRoundRect(rect, 4f, 4f, fill);

        using var paint = PluginFonts.TextPaint(9f);
        float width = Measure(paint, glyph);
        paint.Color = color;
        PluginFonts.Fit(paint, glyph);
        canvas.DrawText(glyph, rect.MidX - width / 2f, rect.MidY + 3.2f, paint);
    }

    private static float Measure(SKPaint paint, string text)
    {
        PluginFonts.Fit(paint, text);
        return paint.MeasureText(text);
    }

    // ====================================================================
    // 几何：绘制与命中**共用**的唯一真源
    // ====================================================================

    /// <summary>第 <paramref name="slot"/> 个可见行的矩形（设计坐标系）—— 排版、悬停、命中共用。</summary>
    private static SKRect RowRectFor(int slot)
    {
        float top = ListTop + slot * RowHeight + RowInset;
        return new SKRect(PadX, top, PanelWidth - PadX, top + RowInner);
    }

    private static bool HasComboCredentials(TwoFactorAccount account)
        => !string.IsNullOrWhiteSpace(account.Name) || !string.IsNullOrWhiteSpace(account.Password);

    /// <summary>每行「三连」按钮的矩形（设计坐标系）—— 绘制与命中共用。</summary>
    private static SKRect ComboButtonRectFor(SKRect row)
    {
        float right = row.Right - ComboButtonRightInset;
        float top = row.Top + (RowInner - ComboButtonHeight) / 2f - 1f;
        return new SKRect(right - ComboButtonWidth, top, right, top + ComboButtonHeight);
    }

    /// <summary>
    /// 该行此刻**实际画出来**的验证码文本，以及它属于哪种状态。
    ///
    /// ★ 为什么要把「画什么字」也提成方法 ★
    /// 命中矩形是**按这段文字量出来的**，所以掩码开关一拨，矩形也跟着变形状；
    /// 若命中仍按「未遮码的明文宽度」算，遮码状态下就会点不中（反之亦然）。
    /// </summary>
    private (string Display, bool Masked, bool Invalid) DescribeCode(TwoFactorAccount account, string code, bool copied)
    {
        if (string.IsNullOrWhiteSpace(account.Secret)) return (NoTwoFactorText, false, false);
        if (_prefs.MaskCodes && !copied) return (IslandDraw.MaskCode(account.Kind), true, false);
        if (string.IsNullOrEmpty(code)) return (InvalidCodeText, false, true);
        return (IslandDraw.FormatCode(code, account.Kind), false, false);
    }

    /// <summary>
    /// 验证码的**绘制原点**与**命中矩形**（设计坐标系）。
    ///
    /// ★ 唯一真源 ★ —— 绘制文字、画悬停底衬、判定点击三处全部用它的返回值。
    /// 之前绘制用 <c>row.Right - 14f - 44f</c> 与 <c>row.Top + 21f</c> 就地算、命中按整行算，
    /// 于是「画在哪」与「点得中在哪」是两个互不相干的式子：任何一端改动都不会报错，
    /// 只会让用户点不中（本轮的缺陷正是这个形态的另一面：命中范围大得离谱）。
    ///
    /// 矩形的算法只用两样东西，都是上面那两处绘制代码本来就在用的量：
    /// <list type="bullet">
    ///   <item><c>advance</c>（<see cref="SKPaint.MeasureText(string)"/>）= 文字从起点到终点的推进宽度；</item>
    ///   <item><c>bounds</c>（<see cref="SKPaint.MeasureText(string, ref SKRect)"/>）= 这一串字的**紧致字形外框**，
    ///         相对绘制原点，Top 为负（基线以上）、Bottom 为正 —— 与 <see cref="TextLayout"/> 同一口径。
    ///         用它而不是字体度量，是因为「密钥无效」这类非数字文本的字形高度与数字不同。</item>
    /// </list>
    /// 横向：左边界 = 字形左缘再外扩 <see cref="CodeHitPadX"/>，右边界 = 那列的上限
    /// （不外扩，理由见 <see cref="CodeHitPadX"/>）；
    /// 纵向：字形上下各外扩 <see cref="CodeHitPadY"/>。
    /// </summary>
    private static (float TextX, SKRect HitRect) LayoutCode(SKRect row, string display)
    {
        using var paint = PluginFonts.TextPaint(CodeSize);
        PluginFonts.Fit(paint, display);

        float right = row.Right - CodeRightInset;
        float baseline = row.Top + CodeBaselineOffset;

        var ink = new SKRect();
        float advance = paint.MeasureText(display, ref ink);
        if (!(advance > 0f)) return (right, SKRect.Empty);   // 量不出宽度（空串 / 度量失败）：不给命中区

        float x = right - advance;
        float top = baseline + ink.Top;
        float bottom = baseline + ink.Bottom;

        // 全空白串这类情况下外框是零高（TextLayout 也专门处理过这一档），
        // 退回「按字号估一个高度」，至少不要把命中区压成一条零高的线
        if (!(bottom > top))
        {
            top = baseline - CodeSize;
            bottom = baseline + CodeSize * 0.25f;
        }

        return (x, new SKRect(x - CodeHitPadX, top - CodeHitPadY, right, bottom + CodeHitPadY));
    }

    // ====================================================================
    // 命中 / 交互
    // ====================================================================

    /// <summary>
    /// 恒不命中 —— 见类注释：老那套在「按下」时就回调，与拖动滚动冲突。
    /// 返回 <see cref="WidgetHit.None"/> 即可干净地退出老那套，只走鼠标事件。
    /// </summary>
    public WidgetHit HitTest(float x, float y, SKRect rect) => WidgetHit.None;

    public bool WantsWheel => true;

    public void OnWheel(int delta, float x, float y)
    {
        if (_accounts.Length <= _rows || delta == 0) return;
        SetScroll(_scrollRow + (delta > 0 ? -1 : 1));
    }

    public void OnAction(string? action, float x, float y) { }

    public void OnMouseDown(float x, float y)
    {
        ToDesign(ref x, ref y);   // 见 ToDesign：宿主给的是「详情页内坐标」，命中判定在设计坐标系里做

        _pressed = true;
        _dragging = false;
        _pressY = y;
        _dragAccum = 0f;
    }

    public void OnMouseMove(float x, float y)
    {
        ToDesign(ref x, ref y);

        _hoverX = x;
        _hoverY = y;

        if (!_pressed) return;

        float delta = y - _pressY;
        if (!_dragging && Math.Abs(delta) < DragThreshold) return;

        _dragging = true;
        _dragAccum += delta;
        _pressY = y;

        // 每滚过 22 像素换一行 —— 比逐像素精确更省事，手感也更「一格一格」
        int steps = (int)(_dragAccum / 22f);
        if (steps == 0) return;

        _dragAccum -= steps * 22f;
        SetScroll(_scrollRow - steps);
    }

    public void OnMouseUp(float x, float y)
    {
        ToDesign(ref x, ref y);

        bool wasDragging = _dragging;
        _pressed = false;
        _dragging = false;

        // 拖动结束的那一次抬起不算点击（否则「滚一下列表」会顺手复制一条码）
        if (wasDragging) return;

        _hoverX = x;
        _hoverY = y;
        HandleClick(x, y);
    }

    /// <summary>
    /// 按下后把鼠标拖出岛体再松手 —— <c>OnMouseUp</c> 不会来，只有这条会到。
    /// 所有「按住」状态必须在这里兜底复位，否则下一次交互会卡在错误状态里。
    /// </summary>
    public void OnMouseLeave()
    {
        _pressed = false;
        _dragging = false;
        _hoverX = -1f;
        _hoverY = -1f;
    }

    /// <summary>
    /// 一次「点击」（不是拖动）落到哪个动作上。
    ///
    /// 三条动作路径按视觉顺序试一遍，都不中就走 <see cref="KeepDetailPageOpen"/> ——
    /// ★ 刻意**没有**「什么都不做」这条默认分支 ★
    /// 用户的要求是「点其他的位置均打开详情页」，所以「其余位置」必须落到一个明确的语义上，
    /// 而不是靠「没写分支所以什么也没发生」这种巧合成立（那种写法一旦以后有人在末尾补一句
    /// 就会静默变味，而且看代码也读不出意图）。
    /// </summary>
    private void HandleClick(float x, float y)
    {
        if (TryClickHeader(x, y)) return;
        if (TryClickCode(x, y)) return;
        if (TryClickFooter(x, y)) return;

        KeepDetailPageOpen();
    }

    /// <summary>① 页头：两个按钮。命中返回 true（这片区域的其余部分是空白，交给兜底）。</summary>
    private bool TryClickHeader(float x, float y)
    {
        if (y > HeaderHeight) return false;

        float right = PanelWidth - PadX;
        if (x >= right - ConfigButtonWidth && x <= right)
        {
            _owner.OpenConfigWindow();
            return true;
        }

        if (x >= right - ConfigButtonWidth - ButtonGap - MaskButtonWidth
            && x <= right - ConfigButtonWidth - ButtonGap)
        {
            _owner.UpdatePrefs(p => p.MaskCodes = !p.MaskCodes);
            return true;
        }

        return false;
    }

    /// <summary>
    /// ② 列表区：**只有点在验证码那一段字形上才复制**（用户 2026-09-27 明确要求）。
    ///
    /// 矩形由 <see cref="LayoutCode"/> 按「这一帧实际画出来的那串字」算出来 ——
    /// 与绘制用的是同一个函数、同一份文本，所以「看得见的码」与「点得中的码」不可能分家。
    /// 遮码状态下这里量的是遮盖串，于是遮着也能点中（不会出现「看得见却点不动」）。
    ///
    /// ⚠️ <c>slot &lt; _rows</c> 这一条不能省：<see cref="ListBottom"/> 比最后一行底部还低 12 像素，
    /// 少了它，落在最后一行下方那片空白上的点击会算出 <c>slot == _rows</c> —— 一个根本没画在屏幕上的行，
    /// 于是下面会按 <c>RowRectFor(_rows)</c> 的位置去比命中（那已经跑到页脚里去了）。
    /// </summary>
    private bool TryClickCode(float x, float y)
    {
        if (y < ListTop || y > ListBottom) return false;

        int slot = (int)((y - ListTop) / RowHeight);
        int index = _scrollRow + slot;
        if (slot < 0 || slot >= _rows || index < 0 || index >= _accounts.Length) return false;

        var account = _accounts[index];
        var row = RowRectFor(slot);

        // 先检查「三连」按钮（邮箱 → 密码 → 实时 2FA 验证码）
        if (HasComboCredentials(account) && ComboButtonRectFor(row).Contains(x, y))
        {
            _owner.UpdatePrefs(p => p.SelectedAccountId = account.Id);
            if (_owner.StartSequentialPaste(account))
            {
                _copiedAccountId = account.Id;
                _copiedUntil = Environment.TickCount64 + 1500;
            }
            return true;
        }

        string code = account.CodeAt(Totp.NowUnixSeconds());
        bool copied = _copiedAccountId == account.Id && Environment.TickCount64 < _copiedUntil;

        var (display, _, _) = DescribeCode(account, code, copied);
        var (_, hitRect) = LayoutCode(row, display);

        if (hitRect.Width <= 0f || !hitRect.Contains(x, y)) return false;

        ActivateRow(account);
        return true;
    }

    /// <summary>③ 页脚：两个翻页箭头。命中返回 true（页脚其余部分是文字提示，交给兜底）。</summary>
    private bool TryClickFooter(float x, float y)
    {
        if (y < FooterTop) return false;
        if (_accounts.Length <= _rows) return false;

        float right = PanelWidth - PadX;
        float navTop = FooterTop + 4f;
        if (y < navTop || y > navTop + NavButtonHeight) return false;

        if (x >= right - NavButtonWidth && x <= right) { SetScroll(_scrollRow + 1); return true; }
        if (x >= right - NavButtonWidth * 2 - 4f && x <= right - NavButtonWidth - 4f) { SetScroll(_scrollRow - 1); return true; }

        return false;
    }

    /// <summary>
    /// 「其他位置」的语义 = <b>打开详情页</b>（用户 2026-09-27 的原话）。
    ///
    /// 本页此刻本来就是展开的，所以这里**看起来像空操作** —— 但那正是要点：
    /// <list type="bullet">
    ///   <item>它保证「点别处」绝不会变成复制（不写这一句的话，将来谁在原处补一句复制就会静默上线）；</item>
    ///   <item>它让「左键 = 打开详情页」这条语义**在这一层也成立**，与岛内组件的
    ///         <see cref="TwoFactorWidget.OnLeftClick"/> 是同一条规则，不是两套；</item>
    ///   <item>宿主这一句是幂等的：同一个详情页实例已经处于展开态时直接返回 true，
    ///         **连 <c>DetailPageChanged</c> 都不会触发**（见 <c>PluginHost.OpenDetailPage</c> 的
    ///         提前返回），所以不会重放展开动画、不会闪一下、也不会把用户刚滚到的位置重置。</item>
    /// </list>
    /// </summary>
    private void KeepDetailPageOpen() => _owner.Host.OpenDetailPage(_owner.WidgetId);

    /// <summary>
    /// 点验证码 = 选中这条 + 复制它的验证码。
    /// 两件事一起做是有意的：用户点某个码，想要的必然是「这条」与「这个码」，
    /// 而「岛上显示哪条」跟着走，下一次点开组件就不用再找 —— 整个流程被压到「右键 → 点一下」两步。
    ///
    /// 复制与反馈走 <see cref="TwoFactorWidget.CopyCodeWithFeedback"/> ——
    /// 岛组件收起态点码复制（用户 2026-10-05）与本处共用同一份文案，
    /// 「密钥非法」「剪贴板被占用」不可能两处各说各话。
    /// </summary>
    /// <summary>探针（仅供独立验证工程）：绕开命中判定直接走「点行」的行为链，用来对断言反馈文案。</summary>
    internal void ActivateRowForTest(TwoFactorAccount account) => ActivateRow(account);

    private void ActivateRow(TwoFactorAccount account)
    {
        // 单独点击验证码时，先停掉可能还在进行中的三连队列，避免后续 Ctrl+V 误切
        _owner.CancelSequentialPaste();

        long now = Totp.NowUnixSeconds();

        if (string.IsNullOrWhiteSpace(account.Secret))
        {
            _owner.Notify("2FA 快捷登录", $"{account.Title} 未绑定 2FA，可点「三连」粘贴账号/密码");
            return;
        }

        // 密钥非法时**不**把它设为岛上显示（与旧实现一致）：选不中的行不该因为被点了一下就上岛。
        if (string.IsNullOrEmpty(account.CodeAt(now)))
        {
            _owner.Notify("2FA 快捷登录", $"{account.Title} 的密钥无法解析，请到配置里检查");
            return;
        }

        _owner.UpdatePrefs(p => p.SelectedAccountId = account.Id);
        TwoFactorWidget.CopyCodeWithFeedback(_owner, account, now);

        _copiedAccountId = account.Id;
        _copiedUntil = Environment.TickCount64 + 1500;
    }

    private void SetScroll(int value)
    {
        int maxScroll = Math.Max(0, _accounts.Length - _rows);
        int next = Math.Clamp(value, 0, maxScroll);
        if (next != _scrollRow) _scrollRow = next;
    }

    // ====================================================================
    // 缓存
    // ====================================================================

    private void RefreshCache()
    {
        int version = _owner.DataVersion;
        if (version == _cacheVersion) return;

        _cacheVersion = version;
        _accounts = _owner.Store.Snapshot();
        _prefs = _owner.Store.PrefsSnapshot();
        SetScroll(_scrollRow);
    }

    // ====================================================================
    // 探针（仅供独立验证工程；口径与点击判定完全同源）
    // ====================================================================

    /// <summary>
    /// 第 <paramref name="slot"/> 个可见行上**验证码**的命中矩形（设计坐标系，空 = 没有这一行）。
    ///
    /// 与 <see cref="TryClickCode"/> 走的是同一个 <see cref="LayoutCode"/>，
    /// 所以「测试点它的中心会复制」等价于「用户点屏幕上那串数字会复制」。
    ///
    /// ⚠️ 但它**不能**用来替代「矩形到底盖没盖住字形」的验证：两边同源，
    /// 一起算错时测试照样绿。那一条由验证工程用**像素差分**独立钉住
    /// （换一份密钥库 → 画面差异的包围盒必须落在这个矩形里）。
    /// </summary>
    internal SKRect ProbeCodeHitRect(int slot)
    {
        int index = _scrollRow + slot;
        if (slot < 0 || slot >= _rows || index < 0 || index >= _accounts.Length) return SKRect.Empty;

        var account = _accounts[index];
        string code = account.CodeAt(Totp.NowUnixSeconds());
        bool copied = _copiedAccountId == account.Id && Environment.TickCount64 < _copiedUntil;
        var (display, _, _) = DescribeCode(account, code, copied);
        return LayoutCode(RowRectFor(slot), display).HitRect;
    }

    /// <summary>页脚提示的当前文案（验证工程拿它断言「文案与命中范围一致」）。</summary>
    internal string ProbeFooterHint() => FooterHint();

    /// <summary>
    /// 第 <paramref name="slot"/> 个可见行的**整行**矩形（设计坐标系）—— 就是排版/悬停/命中用的那一个
    /// <see cref="RowRectFor"/>。
    ///
    /// 验证工程靠它断言「最后一行完整落在面板内、且落在页脚之上」，而不是在测试里重抄一遍
    /// <c>ListTop / RowHeight / RowInset</c>：重抄出来的期望值与实现的几何各算一套，
    /// 改了一边另一边照样绿。这里刻意返回**含行内边距**的整行矩形（而不是验证码那一段），
    /// 因为要看的正是「这一行的地盘有没有越界」。
    /// </summary>
    internal SKRect ProbeRowRect(int slot) => RowRectFor(slot);
}
