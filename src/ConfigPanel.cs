using System.Diagnostics;
using SkiaSharp;

namespace Nps2FA;

/// <summary>
/// 2FA 配置面板 —— 「在自定义窗口里添加多个 2FA 验证密钥」的全部界面。
///
/// ── 这个面板对输入框的要求是「真的输入框」─────────────────────────────────
/// 用户的原始要求是「要用真实的输入框，必须提供基础的复制、粘贴、剪切等功能」。
/// 所以这里的每个输入框都走 <see cref="TextEdit"/> 的完整编辑语义：
/// <list type="bullet">
///   <item>光标可停在任意位置（含首尾），插入 / 退格 / Delete 都发生在光标处；</item>
///   <item>选区用「光标 + 锚点」表达，于是拖选、Shift+方向键、Ctrl+A 全选都成立；</item>
///   <item>Ctrl+C / Ctrl+X / Ctrl+V / Ctrl+S 走**真正的系统剪贴板**与真实保存，与别的程序互通；</item>
///   <item>输入字符 / 粘贴都**替换选区**（编辑框的通行语义）；</item>
///   <item>在密钥框里粘贴 <c>otpauth://</c> 链接会**自动整条解析**（平台名 / 账号 / 算法 / 位数 / 周期）。</item>
/// </list>
/// 光标以 530ms 周期闪烁，且任何编辑动作之后**立刻回到可见状态**（否则用户会以为输入没生效）。
///
/// ── 面板与窗口的分工 ────────────────────────────────────────────────────
/// 本类**纯绘制 + 纯逻辑**：不创建窗口、不碰 Win32、不引用宿主程序集。
/// 窗口由 <see cref="ConfigWindow"/> 提供，它把消息翻译成这里的方法调用。
/// 这样面板可以在没有窗口的环境里被逐条断言（见验证工程 PanelTests）。
///
/// ★ <see cref="Draw"/> **不清屏** —— 底色与圆角描边归窗口层 ★
/// 用户实测反馈过「窗口背景是透明的，看不到任何文字」，根因就在这里（详见 <see cref="Draw"/>）。
/// 一句话：窗口在调本方法之前已经 <c>ClipRoundRect</c> 到圆角路径上，
/// 而 <c>SKCanvas.Clear</c> 的杀伤范围**正好等于当前 clip** ——
/// 面板里一次 Clear 不多不少把整块窗口内容区清成透明，却留下描边（它在 Restore 之后才画）。
/// 所以清屏是窗口的事，面板只能在这个已被裁好的区域里往上叠内容。
/// </summary>
internal sealed class ConfigPanel
{
    // ====================================================================
    // 尺寸
    // ====================================================================

    /// <summary>窗口最小尺寸（逻辑像素）。低于这个值布局会挤在一起，所以由窗口侧硬性限制。</summary>
    public const float MinWidth = 840f;
    public const float MinHeight = 610f;

    public const int DefaultWidth = 1000;
    public const int DefaultHeight = 700;

    // ---- 几何常量 ----
    private const float Pad = 16f;
    private const float ListWidth = 276f;
    private const float ColumnGap = 16f;
    private const float RowHeight = 38f;
    private const float FieldHeight = 28f;
    private const float FieldGap = 10f;
    private const float LabelWidth = 58f;
    private const float FooterHeight = 96f;
    private const float ButtonHeight = 26f;
    private const float SmallButtonHeight = 24f;
    private const float TitleStrip = UiLayout.TitleStripHeight;
    private const float PreviewHeight = 54f;

    // ---- 操作行（预览卡下面那三个按钮）----
    // 三者**并排**、互不重叠（几何见 EnsureLayout 里的说明 —— 这一行曾经是「一个整行宽的
    // 「应用修改」上面叠着另外两个按钮」，用户实测反馈的就是它）。
    private const float ActionGap = 8f;
    private const float ApplyButtonWidth = 118f;      // 最长文案「添加到列表」5 字 @12px ≈ 60 + 留白
    private const float PasteLinkButtonWidth = 150f;  // 最长文案「从剪贴板解析链接」8 字 ≈ 96 + 留白
    private const float RevertButtonWidth = 92f;      // 「撤销编辑」4 字 ≈ 48 + 留白

    // ---- 扫码添加（用户 2026-09-29 要求）----
    private const float ScanScreenButtonWidth = 92f;   // 「截屏扫码」4 字 ≈ 48 + 留白
    private const float ScanImageButtonWidth = 122f;   // 「导入二维码图片」7 字 ≈ 84 + 留白
    private const float HoverShowButtonWidth = 218f;   // 「悬浮时才显示验证码：已开启」9 字 + 状态 3 字 ≈ 150 + 留白
    private const float CloudSyncButtonWidth = 136f;   // 「坚果云 · 已配置」

    /// <summary>光标闪烁周期（毫秒）。530 是 Windows 的默认值，用户观感最熟悉。</summary>
    private const long CaretBlinkMs = 530;

    private enum Focus { None, Search, Alias, Issuer, Name, Password, Secret, Passphrase, SyncServer, SyncUser, SyncAppPwd, SyncPath, SyncKey }

    private enum PromptKind { None, ExportPassphrase, ImportPassphrase, ConfirmDelete, ConfirmDiscard }

    /// <summary>面板里所有元素的矩形。按窗口尺寸算一次，绘制与命中共用同一份 —— 两处各算一次必然漂移。</summary>
    private sealed class Layout
    {
        public SKRect Search, List, Add, Delete, MoveUp, MoveDown;
        public SKRect Alias, Issuer, Name, Password, PasswordToggle, Secret, SecretToggle;
        public SKRect KindTotp, KindSteam, Digits6, Digits8, Period30, Period60;
        public SKRect AlgSha1, AlgSha256, AlgSha512;
        public SKRect Preview, Apply, Revert, PasteLink;
        public SKRect ScanScreen, ScanImage;

        /// <summary>「悬浮时才显示验证码」开关（用户 2026-10-05）。在扫码行的下一行。</summary>
        public SKRect HoverShowCode;

        /// <summary>「坚果云同步」入口按钮（位于「悬浮时才显示验证码」左侧）。</summary>
        public SKRect CloudSync;

        // ---- 坚果云 / WebDAV 同步弹层 ----
        public SKRect SyncCard;
        public SKRect SyncServer, SyncUser, SyncAppPwd, SyncAppPwdToggle, SyncPath, SyncKey, SyncKeyToggle;
        public SKRect SyncAutoUpload, SyncAutoPull;
        public SKRect SyncTest, SyncUpload, SyncPull, SyncSave, SyncClose;

        /// <summary>编辑器列（右列）内容的左边界。验证工程用它断言"新控件没有溢出到左列"。</summary>
        public float ColumnLeft;
        public SKRect Topmost;
        public SKRect Export, Import, OpenFolder, Save;
        public SKRect Tutorial;
        public SKRect PromptBar, Passphrase, PromptPrimary, PromptDanger, PromptCancel;
        public int VisibleRows = 1;
        public bool Valid;
    }

    private readonly IPanelHost _owner;
    private readonly PanelTheme _theme = PanelTheme.Window;
    private readonly object _sync = new();

    // ---- 数据 ----
    private List<TwoFactorAccount> _accounts = new();
    private PluginPrefs _prefs = new();
    private TwoFactorAccount _draft = new();
    private bool _isNewDraft;
    private int _selected = -1;
    private int _listScroll;
    private readonly List<int> _view = new();

    private string _search = "";
    private string _status = "";
    private long _statusUntil;
    private bool _dirty;

    // ---- 编辑状态 ----
    private Focus _focus = Focus.None;
    private readonly TextEdit _edit = new();
    private float _editScroll;
    private bool _caretOn = true;
    private long _caretHoldUntil;
    private bool _passwordVisible;
    private bool _secretVisible;

    /// <summary>
    /// 当前草稿的密钥是**人手打的**（而不是粘贴 / 链接解析进来的）。
    ///
    /// ★ 为什么值得单独记一个布尔 ★ 用户实测报过「我把验证码输入进 GitHub 并没有成功」。
    /// 这类问题里最要命的一种是**手抄密钥错了一位**：错的串**仍然是合法的 Base32**
    /// （字母表不变、长度不变），所以插件既算得出码、也验不出错 —— 界面一切正常，
    /// 只有平台会说「验证码不对」，而用户完全无从下手。
    /// 粘贴 / 解析进来的密钥不会出这种问题（那是平台给的原文），所以「手打」这件事本身
    /// 就是一条值得当场说出来的线索：<see cref="DrawEditor"/> 里会常驻一行小字提示，
    /// 第一次在密钥框里敲字时还会在状态行把完整原因说一遍。
    /// </summary>
    private bool _secretTyped;

    // 拖选
    private bool _dragging;
    private float _caretSeekX;
    private bool _caretSeekExtend;

    // ---- 提示条（口令 / 确认）----
    private PromptKind _prompt = PromptKind.None;
    private string _passphrase = "";
    private string _pendingImportPath = "";
    private int _pendingDeleteIndex = -1;

    // ---- 坚果云 / WebDAV 同步弹层状态 ----
    private bool _syncModalOpen;
    private WebDavConfig _syncDraft = new();
    private bool _syncAppPwdVisible;
    private bool _syncKeyVisible;
    private bool _syncBusy;
    private bool _syncConfigured;
    private string _syncStatus = "";

    // ---- 鼠标 / 尺寸 ----
    private float _hoverX = -1f, _hoverY = -1f;
    private float _listWheel;
    private int _lastWidth, _lastHeight;
    private readonly Layout _layout = new();

    public ConfigPanel(IPanelHost owner)
    {
        _owner = owner;
        Reload();
    }

    // ====================================================================
    // 对外状态
    // ====================================================================

    /// <summary>是否有未保存的修改。</summary>
    public bool IsDirty { get { lock (_sync) return _dirty; } }

    /// <summary>光标 / 提示条是否需要心跳重绘。</summary>
    public bool NeedsTicks { get { lock (_sync) return _focus != Focus.None || _statusUntil != 0 || _prompt != PromptKind.None; } }

    /// <summary>窗口侧回调：切置顶、重绘、弹文件对话框、真的关窗。</summary>
    public Action? TopmostToggleRequested { get; set; }
    public Action? InvalidateRequested { get; set; }
    public Action? LayoutRefreshRequested { get; set; }
    public Action? DiscardRequested { get; set; }

    /// <summary>
    /// 弹文件对话框：<c>(save, suggestedName, purpose) → path</c>。
    /// <paramref name="purpose"/> 说明"要挑什么"：<c>""</c> = 密钥库备份，<c>"qr"</c> = 二维码图片。
    /// ★ 为什么由面板说"用途"而不是直接给过滤串 ★ 过滤串是 WinForms 的方言，
    ///   面板不引用 WinForms（它要能在验证工程里被编译），也不该知道这种细节。
    /// </summary>
    public Func<bool, string, string, string?>? FileDialogRequested { get; set; }

    /// <summary>当前置顶状态（由窗口注入；面板只据此画按钮，不自己记一份）。</summary>
    public bool TopmostActive { get; set; }

    /// <summary>从磁盘重新装载（导入备份后、或外部保存后）。</summary>
    public void Reload() => Reload(keepSyncModal: false);

    private void Reload(bool keepSyncModal)
    {
        lock (_sync)
        {
            _accounts = _owner.Store.Snapshot().ToList();
            _prefs = _owner.Store.PrefsSnapshot();
            _dirty = false;
            _syncConfigured = _owner.LoadWebDavConfig().IsConfigured;
            if (!keepSyncModal)
            {
                _focus = Focus.None;
                _syncModalOpen = false;
            }
            _prompt = PromptKind.None;

            if (_accounts.Count > 0)
            {
                int index = _accounts.FindIndex(a => a.Id == _prefs.SelectedAccountId);
                Select(index >= 0 ? index : 0, commitCurrent: false);
            }
            else
            {
                _selected = -1;
                _isNewDraft = true;
                _draft = new TwoFactorAccount();
                _secretTyped = false;   // 草稿换了，「这条密钥是人打的」这个判断跟着失效
            }

            if (keepSyncModal && _focus is Focus.SyncServer or Focus.SyncUser or Focus.SyncAppPwd or Focus.SyncPath or Focus.SyncKey)
                BeginEdit(FocusedText(_focus), _focus);

            EnsureLayout(_lastWidth > 0 ? _lastWidth : DefaultWidth, _lastHeight > 0 ? _lastHeight : DefaultHeight, force: true);
        }
    }

    // ====================================================================
    // 绘制
    // ====================================================================

    /// <summary>
    /// 画一帧面板内容。
    ///
    /// ★ 这里**绝不能** <c>canvas.Clear(...)</c> ★ —— 这是用户实测踩出来的（2026-09-26）：
    /// 用户看到的是「配置窗口背景透明、看不到任何文字」。因果链如下：
    /// <list type="number">
    ///   <item><c>PanelWindow.Redraw</c> 先在整块缓冲上画出**实色圆角底**（#1E1E1E）与描边；</item>
    ///   <item>紧接着把画布 <c>ClipRoundRect</c> 到那个圆角路径，**然后**才调本方法；</item>
    ///   <item>本方法原先第一句是 <c>Clear(透明)</c>。实测（SkiaSharp 2.88.8）：
    ///         <c>Clear</c> 清的**正是当前 clip 覆盖的区域** ——
    ///         而此刻的 clip 恰好等于整块窗口内容区，于是底色被抹得一干二净；</item>
    ///   <item>描边是在 <c>Restore</c> 之后画的，躲过了这一劫；
    ///         文字是在 Clear **之后**画的，也还在 —— 但它成了「白字浮在桌面上」，
    ///         在浅色壁纸下等于看不见。用户描述的「看不到任何文字」就是这么来的。</item>
    /// </list>
    /// 结论：底色归窗口层，本方法只负责**往上叠内容**。
    /// 独立渲染本面板时（验证工程）由调用方自己先清屏，与本方法无关。
    /// 回归看守见 <c>RenderPipelineTests</c>（它按 <c>PanelWindow.Redraw</c> 的原顺序复刻整条链路）。
    /// </summary>
    public void Draw(SKCanvas canvas, int width, int height)
    {
        lock (_sync)
        {
            EnsureLayout(width, height);

            DrawTitleStrip(canvas, width);
            DrawAccountList(canvas, width);
            DrawEditor(canvas, width);
            DrawFooter(canvas, width, height);
            if (_prompt != PromptKind.None) DrawPrompt(canvas);
            if (_syncModalOpen) DrawSyncModal(canvas, width, height);
        }
    }

    private void DrawTitleStrip(SKCanvas canvas, int width)
    {
        using var titlePaint = PluginFonts.TextPaint(13.5f);
        string title = "2FA 快捷登录 · 配置";
        titlePaint.Color = _theme.Text;
        PluginFonts.Fit(titlePaint, title);
        canvas.DrawText(title, Pad, TitleStrip / 2f + 5f, titlePaint);

        float titleWidth = titlePaint.MeasureText(title);

        using var subPaint = PluginFonts.TextPaint(10.5f);
        string sub = _dirty ? "有未保存的修改" : "修改保存在本地加密密钥库中";
        subPaint.Color = _dirty ? _theme.Accent : _theme.TextTertiary;
        PluginFonts.Fit(subPaint, sub);
        canvas.DrawText(sub, Pad + titleWidth + 12f, TitleStrip / 2f + 5f, subPaint);

        using var fill = new SKPaint { IsAntialias = true };
        using var text = new SKPaint { IsAntialias = true };
        using var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke };
        WinUi.Button(canvas, _layout.Topmost, TopmostActive ? "已置顶" : "置顶", _theme, fill, text,
            Hover(_layout.Topmost) ? WinUi.State.Hover : WinUi.State.Normal,
            TopmostActive ? WinUi.Style.Accent : WinUi.Style.Standard, 4f, stroke);
    }

    private void DrawAccountList(SKCanvas canvas, int width)
    {
        using var fill = new SKPaint { IsAntialias = true };
        using var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke };
        using var text = new SKPaint { IsAntialias = true };

        DrawField(canvas, _layout.Search, _search, Focus.Search, "搜索：别名 / 平台 / 账号");

        WinUi.Card(canvas, _layout.List, _theme, fill, stroke);

        int visible = _layout.VisibleRows;
        using var rowTitle = PluginFonts.TextPaint(12f);
        using var rowSub = PluginFonts.TextPaint(10.5f);

        for (int slot = 0; slot < visible; slot++)
        {
            int viewIndex = _listScroll + slot;
            if (viewIndex >= _view.Count) break;

            int accountIndex = _view[viewIndex];
            var account = _accounts[accountIndex];
            var row = RowRect(slot);   // 与点击判定同一份几何（见 RowRect 的说明）

            bool selected = accountIndex == _selected;
            if (selected || Hover(row))
            {
                fill.Color = selected ? _theme.ControlFillHover : _theme.ControlFill;
                canvas.DrawRoundRect(row, 5f, 5f, fill);
            }

            // ---- 行尾「上岛」开关（用户 2026-10-05：在配置菜单里选哪些平台出现在岛上）----
            // 点亮 = 这条在岛上的轮播队列里。画成指示灯而不是滑块：行高只有 36，滑块放不下也点不准。
            // ⚠️ 文字截断宽度必须让出它的位置 —— 否则长别名会一直延伸到开关底下，看着能点、点了是选行。
            var toggle = IslandToggleRect(row);
            bool onIsland = IsOnIsland(account);
            bool toggleHover = Hover(toggle);

            using (var dot = new SKPaint { IsAntialias = true })
            using (var ring = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.4f })
            {
                if (onIsland)
                {
                    dot.Color = new SKColor(76, 175, 80);
                    canvas.DrawCircle(toggle.MidX, toggle.MidY, 5f, dot);
                    ring.Color = new SKColor(76, 175, 80);
                }
                else
                {
                    ring.Color = toggleHover ? _theme.SubText : _theme.TextTertiary;
                }
                canvas.DrawCircle(toggle.MidX, toggle.MidY, 7f, ring);
            }

            string rowTitleText = IslandDraw.Truncate(rowTitle, account.Title, row.Width - 44f);
            rowTitle.Color = _theme.Text;
            PluginFonts.Fit(rowTitle, rowTitleText);
            canvas.DrawText(rowTitleText, row.Left + 10f, row.Top + 15f, rowTitle);

            string rowSubText = IslandDraw.Truncate(rowSub, account.Subtitle, row.Width - 44f);
            rowSub.Color = _theme.TextTertiary;
            PluginFonts.Fit(rowSub, rowSubText);
            canvas.DrawText(rowSubText, row.Left + 10f, row.Top + 28f, rowSub);
        }

        if (_view.Count == 0)
        {
            using var empty = PluginFonts.TextPaint(11.5f);
            string message = _accounts.Count == 0 ? "还没有账户，点下面「新增」开始" : "没有匹配的账户";
            empty.Color = _theme.TextTertiary;
            PluginFonts.Fit(empty, message);
            canvas.DrawText(message, _layout.List.Left + 12f, _layout.List.Top + 26f, empty);
        }

        WinUi.Button(canvas, _layout.Add, "新增", _theme, fill, text,
            Hover(_layout.Add) ? WinUi.State.Hover : WinUi.State.Normal, WinUi.Style.Accent, 4f, stroke);

        bool canDelete = _selected >= 0;
        WinUi.Button(canvas, _layout.Delete, "删除", _theme, fill, text,
            !canDelete ? WinUi.State.Disabled : Hover(_layout.Delete) ? WinUi.State.Hover : WinUi.State.Normal,
            WinUi.Style.Danger, 4f, stroke);
        WinUi.Button(canvas, _layout.MoveUp, "上移", _theme, fill, text,
            !canDelete ? WinUi.State.Disabled : Hover(_layout.MoveUp) ? WinUi.State.Hover : WinUi.State.Normal,
            WinUi.Style.Standard, 4f, stroke);
        WinUi.Button(canvas, _layout.MoveDown, "下移", _theme, fill, text,
            !canDelete ? WinUi.State.Disabled : Hover(_layout.MoveDown) ? WinUi.State.Hover : WinUi.State.Normal,
            WinUi.Style.Standard, 4f, stroke);
    }

    private void DrawEditor(SKCanvas canvas, int width)
    {
        using var fill = new SKPaint { IsAntialias = true };
        using var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke };
        using var text = new SKPaint { IsAntialias = true };
        using var label = PluginFonts.TextPaint(11.5f);

        bool steam = _draft.Kind == OtpKind.Steam;

        // ① 别名
        DrawLabel(canvas, label, "别名", _layout.Alias);
        DrawField(canvas, _layout.Alias, _draft.Alias, Focus.Alias, "用来区分多条记录的备注，例如「公司 GitHub」");

        // ② 平台 / 账号
        DrawLabel(canvas, label, "平台", _layout.Issuer);
        DrawField(canvas, _layout.Issuer, _draft.Issuer, Focus.Issuer, "平台名，如 GitHub / Google");

        DrawLabel(canvas, label, "账号", _layout.Name);
        DrawField(canvas, _layout.Name, _draft.Name, Focus.Name, "该平台上的账号 / 邮箱");

        // ③ 密码 + 显示切换（可选，供详情页「三连」一键顺序粘贴）
        DrawLabel(canvas, label, "密码", _layout.Password);
        DrawField(canvas, _layout.Password, _passwordVisible ? _draft.Password : Mask(_draft.Password), Focus.Password,
            "可选登录密码（AES-GCM 加密存本地，不进 Win+V 历史）");
        WinUi.Button(canvas, _layout.PasswordToggle, _passwordVisible ? "隐藏" : "显示", _theme, fill, text,
            Hover(_layout.PasswordToggle) ? WinUi.State.Hover : WinUi.State.Normal, WinUi.Style.Subtle, 4f, stroke);

        // ④ 密钥 + 显示切换
        DrawLabel(canvas, label, "密钥", _layout.Secret);
        DrawField(canvas, _layout.Secret, _secretVisible ? _draft.Secret : Mask(_draft.Secret), Focus.Secret,
            "粘贴 Base32 密钥、otpauth:// 或 邮箱----密码----2FA");
        WinUi.Button(canvas, _layout.SecretToggle, _secretVisible ? "隐藏" : "显示", _theme, fill, text,
            Hover(_layout.SecretToggle) ? WinUi.State.Hover : WinUi.State.Normal, WinUi.Style.Subtle, 4f, stroke);

        // ④ 类型 / 码长
        DrawLabel(canvas, label, "类型", _layout.KindTotp);
        DrawSegments(canvas, new[] { _layout.KindTotp, _layout.KindSteam }, new[] { "标准 TOTP", "Steam" },
            (int)_draft.Kind);

        DrawLabel(canvas, label, "码长", _layout.Digits6);
        DrawSegments(canvas, new[] { _layout.Digits6, _layout.Digits8 }, new[] { "6", "8" },
            Array.IndexOf(Totp.AllowedDigits, _draft.Digits), enabled: !steam);

        using (var notePaint = PluginFonts.TextPaint(10.5f))
        {
            notePaint.Color = _theme.TextTertiary;
            string note = steam
                ? "Steam Guard 固定 5 位 / 30 秒 / SHA1，上面几项自动锁定"
                : _secretTyped && _draft.Secret.Length >= 8
                    ? "密钥是手打的：错一位仍是合法 Base32，码会永远不对"     // 见 _secretTyped 的说明
                    : "";
            if (note.Length > 0)
            {
                PluginFonts.Fit(notePaint, note);
                canvas.DrawText(note, _layout.Digits8.Right + 14f, _layout.KindTotp.MidY + 3.5f, notePaint);
            }
        }

        // ⑤ 周期 / 算法
        DrawLabel(canvas, label, "周期", _layout.Period30);
        DrawSegments(canvas, new[] { _layout.Period30, _layout.Period60 }, new[] { "30 秒", "60 秒" },
            Array.IndexOf(Totp.AllowedPeriods, _draft.Period), enabled: !steam);

        DrawLabel(canvas, label, "算法", _layout.AlgSha1);
        DrawSegments(canvas, new[] { _layout.AlgSha1, _layout.AlgSha256, _layout.AlgSha512 },
            new[] { "SHA1", "SHA256", "SHA512" }, (int)_draft.Algorithm, enabled: !steam);

        // ⑥ 实时预览
        DrawPreview(canvas);

        // ⑦ 操作
        WinUi.Button(canvas, _layout.Apply, _isNewDraft ? "添加到列表" : "应用修改", _theme, fill, text,
            Hover(_layout.Apply) ? WinUi.State.Hover : WinUi.State.Normal, WinUi.Style.Accent, 4f, stroke);
        WinUi.Button(canvas, _layout.Revert, "撤销编辑", _theme, fill, text,
            Hover(_layout.Revert) ? WinUi.State.Hover : WinUi.State.Normal, WinUi.Style.Standard, 4f, stroke);
        WinUi.Button(canvas, _layout.PasteLink, "从剪贴板解析导入", _theme, fill, text,
            Hover(_layout.PasteLink) ? WinUi.State.Hover : WinUi.State.Normal, WinUi.Style.Standard, 4f, stroke);

        // 扫码添加（用户 2026-09-29 要求）：与「从剪贴板解析链接」同一族的入口 ——
        // 都是"把平台给的东西快速变成一条记录"；用 Subtle 表示它们不写数据、只填编辑区。
        // 位置在操作行的**下一行**（原因见 EnsureLayout：并排塞不下，最左那个会压到列表列上）。
        WinUi.Button(canvas, _layout.ScanScreen, "截屏扫码", _theme, fill, text,
            Hover(_layout.ScanScreen) ? WinUi.State.Hover : WinUi.State.Normal, WinUi.Style.Subtle, 4f, stroke);
        WinUi.Button(canvas, _layout.ScanImage, "导入二维码图片", _theme, fill, text,
            Hover(_layout.ScanImage) ? WinUi.State.Hover : WinUi.State.Normal, WinUi.Style.Subtle, 4f, stroke);

        // 显示设置（用户 2026-10-05）：开关的当前状态直接写进文案 —— 面板里没有空间画滑块，
        // 文本自述状态也最不会看错。改动走面板统一的「记下 → 保存」模型（与选中项一致），
        // 因为 Save 会把整个偏好副本写回密钥库，绕开它直接写库的值会被下一次保存覆盖。
        WinUi.Button(canvas, _layout.CloudSync,
            _syncConfigured ? "坚果云 · 已配置" : "坚果云同步",
            _theme, fill, text,
            Hover(_layout.CloudSync) ? WinUi.State.Hover : WinUi.State.Normal,
            _syncConfigured ? WinUi.Style.Accent : WinUi.Style.Subtle,
            4f, stroke);
        WinUi.Button(canvas, _layout.HoverShowCode,
            _prefs.HoverToShowCode ? "悬浮时才显示验证码：已开启" : "悬浮时才显示验证码：已关闭",
            _theme, fill, text,
            Hover(_layout.HoverShowCode) ? WinUi.State.Hover : WinUi.State.Normal, WinUi.Style.Subtle, 4f, stroke);
    }

    private void DrawPreview(SKCanvas canvas)
    {
        var rect = _layout.Preview;
        using var fill = new SKPaint { IsAntialias = true };
        WinUi.Card(canvas, rect, _theme, fill, null);

        using var label = PluginFonts.TextPaint(11.5f);
        DrawLabel(canvas, label, "预览", rect);

        string error = _draft.Validate();
        using var note = PluginFonts.TextPaint(11f);

        if (error.Length > 0)
        {
            string message = "密钥还不可用：" + error;
            note.Color = _theme.Error;
            PluginFonts.Fit(note, message);
            canvas.DrawText(message, rect.Left + LabelWidth, rect.MidY + 4f, note);
            return;
        }

        long now = Totp.NowUnixSeconds();
        string code = _draft.CodeAt(now);
        int remaining = _draft.RemainingSecondsAt(now);
        float ratio = Totp.RemainingRatio(_draft.Kind, _draft.Period, now);
        string display = IslandDraw.FormatCode(code, _draft.Kind);

        using var value = PluginFonts.TextPaint(18f);
        value.Color = _theme.Text;
        float width = Measure(value, display);
        canvas.DrawText(display, rect.Left + LabelWidth, rect.MidY + 2f, value);

        note.Color = ratio <= IslandDraw.WarnRatio ? IslandDraw.ProgressColor(ratio) : _theme.SubText;
        string tail = $"{remaining} 秒后刷新";
        PluginFonts.Fit(note, tail);
        canvas.DrawText(tail, rect.Left + LabelWidth + width + 16f, rect.MidY + 4f, note);

        float barLeft = rect.Left + LabelWidth;
        float barRight = rect.Right - 14f;
        float barY = rect.Bottom - 9f;
        using (var bar = new SKPaint { IsAntialias = true })
        {
            bar.Color = _theme.Divider;
            canvas.DrawRoundRect(new SKRect(barLeft, barY, barRight, barY + 3f), 1.5f, 1.5f, bar);
            bar.Color = IslandDraw.ProgressColor(ratio);
            canvas.DrawRoundRect(new SKRect(barLeft, barY, barLeft + (barRight - barLeft) * ratio, barY + 3f), 1.5f, 1.5f, bar);
        }
    }

    private void DrawFooter(SKCanvas canvas, int width, int height)
    {
        using var fill = new SKPaint { IsAntialias = true };
        using var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke };
        using var text = new SKPaint { IsAntialias = true };

        float top = height - FooterHeight;

        using (var divider = new SKPaint { IsAntialias = true })
        {
            divider.Color = _theme.Divider;
            canvas.DrawRect(new SKRect(Pad, top, width - Pad, top + 1f), divider);
        }

        // 数据位置必须显示**真实**路径：用户最需要知道的一件事就是「我的密钥存哪了」，
        // 而最坏情况下（插件目录不可写）它会换到别处 —— 那更要如实说。
        //
        // ★ 两行文字都必须止步于最左边那个按钮 ★
        // 底栏这一行里文字与按钮共用同一条水平带（文字基线 +22 / +42，按钮带 +14..+40），
        // 不截断的话长路径会一路画进按钮底下、被按钮盖掉后半截 —— 那看起来像文字被裁了一块。
        // 以前靠「按钮恰好画在空白处」侥幸成立，加入「配置教程」之后可用宽度更窄，所以这里钉死。
        float noteMaxWidth = Math.Max(120f, _layout.Tutorial.Left - 12f - Pad);

        using (var note = PluginFonts.TextPaint(10.5f))
        {
            note.Color = _theme.TextTertiary;
            string location = IslandDraw.Truncate(note, "密钥库：" + AccountStore.LocationDescription, noteMaxWidth);
            PluginFonts.Fit(note, location);
            canvas.DrawText(location, Pad, top + 22f, note);

            string rawStatus = _status.Length > 0 ? _status : _owner.Store.Status;
            note.Color = _status.Length > 0 ? _theme.Accent : _theme.SubText;
            string status = IslandDraw.Truncate(note, rawStatus, noteMaxWidth);
            PluginFonts.Fit(note, status);
            canvas.DrawText(status, Pad, top + 42f, note);
        }

        // 「配置教程」—— 最左，离「保存」最远（误点代价最小）。点了之后由宿主侧
        // 把 Markdown 落盘、编译成 HTML 并唤起默认浏览器，见 IPanelHost.OpenTutorial。
        WinUi.Button(canvas, _layout.Tutorial, "配置教程", _theme, fill, text,
            Hover(_layout.Tutorial) ? WinUi.State.Hover : WinUi.State.Normal, WinUi.Style.Subtle, 4f, stroke);
        WinUi.Button(canvas, _layout.Export, "导出备份", _theme, fill, text,
            Hover(_layout.Export) ? WinUi.State.Hover : WinUi.State.Normal, WinUi.Style.Standard, 4f, stroke);
        WinUi.Button(canvas, _layout.Import, "导入备份", _theme, fill, text,
            Hover(_layout.Import) ? WinUi.State.Hover : WinUi.State.Normal, WinUi.Style.Standard, 4f, stroke);
        WinUi.Button(canvas, _layout.OpenFolder, "打开文件夹", _theme, fill, text,
            Hover(_layout.OpenFolder) ? WinUi.State.Hover : WinUi.State.Normal, WinUi.Style.Subtle, 4f, stroke);
        WinUi.Button(canvas, _layout.Save, _dirty ? "保存" : "已保存", _theme, fill, text,
            Hover(_layout.Save) ? WinUi.State.Hover : WinUi.State.Normal,
            _dirty ? WinUi.Style.Accent : WinUi.Style.Standard, 4f, stroke);
    }

    private void DrawPrompt(SKCanvas canvas)
    {
        using var fill = new SKPaint { IsAntialias = true };
        using var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke };
        using var text = new SKPaint { IsAntialias = true };

        var bar = _layout.PromptBar;
        WinUi.Card(canvas, bar, _theme, fill, stroke);

        string message = _prompt switch
        {
            PromptKind.ExportPassphrase => "设置备份口令（至少 8 位）：换设备 / 重装系统后凭它恢复全部密钥",
            PromptKind.ImportPassphrase => string.IsNullOrEmpty(_pendingImportPath)
                ? "输入备份口令（来自本机本账户的备份可留空）"
                : $"输入备份口令 · {System.IO.Path.GetFileName(_pendingImportPath)}（来自本机本账户可留空）",
            PromptKind.ConfirmDelete => _pendingDeleteIndex >= 0 && _pendingDeleteIndex < _accounts.Count
                ? $"确定删除「{_accounts[_pendingDeleteIndex].Title}」？删除后只能靠备份恢复"
                : "确定删除这一条？",
            _ => "有未保存的修改。要保存后再关闭，还是直接丢弃？",
        };

        using var label = PluginFonts.TextPaint(11.5f);
        label.Color = _prompt == PromptKind.ConfirmDelete ? _theme.Error : _theme.Text;
        PluginFonts.Fit(label, message);
        canvas.DrawText(message, bar.Left + 12f, bar.Top + 22f, label);

        bool needsInput = _prompt is PromptKind.ExportPassphrase or PromptKind.ImportPassphrase;
        if (needsInput)
        {
            DrawField(canvas, _layout.Passphrase, _passphrase, Focus.Passphrase, "备份口令");
        }

        switch (_prompt)
        {
            case PromptKind.ConfirmDiscard:
                WinUi.Button(canvas, _layout.PromptDanger, "放弃并关闭", _theme, fill, text,
                    Hover(_layout.PromptDanger) ? WinUi.State.Hover : WinUi.State.Normal, WinUi.Style.Danger, 4f, stroke);
                WinUi.Button(canvas, _layout.PromptPrimary, "保存并关闭", _theme, fill, text,
                    Hover(_layout.PromptPrimary) ? WinUi.State.Hover : WinUi.State.Normal, WinUi.Style.Accent, 4f, stroke);
                break;

            case PromptKind.ConfirmDelete:
                WinUi.Button(canvas, _layout.PromptPrimary, "删除", _theme, fill, text,
                    Hover(_layout.PromptPrimary) ? WinUi.State.Hover : WinUi.State.Normal, WinUi.Style.Danger, 4f, stroke);
                break;

            default:
                WinUi.Button(canvas, _layout.PromptPrimary, "确定", _theme, fill, text,
                    Hover(_layout.PromptPrimary) ? WinUi.State.Hover : WinUi.State.Normal, WinUi.Style.Accent, 4f, stroke);
                break;
        }

        WinUi.Button(canvas, _layout.PromptCancel, "取消", _theme, fill, text,
            Hover(_layout.PromptCancel) ? WinUi.State.Hover : WinUi.State.Normal, WinUi.Style.Standard, 4f, stroke);
    }

    // ====================================================================
    // 绘制小工具
    // ====================================================================

    private bool Hover(SKRect rect)
        => _hoverX >= rect.Left && _hoverX <= rect.Right && _hoverY >= rect.Top && _hoverY <= rect.Bottom;

    private static float Measure(SKPaint paint, string text)
    {
        PluginFonts.Fit(paint, text);
        return paint.MeasureText(text);
    }

    private static string Mask(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return new string('•', Math.Min(value.Length, 64));
    }

    private void DrawLabel(SKCanvas canvas, SKPaint paint, string label, SKRect field)
    {
        paint.Color = _theme.SubText;
        PluginFonts.Fit(paint, label);
        canvas.DrawText(label, field.Left - paint.MeasureText(label) - 10f, field.MidY + 4f, paint);
    }

    private void DrawField(SKCanvas canvas, SKRect rect, string? value, Focus field, string placeholder)
    {
        bool focused = _focus == field;

        using var fill = new SKPaint { IsAntialias = true };
        using var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke };
        WinUi.Field(canvas, rect, _theme, fill, stroke,
            Hover(rect) ? WinUi.State.Hover : WinUi.State.Normal, focused);

        // ★ 聚焦时必须画 _edit.Text 本体 ★
        // 光标与选区都是按 _edit 的文本算出来的；这里若改画别的串（占位符、掩码、外部传入的旧值），
        // 光标位置就会与看到的字符对不上 —— 那是这类自绘输入框最典型、也最难自查的 bug。
        string text = focused ? _edit.Text : (value ?? "");

        float innerLeft = rect.Left + 8f;
        float innerRight = rect.Right - 8f;
        float innerWidth = Math.Max(1f, innerRight - innerLeft);

        using var paint = PluginFonts.TextPaint(12f);

        if (text.Length == 0 && !focused)
        {
            paint.Color = _theme.TextTertiary;
            PluginFonts.Fit(paint, placeholder);
            canvas.DrawText(placeholder, innerLeft, rect.MidY + 4f, paint);
            return;
        }

        PluginFonts.Fit(paint, text);

        if (focused)
        {
            float caretX = TextGeometry.CaretOffset(t => Measure(paint, t), text, _edit.Caret);
            _editScroll = TextGeometry.ScrollToShow(caretX, _editScroll, innerWidth);
        }

        canvas.Save();
        canvas.ClipRect(new SKRect(innerLeft, rect.Top + 2f, innerRight, rect.Bottom - 2f));

        float drawX = innerLeft - (focused ? _editScroll : 0f);

        if (focused && _edit.HasSelection)
        {
            var (selX, selWidth) = TextGeometry.SelectionBox(t => Measure(paint, t), text, _edit.SelectionStart, _edit.SelectionEnd);
            fill.Color = _theme.Accent.WithAlpha(90);
            canvas.DrawRect(new SKRect(drawX + selX, rect.Top + 4f, drawX + selX + selWidth, rect.Bottom - 4f), fill);
        }

        paint.Color = _theme.Text;
        canvas.DrawText(text, drawX, rect.MidY + 4f, paint);

        if (focused && _caretOn)
        {
            float caretX = drawX + TextGeometry.CaretOffset(t => Measure(paint, t), text, _edit.Caret);
            stroke.Color = _theme.Text;
            stroke.StrokeWidth = 1.5f;
            canvas.DrawLine(caretX, rect.Top + 5f, caretX, rect.Bottom - 5f, stroke);
        }

        canvas.Restore();
    }

    private void DrawSegments(SKCanvas canvas, SKRect[] rects, string[] labels, int selectedIndex, bool enabled = true)
    {
        using var fill = new SKPaint { IsAntialias = true };
        using var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke };
        using var text = new SKPaint { IsAntialias = true };

        for (int i = 0; i < rects.Length && i < labels.Length; i++)
        {
            var state = !enabled ? WinUi.State.Disabled : Hover(rects[i]) ? WinUi.State.Hover : WinUi.State.Normal;
            var style = enabled && i == selectedIndex ? WinUi.Style.Accent : WinUi.Style.Standard;
            WinUi.Button(canvas, rects[i], labels[i], _theme, fill, text, state, style, 4f, stroke);
        }
    }

    // ====================================================================
    // 布局
    // ====================================================================

    private void EnsureLayout(int width, int height, bool force = false)
    {
        if (width <= 0 || height <= 0) return;
        if (!force && _layout.Valid && width == _lastWidth && height == _lastHeight) return;

        _lastWidth = width;
        _lastHeight = height;

        float bodyTop = TitleStrip + 14f;
        float bodyBottom = height - FooterHeight - 10f;

        // ---- 左列 ----
        var search = new SKRect(Pad, bodyTop, Pad + ListWidth, bodyTop + FieldHeight);
        float buttonsTop = bodyBottom - SmallButtonHeight;
        var list = new SKRect(Pad, search.Bottom + 10f, Pad + ListWidth, buttonsTop - 10f);

        float buttonWidth = (ListWidth - 3 * 8f) / 4f;
        var add = new SKRect(Pad, buttonsTop, Pad + buttonWidth, buttonsTop + SmallButtonHeight);
        var del = new SKRect(add.Right + 8f, buttonsTop, add.Right + 8f + buttonWidth, buttonsTop + SmallButtonHeight);
        var up = new SKRect(del.Right + 8f, buttonsTop, del.Right + 8f + buttonWidth, buttonsTop + SmallButtonHeight);
        var down = new SKRect(up.Right + 8f, buttonsTop, up.Right + 8f + buttonWidth, buttonsTop + SmallButtonHeight);

        _layout.Search = search;
        _layout.List = list;
        _layout.Add = add;
        _layout.Delete = del;
        _layout.MoveUp = up;
        _layout.MoveDown = down;

        // ---- 右列 ----
        float left = Pad + ListWidth + ColumnGap;
        float right = Math.Max(left + 240f, width - Pad);
        float fieldLeft = left + LabelWidth;
        _layout.ColumnLeft = fieldLeft;
        float top = bodyTop + 8f;

        var alias = new SKRect(fieldLeft, top, right, top + FieldHeight);
        var issuer = new SKRect(fieldLeft, alias.Bottom + FieldGap, right, alias.Bottom + FieldGap + FieldHeight);
        var name = new SKRect(fieldLeft, issuer.Bottom + FieldGap, right, issuer.Bottom + FieldGap + FieldHeight);
        var password = new SKRect(fieldLeft, name.Bottom + FieldGap, right - 62f - 8f, name.Bottom + FieldGap + FieldHeight);
        var secret = new SKRect(fieldLeft, password.Bottom + FieldGap, right - 62f - 8f, password.Bottom + FieldGap + FieldHeight);
        var kind = new SKRect(fieldLeft, secret.Bottom + FieldGap + 4f, right, secret.Bottom + FieldGap + 4f + SmallButtonHeight);
        var period = new SKRect(fieldLeft, kind.Bottom + FieldGap, right, kind.Bottom + FieldGap + SmallButtonHeight);
        var preview = new SKRect(fieldLeft, period.Bottom + FieldGap + 4f, right, period.Bottom + FieldGap + 4f + PreviewHeight);

        _layout.Alias = alias;
        _layout.Issuer = issuer;
        _layout.Name = name;
        _layout.Password = password;
        _layout.PasswordToggle = new SKRect(right - 62f, password.Top + 2f, right, password.Top + 2f + SmallButtonHeight);
        _layout.Secret = secret;
        _layout.SecretToggle = new SKRect(right - 62f, secret.Top + 2f, right, secret.Top + 2f + SmallButtonHeight);
        _layout.KindTotp = new SKRect(kind.Left, kind.Top, kind.Left + 90f, kind.Bottom);
        _layout.KindSteam = new SKRect(_layout.KindTotp.Right + 6f, kind.Top, _layout.KindTotp.Right + 6f + 68f, kind.Bottom);
        _layout.Digits6 = new SKRect(_layout.KindSteam.Right + 24f + LabelWidth, kind.Top,
            _layout.KindSteam.Right + 24f + LabelWidth + 42f, kind.Bottom);
        _layout.Digits8 = new SKRect(_layout.Digits6.Right + 6f, kind.Top, _layout.Digits6.Right + 6f + 42f, kind.Bottom);
        _layout.Period30 = new SKRect(period.Left, period.Top, period.Left + 54f, period.Bottom);
        _layout.Period60 = new SKRect(_layout.Period30.Right + 6f, period.Top, _layout.Period30.Right + 6f + 54f, period.Bottom);
        _layout.AlgSha1 = new SKRect(_layout.Period60.Right + 24f + LabelWidth, period.Top,
            _layout.Period60.Right + 24f + LabelWidth + 66f, period.Bottom);
        _layout.AlgSha256 = new SKRect(_layout.AlgSha1.Right + 6f, period.Top, _layout.AlgSha1.Right + 6f + 76f, period.Bottom);
        _layout.AlgSha512 = new SKRect(_layout.AlgSha256.Right + 6f, period.Top, _layout.AlgSha256.Right + 6f + 76f, period.Bottom);
        _layout.Preview = preview;

        // ---- ⑦ 操作行：三个按钮**并排**，主操作(「应用修改」)贴在右端 ----
        //
        // ★ 这一行曾经是错的（用户实测反馈「应用修改的按钮宽度异常」）★
        // 旧写法是：
        //     Apply  = 从 fieldLeft 一直拉到 right（**整行宽**）
        //     Revert / PasteLink = 叠画在 Apply 的**左侧**（起点都是 apply.Left）
        // 于是有两处后果，且都很难自查：
        //   ① 视觉上是一条通栏的蓝色强调条，中间还压着两个标准色按钮 —— 就是「宽度异常」；
        //   ② 命中判断里 Apply 排在最前、而它包含整行，所以点「撤销编辑」「从剪贴板解析链接」
        //      永远会进 ApplyDraft()：这两个按钮**从上线起就没有生效过**。
        //      而「从剪贴板解析链接」正是「把 GitHub 给的 otpauth 链接导进来」的入口，
        //      点不动它，用户就只能手抄 32 位密钥 —— 这是「验证码不对」最现实的来源之一。
        //
        // 现在改成 WinUI 的标准排布：次要操作在左、主操作在右，三者互不重叠。
        float actionsTop = preview.Bottom + FieldGap + 4f;
        float actionsBottom = actionsTop + ButtonHeight;
        var apply = new SKRect(right - ApplyButtonWidth, actionsTop, right, actionsBottom);
        var pasteLink = new SKRect(apply.Left - ActionGap - PasteLinkButtonWidth, actionsTop,
            apply.Left - ActionGap, actionsBottom);
        var revert = new SKRect(pasteLink.Left - ActionGap - RevertButtonWidth, actionsTop,
            pasteLink.Left - ActionGap, actionsBottom);

        // ---- 扫码添加（用户 2026-09-29 要求）：**单独一行**，右对齐 ----
        //
        // ★ 为什么不塞进上面那一行 ★
        // 编辑器列的可用宽度是 right - fieldLeft（最小窗口 840 时只有约 458 像素），
        // 而"应用修改 / 从剪贴板解析链接 / 撤销编辑"三个按钮已经占掉 376 像素。
        // 再并排塞两个（92 + 8 + 122 = 222）必然溢出 —— 最左边那个会**压到左边的列表列上**，
        // 既难看又会与列表的点击区重叠。所以它们另起一行：这一行只需要 222 像素，绰绰有余。
        // 垂直方向是够的（编辑器列底部到页脚还有约 96 像素余量，这一行只用 26 + 8）。
        //
        // 同样遵守「已有按钮的位置不动」：原来三个按钮的坐标一个都没改。
        float scanTop = actionsBottom + ActionGap;
        var scanScreen = new SKRect(right - ScanScreenButtonWidth, scanTop, right, scanTop + ButtonHeight);
        var scanImage = new SKRect(scanScreen.Left - ActionGap - ScanImageButtonWidth, scanTop,
            scanScreen.Left - ActionGap, scanTop + ButtonHeight);

        // ---- 显示设置（用户 2026-10-05）：扫码行的下一行，同样右对齐 ----
        // 「悬浮时才显示验证码」：开关文案里直接带当前状态（面板里的开关没有另画滑块的空间，
        // 文本自述状态最省地方也最不会看错）。与扫码行同一套纪律：右对齐、不碰既有按钮。
        float showTop = scanTop + ButtonHeight + ActionGap;
        var hoverShow = new SKRect(right - HoverShowButtonWidth, showTop, right, showTop + ButtonHeight);
        var cloudSync = new SKRect(hoverShow.Left - ActionGap - CloudSyncButtonWidth, showTop,
            hoverShow.Left - ActionGap, showTop + ButtonHeight);

        _layout.Apply = apply;
        _layout.PasteLink = pasteLink;
        _layout.Revert = revert;
        _layout.ScanScreen = scanScreen;
        _layout.ScanImage = scanImage;
        _layout.HoverShowCode = hoverShow;
        _layout.CloudSync = cloudSync;

        // ---- 坚果云 / WebDAV 同步弹层 ----
        float cw = Math.Min(650f, Math.Max(520f, width - 64f));
        float ch = 398f;
        float cx = (width - cw) / 2f;
        float cy = (height - ch) / 2f;
        var syncCard = new SKRect(cx, cy, cx + cw, cy + ch);
        _layout.SyncCard = syncCard;

        float sPad = 20f;
        float sLabelW = 68f;
        float sFieldLeft = syncCard.Left + sPad + sLabelW;
        float sFieldRight = syncCard.Right - sPad;
        float sTop = syncCard.Top + 62f;
        float sGap = 10f;

        var sServer = new SKRect(sFieldLeft, sTop, sFieldRight, sTop + FieldHeight);
        var sUser = new SKRect(sFieldLeft, sServer.Bottom + sGap, sFieldRight, sServer.Bottom + sGap + FieldHeight);
        var sAppPwd = new SKRect(sFieldLeft, sUser.Bottom + sGap, sFieldRight - 62f - 8f, sUser.Bottom + sGap + FieldHeight);
        var sPath = new SKRect(sFieldLeft, sAppPwd.Bottom + sGap, sFieldRight, sAppPwd.Bottom + sGap + FieldHeight);
        var sKey = new SKRect(sFieldLeft, sPath.Bottom + sGap, sFieldRight - 62f - 8f, sPath.Bottom + sGap + FieldHeight);

        _layout.SyncServer = sServer;
        _layout.SyncUser = sUser;
        _layout.SyncAppPwd = sAppPwd;
        _layout.SyncAppPwdToggle = new SKRect(sFieldRight - 62f, sAppPwd.Top + 2f, sFieldRight, sAppPwd.Top + 2f + SmallButtonHeight);
        _layout.SyncPath = sPath;
        _layout.SyncKey = sKey;
        _layout.SyncKeyToggle = new SKRect(sFieldRight - 62f, sKey.Top + 2f, sFieldRight, sKey.Top + 2f + SmallButtonHeight);

        float tTop = sKey.Bottom + 14f;
        float tW = (sFieldRight - sFieldLeft - 10f) / 2f;
        _layout.SyncAutoUpload = new SKRect(sFieldLeft, tTop, sFieldLeft + tW, tTop + ButtonHeight);
        _layout.SyncAutoPull = new SKRect(sFieldLeft + tW + 10f, tTop, sFieldRight, tTop + ButtonHeight);

        float bTop = tTop + ButtonHeight + 16f;
        float bGap = 8f;
        float bLeft = syncCard.Left + sPad;
        _layout.SyncTest = new SKRect(bLeft, bTop, bLeft + 92f, bTop + ButtonHeight);
        _layout.SyncUpload = new SKRect(_layout.SyncTest.Right + bGap, bTop, _layout.SyncTest.Right + bGap + 92f, bTop + ButtonHeight);
        _layout.SyncPull = new SKRect(_layout.SyncUpload.Right + bGap, bTop, _layout.SyncUpload.Right + bGap + 92f, bTop + ButtonHeight);
        _layout.SyncClose = new SKRect(sFieldRight - 72f, bTop, sFieldRight, bTop + ButtonHeight);
        _layout.SyncSave = new SKRect(_layout.SyncClose.Left - bGap - 96f, bTop, _layout.SyncClose.Left - bGap, bTop + ButtonHeight);

        // ---- 标题条上的置顶按钮（要给右上角关闭按钮让路）----
        float closeLeft = width - UiLayout.CloseButtonRightInset - UiLayout.CloseButtonRadius;
        _layout.Topmost = new SKRect(closeLeft - 10f - 74f, 6f, closeLeft - 10f, 6f + 22f);

        // ---- 底栏按钮 ----
        //
        // ★ 从右往左排，最右那个位置永远固定 ★ 肌肉记忆才有用：说话之间加一个按钮，
        //   「保存」就换位置的话，用户会点错（保存与导入的后果完全不同）。
        //   所以新增的「配置教程」只能往**左边**长，右侧那四个的相对次序与位置一律不动。
        //
        // ★ 为什么「配置教程」放最左 ★ 它是最不可能被频繁点的那个（读一次就够），
        //   放在离「保存」最远的地方，误点代价最小。
        float footerTop = height - FooterHeight;
        float fr = width - Pad;
        var save = new SKRect(fr - 118f, footerTop + 14f, fr, footerTop + 14f + ButtonHeight);
        var open = new SKRect(save.Left - 8f - 106f, save.Top, save.Left - 8f, save.Bottom);
        var import = new SKRect(open.Left - 8f - 106f, save.Top, open.Left - 8f, save.Bottom);
        var export = new SKRect(import.Left - 8f - 106f, save.Top, import.Left - 8f, save.Bottom);
        var tutorial = new SKRect(export.Left - 8f - 106f, save.Top, export.Left - 8f, save.Bottom);
        _layout.Save = save;
        _layout.OpenFolder = open;
        _layout.Import = import;
        _layout.Export = export;
        _layout.Tutorial = tutorial;

        // ---- 提示条 ----
        var promptBar = new SKRect(Pad, footerTop + 52f, width - Pad, height - 6f);
        _layout.PromptBar = promptBar;
        float pr = promptBar.Right - 12f;
        var cancel = new SKRect(pr - 88f, promptBar.Bottom - 36f, pr, promptBar.Bottom - 10f);
        var primary = new SKRect(cancel.Left - 8f - 118f, cancel.Top, cancel.Left - 8f, cancel.Bottom);
        var danger = new SKRect(primary.Left - 8f - 118f, cancel.Top, primary.Left - 8f, cancel.Bottom);
        _layout.PromptCancel = cancel;
        _layout.PromptPrimary = primary;
        _layout.PromptDanger = danger;
        _layout.Passphrase = new SKRect(promptBar.Left + 12f, cancel.Top, danger.Left - 14f, cancel.Bottom);

        _layout.Valid = true;
        RebuildView();
    }

    private void RebuildView()
    {
        _view.Clear();
        string query = _search.Trim();

        for (int i = 0; i < _accounts.Count; i++)
        {
            var account = _accounts[i];
            if (query.Length == 0
                || account.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || account.Issuer.Contains(query, StringComparison.OrdinalIgnoreCase)
                || account.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || account.Alias.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                _view.Add(i);
            }
        }

        _layout.VisibleRows = Math.Max(1, (int)((_layout.List.Height - 8f) / RowHeight));
        _listScroll = Math.Clamp(_listScroll, 0, Math.Max(0, _view.Count - _layout.VisibleRows));
    }

    /// <summary>窗口是否应当把这一点交给面板（而不是当成标题条拖动区）。</summary>
    public bool WantsMouseAt(float x, float y)
    {
        lock (_sync)
        {
            if (!_layout.Valid) return false;
            return y <= TitleStrip && x >= _layout.Topmost.Left - 4f && x <= _layout.Topmost.Right + 4f;
        }
    }

    // ====================================================================
    // 鼠标
    // ====================================================================

    public void OnMouseDown(float x, float y)
    {
        lock (_sync)
        {
            _hoverX = x;
            _hoverY = y;
            _dragging = false;

            // 提示条区域被它整块接管，避免点穿到下面的按钮
            if (_syncModalOpen)
            {
                TryBeginFieldInput(x, y);
                return;
            }
            if (_prompt != PromptKind.None && _layout.PromptBar.Contains(x, y)) return;

            TryBeginFieldInput(x, y);
        }
    }

    public void OnMouseMove(float x, float y)
    {
        lock (_sync)
        {
            _hoverX = x;
            _hoverY = y;

            // 悬停元素变了才重绘（见 HoverTargetAt 的说明）：鼠标划过时反馈是即时的，
            // 但「同一个按钮内移动 1 像素」不会各触发一次整窗重绘。
            SyncHoverTarget();

            if (!_dragging || _focus == Focus.None) return;

            _caretSeekX = x;

            // ★ 拖选也必须重绘 ★ 选区随鼠标 x 变化，但改版前这条路径**完全不请求重绘** ——
            //   用户按住拖动时看不到任何选中高亮，观感就是「界面卡住了」。
            //   只在下标真的变了才重绘：鼠标在同一个字符宽度内移动不必重画。
            int beforeStart = _edit.SelectionStart;
            int beforeEnd = _edit.SelectionEnd;
            ApplyCaretSeek();
            if (_edit.SelectionStart != beforeStart || _edit.SelectionEnd != beforeEnd)
                InvalidateRequested?.Invoke();
        }
    }

    public void OnMouseUp(float x, float y)
    {
        lock (_sync)
        {
            _hoverX = x;
            _hoverY = y;
            SyncHoverTarget();

            bool wasDragging = _dragging;
            _dragging = false;

            if (wasDragging)
            {
                _caretSeekX = x;
                ApplyCaretSeek();
                ShowCaret();
                return;
            }

            if (_syncModalOpen)
            {
                if (TryBeginFieldInput(x, y)) return;
                HandleSyncModalClick(x, y);
                return;
            }

            if (_prompt != PromptKind.None)
            {
                HandlePromptClick(x, y);
                return;
            }

            if (TryBeginFieldInput(x, y)) return;
            HandleButtonClick(x, y);
        }
    }

    public void OnMouseLeave()
    {
        lock (_sync)
        {
            _hoverX = -1f;
            _hoverY = -1f;
            _dragging = false;

            // 光标离开窗口时也要把上一次的悬停高亮擦掉，否则那个按钮会一直亮着
            SyncHoverTarget();
        }
    }

    // ====================================================================
    // 悬停（决定「什么时候重绘」）
    // ====================================================================

    /// <summary>没有悬停在任何元素上。</summary>
    private const int HoverNone = 0;

    /// <summary>
    /// 当前鼠标悬停的**元素编号**。<see cref="_hoverTarget"/> 是上一次的值 ——
    /// 两者不同才重绘。用整数编号而不是矩形，是因为「同一个按钮内的移动」与
    /// 「从一个按钮移到另一个按钮」必须被区分开，而后者才是唯一需要重画的事件。
    /// </summary>
    private int _hoverTarget = HoverNone;

    /// <summary>把 <see cref="_hoverTarget"/> 同步到当前鼠标位置，变了就请求一次重绘。</summary>
    private void SyncHoverTarget()
    {
        int target = HoverTargetAt(_hoverX, _hoverY);
        if (target == _hoverTarget) return;

        _hoverTarget = target;
        InvalidateRequested?.Invoke();
    }

    /// <summary>
    /// 鼠标这一刻悬停在哪个元素上。编号只需**稳定且互不相同**（值本身没有含义）。
    ///
    /// 判断顺序与 <see cref="HandleButtonClickCore"/> 保持一致，这样「高亮的那个」
    /// 与「点下去生效的那个」永远是同一个 —— 两处顺序一旦分叉，就会出现
    /// 「亮着 A、点下去却触发 B」这种没人能一眼看穿的错位。
    /// 提示条打开时它整块接管鼠标（见 <see cref="OnMouseDown"/>），所以那时只判提示条内部。
    /// </summary>
    private int HoverTargetAt(float x, float y)
    {
        if (!_layout.Valid || x < 0f || y < 0f) return HoverNone;

        if (_syncModalOpen)
        {
            if (!_layout.SyncCard.Contains(x, y)) return HoverNone;
            if (_layout.SyncServer.Contains(x, y)) return 301;
            if (_layout.SyncUser.Contains(x, y)) return 302;
            if (_layout.SyncAppPwd.Contains(x, y)) return 303;
            if (_layout.SyncAppPwdToggle.Contains(x, y)) return 304;
            if (_layout.SyncPath.Contains(x, y)) return 305;
            if (_layout.SyncKey.Contains(x, y)) return 306;
            if (_layout.SyncKeyToggle.Contains(x, y)) return 307;
            if (_layout.SyncAutoUpload.Contains(x, y)) return 308;
            if (_layout.SyncAutoPull.Contains(x, y)) return 309;
            if (_layout.SyncTest.Contains(x, y)) return 310;
            if (_layout.SyncUpload.Contains(x, y)) return 311;
            if (_layout.SyncPull.Contains(x, y)) return 312;
            if (_layout.SyncSave.Contains(x, y)) return 313;
            if (_layout.SyncClose.Contains(x, y)) return 314;
            return 300;
        }

        if (_prompt != PromptKind.None)
        {
            if (!_layout.PromptBar.Contains(x, y)) return HoverNone;
            if (_layout.Passphrase.Contains(x, y)) return 101;
            if (_layout.PromptCancel.Contains(x, y)) return 102;
            if (_layout.PromptPrimary.Contains(x, y)) return 103;
            return 100;
        }

        // 列表行按「账户下标」区分：同一行内移动不算变化，换一行才重绘
        if (_layout.List.Contains(x, y))
        {
            int slot = (int)((y - _layout.List.Top - 4f) / RowHeight);
            int viewIndex = _listScroll + slot;
            if (slot >= 0 && viewIndex >= 0 && viewIndex < _view.Count) return 200 + _view[viewIndex];
        }

        if (_layout.Topmost.Contains(x, y)) return 1;
        if (_layout.Add.Contains(x, y)) return 2;
        if (_layout.Delete.Contains(x, y)) return 3;
        if (_layout.MoveUp.Contains(x, y)) return 4;
        if (_layout.MoveDown.Contains(x, y)) return 5;
        if (_layout.Search.Contains(x, y)) return 6;
        if (_layout.Alias.Contains(x, y)) return 7;
        if (_layout.Issuer.Contains(x, y)) return 8;
        if (_layout.Name.Contains(x, y)) return 9;
        if (_layout.Password.Contains(x, y)) return 31;
        if (_layout.PasswordToggle.Contains(x, y)) return 32;
        if (_layout.Secret.Contains(x, y)) return 10;
        if (_layout.SecretToggle.Contains(x, y)) return 11;
        if (_layout.KindTotp.Contains(x, y)) return 12;
        if (_layout.KindSteam.Contains(x, y)) return 13;
        if (_layout.Digits6.Contains(x, y)) return 14;
        if (_layout.Digits8.Contains(x, y)) return 15;
        if (_layout.Period30.Contains(x, y)) return 16;
        if (_layout.Period60.Contains(x, y)) return 17;
        if (_layout.AlgSha1.Contains(x, y)) return 18;
        if (_layout.AlgSha256.Contains(x, y)) return 19;
        if (_layout.AlgSha512.Contains(x, y)) return 20;
        if (_layout.Revert.Contains(x, y)) return 21;
        if (_layout.PasteLink.Contains(x, y)) return 22;
        if (_layout.Apply.Contains(x, y)) return 23;
        if (_layout.ScanScreen.Contains(x, y)) return 29;
        if (_layout.ScanImage.Contains(x, y)) return 30;
        if (_layout.CloudSync.Contains(x, y)) return 33;
        if (_layout.HoverShowCode.Contains(x, y)) return 34;
        if (_layout.Save.Contains(x, y)) return 24;
        if (_layout.Export.Contains(x, y)) return 25;
        if (_layout.Import.Contains(x, y)) return 26;
        if (_layout.OpenFolder.Contains(x, y)) return 27;
        if (_layout.Tutorial.Contains(x, y)) return 28;

        return HoverNone;
    }

    /// <summary>点进某个输入框：切换焦点、装载编辑模型、把光标落到点击处并进入拖选。</summary>
    private bool TryBeginFieldInput(float x, float y)
    {
        var field = FieldAt(x, y);
        if (field == Focus.None) return false;

        // 换框前先把上一个框的改动落回模型，否则「改完别名直接去改平台」会丢掉别名
        CommitActiveField();

        _focus = field;
        BeginEdit(FocusedText(field), field);

        _dragging = true;
        _caretSeekExtend = false;
        _caretSeekX = x;
        ApplyCaretSeek();
        ShowCaret();
        return true;
    }

    private Focus FieldAt(float x, float y)
    {
        if (_syncModalOpen)
        {
            if (_layout.SyncServer.Contains(x, y)) return Focus.SyncServer;
            if (_layout.SyncUser.Contains(x, y)) return Focus.SyncUser;
            if (_layout.SyncAppPwd.Contains(x, y)) return Focus.SyncAppPwd;
            if (_layout.SyncPath.Contains(x, y)) return Focus.SyncPath;
            if (_layout.SyncKey.Contains(x, y)) return Focus.SyncKey;
            return Focus.None;
        }
        if (_layout.Search.Contains(x, y)) return Focus.Search;
        if (_layout.Alias.Contains(x, y)) return Focus.Alias;
        if (_layout.Issuer.Contains(x, y)) return Focus.Issuer;
        if (_layout.Name.Contains(x, y)) return Focus.Name;
        if (_layout.Password.Contains(x, y)) return Focus.Password;
        if (_layout.Secret.Contains(x, y)) return Focus.Secret;
        if (_prompt is PromptKind.ExportPassphrase or PromptKind.ImportPassphrase
            && _layout.Passphrase.Contains(x, y)) return Focus.Passphrase;
        return Focus.None;
    }

    private string FocusedText(Focus field) => field switch
    {
        Focus.Search => _search,
        Focus.Alias => _draft.Alias,
        Focus.Issuer => _draft.Issuer,
        Focus.Name => _draft.Name,
        Focus.Password => _draft.Password,
        Focus.Secret => _draft.Secret,
        Focus.Passphrase => _passphrase,
        Focus.SyncServer => _syncDraft.ServerUrl,
        Focus.SyncUser => _syncDraft.Username,
        Focus.SyncAppPwd => _syncDraft.AppPassword,
        Focus.SyncPath => _syncDraft.RemotePath,
        Focus.SyncKey => _syncDraft.SyncPassphrase,
        _ => "",
    };

    private SKRect FieldRect(Focus field) => field switch
    {
        Focus.Search => _layout.Search,
        Focus.Alias => _layout.Alias,
        Focus.Issuer => _layout.Issuer,
        Focus.Name => _layout.Name,
        Focus.Password => _layout.Password,
        Focus.Secret => _layout.Secret,
        Focus.Passphrase => _layout.Passphrase,
        Focus.SyncServer => _layout.SyncServer,
        Focus.SyncUser => _layout.SyncUser,
        Focus.SyncAppPwd => _layout.SyncAppPwd,
        Focus.SyncPath => _layout.SyncPath,
        Focus.SyncKey => _layout.SyncKey,
        _ => default,
    };

    // ====================================================================
    // 按钮
    // ====================================================================

    /// <summary>
    /// 一次点击之后的**收尾**：无论点了什么（哪怕是「点空白处」），都请求重绘一次。
    ///
    /// ★ 为什么点击必须统一重绘 ★ 这里曾经靠「每个分支自己记得去重绘（且大多数是借
    /// <c>SetStatus</c> 顺带重绘）」来维持画面正确，于是凡是**不产生状态行**的动作就全都漏了：
    /// 点列表选一条记录（<c>Select</c>）、切「显示 / 隐藏密钥」（<c>SecretToggle</c>）——
    /// 点了界面纹丝不动，用户看到的就是「点了没反应 / 卡住」。
    /// 与其逐条补，不如在这里统一兜一次：**点击是最需要即时反馈的动作**，
    /// 一次点击换一次重绘永远是对的，而且窗口层会把同一批请求合并掉（见 <c>PanelWindow.RequestRedraw</c>）。
    /// </summary>
    private void HandleButtonClick(float x, float y)
    {
        try { HandleButtonClickCore(x, y); }
        finally { InvalidateRequested?.Invoke(); }
    }

    private void HandlePromptClick(float x, float y)
    {
        try { HandlePromptClickCore(x, y); }
        finally { InvalidateRequested?.Invoke(); }
    }

    private void HandleButtonClickCore(float x, float y)
    {
        // 点输入框以外的地方 → 提交并取消焦点（标准编辑框行为）
        if (_focus != Focus.None)
        {
            CommitActiveField();
            _focus = Focus.None;
        }

        if (_layout.Topmost.Contains(x, y)) { TopmostToggleRequested?.Invoke(); return; }
        if (_layout.Add.Contains(x, y)) { AddNewDraft(); return; }

        if (_layout.Delete.Contains(x, y) && _selected >= 0)
        {
            _pendingDeleteIndex = _selected;
            ShowPrompt(PromptKind.ConfirmDelete);
            return;
        }

        if (_selected >= 0)
        {
            if (_layout.MoveUp.Contains(x, y)) { MoveSelected(-1); return; }
            if (_layout.MoveDown.Contains(x, y)) { MoveSelected(1); return; }
        }

        if (_layout.PasswordToggle.Contains(x, y)) { _passwordVisible = !_passwordVisible; return; }
        if (_layout.SecretToggle.Contains(x, y)) { _secretVisible = !_secretVisible; return; }

        if (_layout.KindTotp.Contains(x, y)) { SetKind(OtpKind.Totp); return; }
        if (_layout.KindSteam.Contains(x, y)) { SetKind(OtpKind.Steam); return; }
        if (_layout.Digits6.Contains(x, y)) { SetDigits(6); return; }
        if (_layout.Digits8.Contains(x, y)) { SetDigits(8); return; }
        if (_layout.Period30.Contains(x, y)) { SetPeriod(30); return; }
        if (_layout.Period60.Contains(x, y)) { SetPeriod(60); return; }
        if (_layout.AlgSha1.Contains(x, y)) { SetAlgorithm(OtpAlgorithm.Sha1); return; }
        if (_layout.AlgSha256.Contains(x, y)) { SetAlgorithm(OtpAlgorithm.Sha256); return; }
        if (_layout.AlgSha512.Contains(x, y)) { SetAlgorithm(OtpAlgorithm.Sha512); return; }

        // 操作行按**视觉从左到右**的顺序判断。三个矩形互不重叠，所以顺序其实无关紧要 ——
        // 但保持与画面一致，将来若有人再让它们重叠，一眼就能看出「谁盖住谁」。（历史教训见 EnsureLayout）
        if (_layout.Revert.Contains(x, y)) { RevertDraft(); return; }
        if (_layout.PasteLink.Contains(x, y)) { ParseFromClipboard(); return; }
        if (_layout.ScanScreen.Contains(x, y)) { ScanFromScreen(); return; }
        if (_layout.ScanImage.Contains(x, y)) { ScanFromImage(); return; }
        if (_layout.CloudSync.Contains(x, y)) { OpenSyncModal(); return; }
        if (_layout.HoverShowCode.Contains(x, y)) { ToggleHoverShow(); return; }
        if (_layout.Apply.Contains(x, y)) { ApplyDraft(); return; }

        if (_layout.Save.Contains(x, y)) { Save("已保存到密钥库"); return; }
        if (_layout.Export.Contains(x, y)) { StartExport(); return; }
        if (_layout.Import.Contains(x, y)) { StartImport(); return; }
        if (_layout.OpenFolder.Contains(x, y)) { OpenDataFolder(); return; }
        if (_layout.Tutorial.Contains(x, y)) { OpenTutorial(); return; }

        if (_layout.List.Contains(x, y))
        {
            int slot = (int)((y - _layout.List.Top - 4f) / RowHeight);
            int viewIndex = _listScroll + slot;
            if (slot < 0 || viewIndex < 0 || viewIndex >= _view.Count) return;

            var row = RowRect(slot);
            var account = _accounts[_view[viewIndex]];

            // 行尾「上岛」开关优先于选行：两种命中区域挨着，顺序写反的话开关永远点不着
            if (IslandToggleRect(row).Contains(x, y)) { ToggleIsland(account); return; }

            Select(_view[viewIndex]);
        }
    }

    // ====================================================================
    // 上岛 / 悬浮显示（用户 2026-10-05）
    // ====================================================================

    /// <summary>第 <paramref name="slot"/> 个可见行的矩形 —— 绘制与命中共用这一份，不许两处各算。</summary>
    private SKRect RowRect(int slot)
    {
        float top = _layout.List.Top + 4f + slot * RowHeight;
        return new SKRect(_layout.List.Left + 4f, top, _layout.List.Right - 4f, top + RowHeight - 2f);
    }

    /// <summary>行尾「上岛」指示灯的命中矩形（含一点点外扩，行高 36 里 14 像素的圆点太小、不好点准）。</summary>
    private static SKRect IslandToggleRect(SKRect row)
        => new(row.Right - 26f, row.MidY - 11f, row.Right - 4f, row.MidY + 11f);

    /// <summary>这条记录是否在岛上的轮播队列里（按 prefs 里逗号分隔的 Id 集合判断）。</summary>
    private bool IsOnIsland(TwoFactorAccount account)
    {
        if (string.IsNullOrWhiteSpace(_prefs.IslandAccountIds)) return false;
        return _prefs.IslandAccountIds
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Contains(account.Id, StringComparer.Ordinal);
    }

    /// <summary>
    /// 切换一条记录的「上岛」。★ 走面板统一的「记下 → 保存」模型（改内存副本 + 置脏）★
    /// 不能直接 <c>_owner.UpdatePrefs</c> 写库：保存按钮会把整个偏好副本写回密钥库，
    /// 绕开它写进去的值会被下一次保存覆盖 —— 「刚点亮的开关悄悄灭回去」就是这种覆盖的样子。
    /// </summary>
    private void ToggleIsland(TwoFactorAccount account)
    {
        var ids = string.IsNullOrWhiteSpace(_prefs.IslandAccountIds)
            ? new List<string>()
            : _prefs.IslandAccountIds
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .ToList();

        string action;
        int at = ids.FindIndex(i => string.Equals(i, account.Id, StringComparison.Ordinal));
        if (at < 0)
        {
            ids.Add(account.Id);
            action = "已上岛";
        }
        else
        {
            ids.RemoveAt(at);
            action = "已下岛";
        }

        _prefs.IslandAccountIds = string.Join(",", ids);
        _dirty = true;
        SetStatus($"{account.Title} {action} —— 记得点右下角「保存」生效");
    }

    /// <summary>切换「悬浮时才显示验证码」。与上岛开关同一模型：改副本 + 置脏，等保存落库。</summary>
    private void ToggleHoverShow()
    {
        _prefs.HoverToShowCode = !_prefs.HoverToShowCode;
        _dirty = true;
        SetStatus(_prefs.HoverToShowCode
            ? "岛上验证码只在鼠标悬浮时明文 —— 记得点右下角「保存」生效"
            : "岛上验证码恢复常显 —— 记得点右下角「保存」生效");
    }

    private void HandlePromptClickCore(float x, float y)
    {
        if (_layout.Passphrase.Contains(x, y)
            && _prompt is PromptKind.ExportPassphrase or PromptKind.ImportPassphrase)
        {
            CommitActiveField();
            _focus = Focus.Passphrase;
            BeginEdit(_passphrase, Focus.Passphrase);
            ShowCaret();
            return;
        }

        if (_layout.PromptCancel.Contains(x, y)) { CancelPrompt(); return; }

        bool primary = _layout.PromptPrimary.Contains(x, y);
        bool danger = _layout.PromptDanger.Contains(x, y) && _prompt == PromptKind.ConfirmDiscard;

        if (primary || danger)
        {
            CommitActiveField();

            switch (_prompt)
            {
                case PromptKind.ConfirmDelete:
                    PerformDelete();
                    return;

                case PromptKind.ConfirmDiscard:
                    if (primary)
                    {
                        // 「保存并关闭」：保存失败就**不关**，否则用户的修改静默丢失
                        if (!Save("已保存到密钥库")) return;
                    }
                    else
                    {
                        _dirty = false;
                    }
                    HidePrompt();
                    DiscardRequested?.Invoke();
                    return;

                // ★ 口令类提示条：**校验不通过时不关它** ★
                //   关掉意味着用户刚敲的口令被清空、还得重新点一次按钮、重新选一次文件。
                //   而这个输入框本来就是为「改一改再试」准备的 —— 让它保持打开才是符合直觉的。
                case PromptKind.ExportPassphrase:
                {
                    if (_passphrase.Length < VaultCrypto.MinPassphraseLength)
                    {
                        SetStatus($"备份口令至少 {VaultCrypto.MinPassphraseLength} 位"
                                  + "（备份文件会离开本机，口令太短撑不住离线破解）");
                        return;
                    }

                    // ⚠️ 必须先把它取出来：HidePrompt 会清空 _passphrase。
                    //    先 HidePrompt 再读 _passphrase 拿到的是空串 —— 导出会以「口令太短」失败，
                    //    而用户明明刚敲了一个合格的口令。这种错极难从现象反推。
                    string passphrase = _passphrase;
                    HidePrompt();
                    DoExport(passphrase);
                    return;
                }

                case PromptKind.ImportPassphrase:
                {
                    string passphrase = _passphrase;          // 同上：先取出，再 HidePrompt
                    string sourcePath = _pendingImportPath;

                    if (!_owner.Store.ImportBackup(sourcePath, passphrase,
                            out string importError, out int importAdded, out int importSkipped))
                    {
                        // 口令错 / 文件不对：提示条保持打开，用户可以直接改口令再回车，
                        // 不必重新点「导入」并重新挑一次文件。
                        SetStatus(importError);
                        return;
                    }

                    HidePrompt();
                    Reload();
                    SetStatus($"导入成功：新增 {importAdded} 条，跳过重复 {importSkipped} 条");
                    LayoutRefreshRequested?.Invoke();
                    return;
                }
            }
        }
    }

    // ====================================================================
    // 键盘
    // ====================================================================

    public void OnChar(char ch)
    {
        lock (_sync)
        {
            // Ctrl+A/C/X/V/S 与 Backspace 都小于空格，必须放在可打印字符判断**之前**
            switch (ch)
            {
                case '\u0001': if (_focus != Focus.None) { _edit.SelectAll(); ShowCaret(); } return;   // Ctrl+A
                case '\u0003': CopyFromField(); return;   // Ctrl+C
                case '\u0018': CutFromField(); return;    // Ctrl+X
                case '\u0016': PasteIntoField(); return;  // Ctrl+V
                case '\u0013': CommitActiveField(); Save("已保存到密钥库"); return;   // Ctrl+S
                case '\b': if (_focus != Focus.None && _edit.Backspace()) AfterEdit(); return;
                case '\t': MoveFocusByTab(); return;
                case '\r' or '\n': OnEnter(); return;
            }

            if (ch < ' ' || _focus == Focus.None) return;

            if (_edit.Insert(ch))
            {
                // 在密钥框里手工敲字：记下「这条密钥是人打的」，并在**第一次**敲的时候
                // 把「手抄密钥错一位仍然是合法 Base32、码会永远对不上」这件事说清楚 ——
                // 这是用户报「验证码输入进 GitHub 不成功」时最可能的真相之一（见 _secretTyped）。
                if (_focus == Focus.Secret && !_secretTyped)
                {
                    _secretTyped = true;
                    SetStatus("手抄密钥极易错位：错一个字符仍然是合法 Base32，验证码会一直对不上 ——"
                              + "能从平台复制（密钥或 otpauth 链接）就不要手打");
                }

                AfterEdit();
                if (_focus == Focus.Search) RebuildView();
            }
        }
    }

    /// <summary>来自自建窗口的真实按键（方向键 / Home / End / Delete）—— 宿主窗口给不了这些。</summary>
    public void OnSpecialKey(int virtualKey, bool shift, bool ctrl)
    {
        lock (_sync)
        {
            if (virtualKey == 0x1B && _syncModalOpen)
            {
                CommitActiveField();
                _syncModalOpen = false;
                _focus = Focus.None;
                InvalidateRequested?.Invoke();
                return;
            }
            if (_focus == Focus.None) return;

            bool acted;
            switch (virtualKey)
            {
                case 0x25: if (ctrl) _edit.MoveWordLeft(shift); else _edit.MoveLeft(shift); acted = true; break;   // Left
                case 0x27: if (ctrl) _edit.MoveWordRight(shift); else _edit.MoveRight(shift); acted = true; break; // Right
                case 0x24: _edit.MoveHome(shift); acted = true; break;                                             // Home
                case 0x23: _edit.MoveEnd(shift); acted = true; break;                                              // End
                case 0x2E: acted = _edit.DeleteForward(); break;                                                    // Delete
                default: acted = false; break;
            }

            if (!acted) return;
            CommitActiveField();
            ShowCaret();
        }
    }

    public void OnWheel(float x, float y, float delta)
    {
        lock (_sync)
        {
            if (!_layout.List.Contains(x, y)) return;

            _listWheel += -delta;
            int steps = (int)_listWheel;
            if (steps == 0) return;

            _listWheel -= steps;
            _listScroll = Math.Clamp(_listScroll + steps, 0, Math.Max(0, _view.Count - _layout.VisibleRows));
        }
    }

    /// <summary>
    /// 心跳（约 8Hz）：只做两件事 —— 光标闪烁、瞬时状态到期。返回 true = 需要重绘。
    /// 检测与按键走的是真实消息，不需要轮询，所以这里的开销恒定为一两次比较。
    /// </summary>
    public bool Tick()
    {
        lock (_sync)
        {
            long now = Environment.TickCount64;
            bool repaint = false;

            bool on = _focus != Focus.None && (now < _caretHoldUntil || (now / CaretBlinkMs) % 2 == 0);
            if (on != _caretOn) { _caretOn = on; repaint = true; }

            if (_statusUntil != 0 && now > _statusUntil) { _statusUntil = 0; _status = ""; repaint = true; }

            return repaint;
        }
    }

    // ====================================================================
    // 编辑模型
    // ====================================================================

    private void BeginEdit(string? text, Focus field)
    {
        _edit.MaxLength = field switch
        {
            Focus.Alias => 48,
            Focus.Issuer => 48,
            Focus.Name => 96,
            Focus.Password => 128,
            Focus.Secret => 512,
            Focus.Search => 64,
            Focus.Passphrase => 128,
            Focus.SyncServer => 256,
            Focus.SyncUser => 128,
            Focus.SyncAppPwd => 128,
            Focus.SyncPath => 256,
            Focus.SyncKey => 128,
            _ => 0,
        };
        _edit.CharFilter = null;
        _edit.SetText(text);
        _editScroll = 0f;
    }

    /// <summary>把编辑模型里的文本写回它绑定的字段。焦点不在任何框时是空操作。</summary>
    private void CommitActiveField()
    {
        switch (_focus)
        {
            case Focus.Search:
                if (_search != _edit.Text) { _search = _edit.Text; RebuildView(); }
                break;
            case Focus.Alias:
                if (_draft.Alias != _edit.Text) { _draft.Alias = _edit.Text; _dirty = true; }
                break;
            case Focus.Issuer:
                if (_draft.Issuer != _edit.Text) { _draft.Issuer = _edit.Text; _dirty = true; }
                break;
            case Focus.Name:
                if (_draft.Name != _edit.Text) { _draft.Name = _edit.Text; _dirty = true; }
                break;
            case Focus.Password:
                if (_draft.Password != _edit.Text) { _draft.Password = _edit.Text; _dirty = true; }
                break;
            case Focus.Secret:
                if (_draft.Secret != _edit.Text) { _draft.Secret = _edit.Text; _dirty = true; }
                break;
            case Focus.Passphrase:
                _passphrase = _edit.Text;
                break;
            case Focus.SyncServer:
                _syncDraft.ServerUrl = _edit.Text;
                break;
            case Focus.SyncUser:
                _syncDraft.Username = _edit.Text;
                break;
            case Focus.SyncAppPwd:
                _syncDraft.AppPassword = _edit.Text;
                break;
            case Focus.SyncPath:
                _syncDraft.RemotePath = _edit.Text;
                break;
            case Focus.SyncKey:
                _syncDraft.SyncPassphrase = _edit.Text;
                break;
        }
    }

    private void AfterEdit()
    {
        CommitActiveField();
        ShowCaret();
    }

    private void ShowCaret()
    {
        _caretOn = true;
        _caretHoldUntil = Environment.TickCount64 + CaretBlinkMs;
        InvalidateRequested?.Invoke();
    }

    /// <summary>把鼠标 x 反推成光标下标（拖选 / 单击定位都走这里，保证两者口径一致）。</summary>
    private void ApplyCaretSeek()
    {
        using var paint = PluginFonts.TextPaint(12f);
        PluginFonts.Fit(paint, _edit.Text);

        float origin = FieldRect(_focus).Left + 8f - _editScroll;
        int index = TextGeometry.IndexAt(t => Measure(paint, t), _edit.Text, _caretSeekX - origin);

        _edit.SetCaretByIndex(index, _caretSeekExtend);
        CommitActiveField();
    }

    // ---- 剪贴板 ----

    /// <summary>
    /// Ctrl+C：有选区复制选区，没有选区复制整格。
    /// 无选区复制全部是有意的 —— 密钥框里常要从头核对，拖选一长串很麻烦。
    /// </summary>
    private void CopyFromField()
    {
        if (_focus == Focus.None) return;

        bool whole = !_edit.HasSelection;
        string text = whole ? _edit.Text : _edit.Copy();
        if (text.Length == 0) { SetStatus("没有可复制的内容"); return; }

        SetStatus(_owner.CopyToClipboard(text)
            ? (whole ? $"已复制整格内容（{text.Length} 字符）" : $"已复制选中内容（{text.Length} 字符）")
            : "复制失败：剪贴板被其它程序占用");
    }

    /// <summary>
    /// Ctrl+X：把选中内容（没选区时整格）剪进剪贴板并删除。
    ///
    /// ★ 顺序不可颠倒 ★ 必须「先写进剪贴板、成功了再删」。
    /// <see cref="TextEdit.Cut"/> 的语义是「取出并删除」，一旦剪贴板正被别的进程占着，
    /// 内容就已经从框里消失了 —— 用户的密钥凭空不见，而界面上只跳一句「剪切失败」。
    /// 所以这里刻意不用 <c>Cut()</c>，而是 <c>Copy()</c> + <c>DeleteSelection()</c> 两步走。
    /// </summary>
    private void CutFromField()
    {
        if (_focus == Focus.None) return;

        // 没有选区时剪「整格」——与 Ctrl+C 的口径一致（密钥框里要整段替换是常态）
        bool whole = !_edit.HasSelection;
        string text = whole ? _edit.Text : _edit.Copy();
        if (text.Length == 0) { SetStatus("没有可剪切的内容"); return; }

        if (!_owner.CopyToClipboard(text))
        {
            SetStatus("剪切失败：剪贴板被占用，内容未改动");
            return;
        }

        if (whole) _edit.SelectAll();
        _edit.DeleteSelection();

        AfterEdit();
        SetStatus($"已剪切（{text.Length} 字符）");
    }

    private void PasteIntoField()
    {
        if (_focus == Focus.None) return;

        string clip = _owner.ReadClipboard();
        if (string.IsNullOrEmpty(clip)) { SetStatus("剪贴板为空"); return; }

        // ★ 在密钥框里粘贴 otpauth:// 链接 = 用户意图是「导入这一条」★
        //   这是最高频的用法（从平台网页复制那串链接），所以在这里直接整条解析，
        //   而不是把一长串 URL 塞进密钥框再让用户自己拆。
        if (_focus == Focus.Secret && OtpAuthUri.LooksLikeOtpAuth(clip))
        {
            ApplyOtpAuth(clip);
            return;
        }

        if (_focus is Focus.Secret or Focus.Name or Focus.Password && clip.Contains("----", StringComparison.Ordinal))
        {
            if (TryImportDelimitedLines(clip)) return;
        }

        if (_edit.Paste(clip))
        {
            // 粘贴进来的密钥是平台给的原文，不存在「手抄错位」这回事（见 _secretTyped）
            if (_focus == Focus.Secret) _secretTyped = false;

            AfterEdit();
            if (_focus == Focus.Search) RebuildView();
            SetStatus($"已粘贴 {clip.Length} 字符");
        }
        else
        {
            SetStatus("粘贴失败（内容为空或超出长度上限）");
        }
    }

    // ---- 焦点切换 ----

    private void MoveFocusByTab()
    {
        CommitActiveField();

        if (_syncModalOpen)
        {
            Focus syncNext = _focus switch
            {
                Focus.SyncServer => Focus.SyncUser,
                Focus.SyncUser => Focus.SyncAppPwd,
                Focus.SyncAppPwd => Focus.SyncPath,
                Focus.SyncPath => Focus.SyncKey,
                _ => Focus.SyncServer,
            };
            _focus = syncNext;
            BeginEdit(FocusedText(syncNext), syncNext);
            ShowCaret();
            return;
        }

        Focus next = _focus switch
        {
            Focus.Alias => Focus.Issuer,
            Focus.Issuer => Focus.Name,
            Focus.Name => Focus.Password,
            Focus.Password => Focus.Secret,
            _ => Focus.Alias,
        };

        _focus = next;
        BeginEdit(FocusedText(next), next);
        ShowCaret();
    }

    private void OnEnter()
    {
        if (_syncModalOpen)
        {
            CommitActiveField();
            SaveSyncConfig();
            return;
        }

        if (_focus == Focus.Search) { CommitActiveField(); RebuildView(); return; }

        if (_focus == Focus.Passphrase
            && _prompt is PromptKind.ExportPassphrase or PromptKind.ImportPassphrase)
        {
            HandlePromptClick(_layout.PromptPrimary.MidX, _layout.PromptPrimary.MidY);
            return;
        }

        ApplyDraft();
    }

    // ====================================================================
    // 数据操作
    // ====================================================================

    private void Select(int index, bool commitCurrent = true)
    {
        if (commitCurrent) CommitActiveField();

        if (index < 0 || index >= _accounts.Count)
        {
            _selected = -1;
            _isNewDraft = true;
            _draft = new TwoFactorAccount();
            _secretTyped = false;   // 同上：草稿换了就重置
            _focus = Focus.None;
            return;
        }

        _selected = index;
        _isNewDraft = false;
        _draft = _accounts[index].Clone();
        _secretTyped = false;   // 已有记录的密钥是当初存进来的，与「手打」无关
        _focus = Focus.None;
        _passwordVisible = false;
        _secretVisible = false;
    }

    private void AddNewDraft()
    {
        CommitActiveField();
        _selected = -1;
        _isNewDraft = true;
        _draft = new TwoFactorAccount { CreatedUtc = Totp.NowUnixSeconds() };
        _secretTyped = false;   // 新草稿的密钥还没输入过
        _passwordVisible = false;
        _secretVisible = true;
        _focus = Focus.Alias;
        BeginEdit("", Focus.Alias);
        ShowCaret();
        SetStatus("新账户：密钥可从平台页面复制，或直接粘贴 otpauth:// 链接");
    }

    /// <summary>把草稿写回列表（新增或覆盖选中项）。校验不通过时**不写**，并给出具体原因。</summary>
    private void ApplyDraft()
    {
        CommitActiveField();

        string error = _draft.Validate();
        if (error.Length > 0)
        {
            SetStatus("无法应用：" + error);
            return;
        }

        var copy = _draft.Clone();
        copy.Normalize();

        if (_isNewDraft || _selected < 0 || _selected >= _accounts.Count)
        {
            _accounts.Add(copy);
            _selected = _accounts.Count - 1;
            _isNewDraft = false;
        }
        else
        {
            _accounts[_selected] = copy;
        }

        _draft = copy.Clone();
        _prefs.SelectedAccountId = copy.Id;
        _dirty = true;
        _focus = Focus.None;
        RebuildView();
        SetStatus("已加入列表 —— 记得点右下角「保存」写入密钥库");
    }

    private void RevertDraft()
    {
        if (_selected >= 0 && _selected < _accounts.Count)
        {
            Select(_selected);
            SetStatus("已恢复为该记录上次应用的内容");
        }
        else
        {
            AddNewDraft();
        }
    }

    private void PerformDelete()
    {
        int index = _pendingDeleteIndex;
        HidePrompt();

        if (index < 0 || index >= _accounts.Count) return;

        string title = _accounts[index].Title;
        _accounts.RemoveAt(index);
        _dirty = true;

        if (_accounts.Count == 0)
        {
            _selected = -1;
            _isNewDraft = true;
            _draft = new TwoFactorAccount();
            _secretTyped = false;
            _focus = Focus.None;
        }
        else
        {
            Select(Math.Min(index, _accounts.Count - 1), commitCurrent: false);
        }

        RebuildView();
        SetStatus($"已删除「{title}」，记得点「保存」");
    }

    private void MoveSelected(int delta)
    {
        if (_selected < 0) return;

        int target = _selected + delta;
        if (target < 0 || target >= _accounts.Count) return;

        (_accounts[_selected], _accounts[target]) = (_accounts[target], _accounts[_selected]);
        _selected = target;
        _dirty = true;
        RebuildView();
        SetStatus("列表顺序已调整（只是这里的排序，不影响验证码计算）");
    }

    private void SetKind(OtpKind kind)
    {
        if (_draft.Kind == kind) return;

        _draft.Kind = kind;
        if (kind == OtpKind.Steam)
        {
            // Steam 有硬性规格，这里立刻体现，而不是等用户点了「应用」才发现位数被改了
            _draft.Digits = Totp.SteamDigits;
            _draft.Period = Totp.SteamPeriod;
            _draft.Algorithm = OtpAlgorithm.Sha1;
            _dirty = true;
            SetStatus("已切换为 Steam Guard（固定 5 位 / 30 秒 / SHA1）");
            return;
        }

        _draft.Digits = 6;
        _draft.Period = 30;
        _dirty = true;
        SetStatus("已切换为标准 TOTP");
    }

    private void SetDigits(int digits)
    {
        if (_draft.Kind == OtpKind.Steam || _draft.Digits == digits) return;
        _draft.Digits = Totp.NormalizeDigits(digits);
        _dirty = true;
    }

    private void SetPeriod(int period)
    {
        if (_draft.Kind == OtpKind.Steam || _draft.Period == period) return;
        _draft.Period = Totp.Period(OtpKind.Totp, period);
        _dirty = true;
    }

    private void SetAlgorithm(OtpAlgorithm algorithm)
    {
        if (_draft.Kind == OtpKind.Steam || _draft.Algorithm == algorithm) return;
        _draft.Algorithm = algorithm;
        _dirty = true;
    }

    /// <summary>从剪贴板解析 otpauth:// 链接或「邮箱----密码----2FA密钥」（支持单行与多行批量导入）。</summary>
    private void ParseFromClipboard()
    {
        string clip = _owner.ReadClipboard();
        if (string.IsNullOrWhiteSpace(clip)) { SetStatus("剪贴板为空"); return; }

        if (OtpAuthUri.LooksLikeOtpAuth(clip))
        {
            ApplyOtpAuth(clip);
            return;
        }

        if (clip.Contains("----", StringComparison.Ordinal) && TryImportDelimitedLines(clip))
            return;

        SetStatus("未识别格式：支持 otpauth:// 链接，或单/多行「邮箱----密码----2FA密钥」");
    }

    /// <summary>
    /// 解析「邮箱----密码----2FA密钥」格式（每行一条；行首若有「我-」等前缀会自动提取纯邮箱）。
    /// 单行填进右侧草稿方便改别名；多行直接批量并入列表。
    /// </summary>
    private bool TryImportDelimitedLines(string raw)
    {
        var parsed = new List<(string Email, string Password, string Secret, string Issuer)>();
        foreach (string lineRaw in raw.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries))
        {
            string line = lineRaw.Trim();
            if (!line.Contains("----", StringComparison.Ordinal)) continue;

            string[] parts = line.Split("----");
            if (parts.Length < 3) continue;

            string left = parts[0].Trim();
            string pwd = parts[1].Trim();
            string secret = Totp.NormalizeSecret(parts[2].Trim());
            if (!Totp.TryDecodeBase32(secret, out _, out _)) continue;

            string email = ExtractEmailOrRaw(left);
            string issuer = email.EndsWith("@gmail.com", StringComparison.OrdinalIgnoreCase) ? "Google" : "";
            parsed.Add((email, pwd, secret, issuer));
        }

        if (parsed.Count == 0) return false;

        if (parsed.Count == 1)
        {
            var item = parsed[0];
            _draft.Name = item.Email;
            _draft.Password = item.Password;
            _draft.Secret = item.Secret;
            if (string.IsNullOrWhiteSpace(_draft.Issuer) && !string.IsNullOrEmpty(item.Issuer))
                _draft.Issuer = item.Issuer;
            _focus = Focus.None;
            _secretTyped = false;
            _dirty = true;
            SetStatus($"已解析：{item.Email}（含密码与 2FA）—— 确认别名后点「添加到列表 / 应用修改」");
            return true;
        }

        int added = 0, updated = 0;
        foreach (var item in parsed)
        {
            int idx = _accounts.FindIndex(a =>
                !string.IsNullOrEmpty(a.Name) && string.Equals(a.Name.Trim(), item.Email, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _accounts[idx].Password = item.Password;
                _accounts[idx].Secret = item.Secret;
                if (string.IsNullOrWhiteSpace(_accounts[idx].Issuer) && !string.IsNullOrEmpty(item.Issuer))
                    _accounts[idx].Issuer = item.Issuer;
                _accounts[idx].Normalize();
                updated++;
            }
            else
            {
                var acc = new TwoFactorAccount
                {
                    Alias = item.Email.Contains('@') ? item.Email.Split('@')[0] : item.Email,
                    Issuer = item.Issuer,
                    Name = item.Email,
                    Password = item.Password,
                    Secret = item.Secret,
                    CreatedUtc = Totp.NowUnixSeconds(),
                };
                acc.Normalize();
                _accounts.Add(acc);
                added++;
            }
        }

        _dirty = true;
        _focus = Focus.None;
        RebuildView();
        if (_accounts.Count > 0) Select(_accounts.Count - 1, commitCurrent: false);
        SetStatus($"批量解析完成：新增 {added} 条、更新 {updated} 条 —— 记得点右下角「保存」");
        return true;
    }

    private static string ExtractEmailOrRaw(string text)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text, @"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}");
        return m.Success ? m.Value : text.Trim();
    }

    private void ApplyOtpAuth(string link)
    {
        var parsed = OtpAuthUri.Parse(link);
        if (!parsed.Ok) { SetStatus("解析失败：" + parsed.Error); return; }

        _draft.Kind = parsed.Kind;
        _draft.Issuer = parsed.Issuer;
        _draft.Name = parsed.Account;
        _draft.Secret = parsed.Secret;
        _draft.Algorithm = parsed.Algorithm;
        _draft.Digits = parsed.Digits;
        _draft.Period = parsed.Period;

        // 别名留空时用平台名兜底，让用户少打一次字（仍可随时改）
        if (string.IsNullOrWhiteSpace(_draft.Alias)) _draft.Alias = parsed.Issuer;

        // 焦点必须先摘掉：解析改了好几个字段，若还停在某个框上，
        // 那个框的编辑模型就是旧的，下一次输入会把旧值写回去。
        _focus = Focus.None;
        _secretVisible = true;
        _secretTyped = false;   // 密钥来自链接解析 —— 不是手打的
        _dirty = true;
        SetStatus(parsed.Describe() + "　—— 确认无误后点「添加 / 应用」");
    }

    // ====================================================================
    // 扫码添加（用户 2026-09-29 要求）
    // ====================================================================

    /// <summary>点「截屏扫码」：由宿主把配置窗口藏起来 → 抓整屏 → 识别 → 放回窗口。</summary>
    private void ScanFromScreen()
    {
        CommitActiveField();

        QrScanOutcome outcome;
        try { outcome = _owner.ScanQrFromScreen(); }
        catch (Exception ex) { outcome = QrScanOutcome.Fail($"截屏识别失败：{ex.Message}"); }

        ApplyScanOutcome(outcome);
    }

    /// <summary>点「导入二维码图片」：先让用户挑图片（面板不引用 WinForms），再交给宿主解码。</summary>
    private void ScanFromImage()
    {
        CommitActiveField();

        string? path = FileDialogRequested?.Invoke(false, "", "qr");
        if (string.IsNullOrEmpty(path)) { SetStatus("已取消导入二维码图片"); return; }

        QrScanOutcome outcome;
        try { outcome = _owner.ScanQrFromImage(path); }
        catch (Exception ex) { outcome = QrScanOutcome.Fail($"识别图片里的二维码失败：{ex.Message}"); }

        ApplyScanOutcome(outcome);
    }

    /// <summary>
    /// 把识别结果落到编辑区。两条入口（截屏 / 图片）共用这一段。
    ///
    /// ── 为什么分三种情况 ────────────────────────────────────────────────────
    /// <list type="number">
    ///   <item><b>otpauth 链接</b>：平台名 / 账号 / 算法 / 位数 / 周期全都带在里面，
    ///         走既有的 <see cref="ApplyOtpAuth"/>（与「从剪贴板解析链接」完全同一条路，
    ///         所以两条入口的行为不可能不一致）；</item>
    ///   <item><b>裸 Base32 密钥</b>：有些平台把密钥本身印成二维码（不带链接）。
    ///         这种情况只填「密钥」框，并**明确告诉用户还差什么**（平台名要自己填）——
    ///         不然用户会以为"扫完就该好了"，然后存下一条没有平台名的记录；</item>
    ///   <item><b>其它内容</b>：如实说明这二维码里装的不是 2FA 的东西
    ///         （很可能是扫码时抓到了屏幕上别的二维码）。</item>
    /// </list>
    ///
    /// ⚠️ **状态行里绝不出现密钥本身** —— 见 <see cref="QrScan.Summarize"/> 的说明。
    /// </summary>
    private void ApplyScanOutcome(QrScanOutcome outcome)
    {
        if (!outcome.Ok) { SetStatus(outcome.Message); return; }

        string text = (outcome.Text ?? "").Trim();

        if (OtpAuthUri.LooksLikeOtpAuth(text))
        {
            ApplyOtpAuth(text);
            SetStatus(outcome.Message + "　—— 确认无误后点「添加 / 应用」");
            return;
        }

        string secret = Totp.NormalizeSecret(text);
        if (Totp.TryDecodeBase32(secret, out _, out _))
        {
            _draft.Secret = secret;
            _focus = Focus.None;
            _secretVisible = true;
            _secretTyped = false;   // 来自二维码，不是手打的
            _dirty = true;
            SetStatus(outcome.Message + "　—— 这是纯密钥二维码，已填入「密钥」框，请补上平台名后点「添加 / 应用」");
            return;
        }

        SetStatus($"{outcome.Message}，但它不是 otpauth 链接、也不是 Base32 密钥，无法用来添加账户");
    }

    // ====================================================================
    // 保存 / 导出 / 导入
    // ====================================================================

    /// <summary>保存到磁盘。成功 / 失败都通过状态行反馈（失败原因来自真实的那次写入尝试）。</summary>
    public bool Save(string successMessage)
    {
        CommitActiveField();

        // 保存前把「选中项」一并记进去：用户下次打开详情页默认高亮的就是他刚才在编辑的那条
        if (_selected >= 0 && _selected < _accounts.Count) _prefs.SelectedAccountId = _accounts[_selected].Id;

        if (!_owner.Store.Commit(_accounts, _prefs, out string error))
        {
            SetStatus(error);
            return false;
        }

        _dirty = false;
        SetStatus(successMessage);
        LayoutRefreshRequested?.Invoke();
        _owner.TriggerAutoWebDavUpload();
        return true;
    }

    private void StartExport()
    {
        CommitActiveField();

        if (_accounts.Count == 0) { SetStatus("还没有任何账户，无需导出"); return; }

        _passphrase = "";
        ShowPrompt(PromptKind.ExportPassphrase);
        SetStatus("设置一个至少 8 位的备份口令（它不会保存在本机，请自己记住）");
    }

    private void DoExport(string passphrase)
    {
        string suggested = $"nps2fa-backup-{DateTime.Now:yyyyMMdd-HHmm}.npsbk";
        string? path = FileDialogRequested?.Invoke(true, suggested, "");
        if (string.IsNullOrEmpty(path)) { SetStatus("已取消导出"); return; }

        SetStatus(_owner.Store.ExportBackup(path, passphrase, out string error)
            ? $"已导出加密备份：{path}　请把口令记在别处（忘记口令 = 备份作废）"
            : error);
    }

    /// <summary>
    /// 导入流程的入口：先让用户挑文件，再问口令。
    /// 口令的校验与真正导入都在提示条的提交分支里（见 <c>HandlePromptClick</c>）——
    /// 因为「口令不对」时必须保持提示条打开让用户改，那段逻辑只能在那里。
    /// </summary>
    private void StartImport()
    {
        CommitActiveField();

        string? path = FileDialogRequested?.Invoke(false, "", "");
        if (string.IsNullOrEmpty(path)) { SetStatus("已取消导入"); return; }

        _pendingImportPath = path;
        _passphrase = "";
        ShowPrompt(PromptKind.ImportPassphrase);
        SetStatus("输入该备份的口令（来自本机本账户的备份可留空直接确定）");
    }

    /// <summary>
    /// 在资源管理器里打开密钥库所在目录（用户要手工备份 / 检查文件时用）。
    /// 面板不碰进程与 Win32，所以这里只做一件事：报出真实路径并起进程 —— 全程吞异常。
    /// </summary>
    private void OpenDataFolder()
    {
        try
        {
            string folder = PluginPaths.Folder;
            System.IO.Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
            SetStatus($"已在资源管理器中打开：{folder}");
        }
        catch (Exception ex)
        {
            SetStatus($"打开文件夹失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 点「配置教程」：把教程导出为 Markdown + HTML 并用**默认浏览器**打开。
    ///
    /// ★ 面板不自己落盘、也不自己起进程 ★ 那两件事都是有副作用的系统动作，
    /// 交给宿主执行（见 <see cref="IPanelHost.OpenTutorial"/>）；
    /// 而且面板一旦引用了进程 / 文件写入，它在验证工程里就不再是「纯逻辑」了。
    /// 这里只做两件事：把「用户点了」这个意图转达出去、把返回的**真实结论**写进状态行。
    ///
    /// ★ 状态行显示的是实现返回的原文 ★ 不写「已打开教程」这类写死的成功话术：
    /// 临时目录不可写、机器上没有默认浏览器时，那句话就是假的（见接口注释里的理由）。
    /// </summary>
    private void OpenTutorial() => SetStatus(_owner.OpenTutorial());

    // ====================================================================
    // 提示条 / 状态
    // ====================================================================

    private void ShowPrompt(PromptKind kind)
    {
        _prompt = kind;
        _focus = Focus.None;

        if (kind is PromptKind.ExportPassphrase or PromptKind.ImportPassphrase)
        {
            _focus = Focus.Passphrase;
            BeginEdit("", Focus.Passphrase);
            _caretOn = true;
            _caretHoldUntil = Environment.TickCount64 + CaretBlinkMs;
        }
    }

    private void HidePrompt()
    {
        _prompt = PromptKind.None;
        _focus = Focus.None;
        _passphrase = "";
        _pendingImportPath = "";
        _pendingDeleteIndex = -1;
    }

    private void CancelPrompt()
    {
        CommitActiveField();
        HidePrompt();
        SetStatus("已取消");
    }

    private void SetStatus(string message)
    {
        _status = message;
        // 状态行不是日志：留 12 秒足够看完，之后自动让位回密钥库的真实状态
        _statusUntil = Environment.TickCount64 + 12_000;
        InvalidateRequested?.Invoke();
    }

    // ====================================================================
    // 关窗询问
    // ====================================================================

    /// <summary>
    /// 窗口请求关闭。返回 true = 面板已接管（弹了询问条，窗口不要关）；
    /// 返回 false = 没有未保存的修改，可以直接关。
    /// </summary>
    public bool HandleCloseRequest()
    {
        lock (_sync)
        {
            CommitActiveField();

            if (_syncModalOpen)
            {
                _syncModalOpen = false;
                _focus = Focus.None;
                InvalidateRequested?.Invoke();
                return true;
            }

            if (!_dirty) return false;

            ShowPrompt(PromptKind.ConfirmDiscard);
            SetStatus("有未保存的修改 —— 请选择「保存并关闭 / 放弃并关闭 / 取消」");
            return true;
        }
    }

    // ====================================================================
    // 坚果云 / WebDAV 同步弹层
    // ====================================================================

    private void OpenSyncModal()
    {
        CommitActiveField();
        _focus = Focus.None;
        _syncDraft = _owner.LoadWebDavConfig();
        _syncAppPwdVisible = false;
        _syncKeyVisible = false;
        _syncModalOpen = true;
        if (_syncDraft.LastSyncUtc > 0)
        {
            var local = DateTimeOffset.FromUnixTimeSeconds(_syncDraft.LastSyncUtc).ToLocalTime();
            _syncStatus = $"上次同步：{local:MM-dd HH:mm:ss} · {_syncDraft.LastSyncNote}";
        }
        else
        {
            _syncStatus = "填写坚果云账号、应用密码（非登录密码）与至少 8 位加密口令";
        }
    }

    private void DrawSyncModal(SKCanvas canvas, int width, int height)
    {
        using var fill = new SKPaint { IsAntialias = true };
        using var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke };
        using var text = new SKPaint { IsAntialias = true };
        using var label = PluginFonts.TextPaint(11.5f);

        // 半透明遮罩，视觉隔离底部表单
        fill.Color = new SKColor(0, 0, 0, 155);
        canvas.DrawRect(new SKRect(0, 0, width, height), fill);

        var card = _layout.SyncCard;
        WinUi.Card(canvas, card, _theme, fill, stroke);
        fill.Color = _theme.Background.WithAlpha(245);
        canvas.DrawRoundRect(card, 8f, 8f, fill);
        stroke.Color = _theme.Divider;
        stroke.StrokeWidth = 1f;
        canvas.DrawRoundRect(card, 8f, 8f, stroke);

        using var titlePaint = PluginFonts.TextPaint(14f);
        titlePaint.Color = _theme.Text;
        string title = "坚果云 / WebDAV 端到端加密同步";
        PluginFonts.Fit(titlePaint, title);
        canvas.DrawText(title, card.Left + 20f, card.Top + 28f, titlePaint);

        using var subPaint = PluginFonts.TextPaint(10.5f);
        subPaint.Color = _theme.TextTertiary;
        string sub = "仅上传 AES-256-GCM 密文（.npsbk），应用密码与加密口令经 DPAPI 本机加密存储";
        PluginFonts.Fit(subPaint, sub);
        canvas.DrawText(sub, card.Left + 20f, card.Top + 46f, subPaint);

        DrawLabel(canvas, label, "服务器", _layout.SyncServer);
        DrawField(canvas, _layout.SyncServer, _syncDraft.ServerUrl, Focus.SyncServer, WebDavConfig.DefaultServerUrl);

        DrawLabel(canvas, label, "账号", _layout.SyncUser);
        DrawField(canvas, _layout.SyncUser, _syncDraft.Username, Focus.SyncUser, "坚果云注册邮箱 / WebDAV 用户名");

        DrawLabel(canvas, label, "应用密码", _layout.SyncAppPwd);
        DrawField(canvas, _layout.SyncAppPwd,
            _syncAppPwdVisible ? _syncDraft.AppPassword : Mask(_syncDraft.AppPassword),
            Focus.SyncAppPwd, "坚果云网页「安全选项 → 第三方应用管理」生成");
        WinUi.Button(canvas, _layout.SyncAppPwdToggle, _syncAppPwdVisible ? "隐藏" : "显示", _theme, fill, text,
            Hover(_layout.SyncAppPwdToggle) ? WinUi.State.Hover : WinUi.State.Normal, WinUi.Style.Subtle, 4f, stroke);

        DrawLabel(canvas, label, "远端路径", _layout.SyncPath);
        DrawField(canvas, _layout.SyncPath, _syncDraft.RemotePath, Focus.SyncPath, WebDavConfig.DefaultRemotePath);

        DrawLabel(canvas, label, "加密口令", _layout.SyncKey);
        DrawField(canvas, _layout.SyncKey,
            _syncKeyVisible ? _syncDraft.SyncPassphrase : Mask(_syncDraft.SyncPassphrase),
            Focus.SyncKey, "至少 8 位，多台电脑填写相同口令即可互通");
        WinUi.Button(canvas, _layout.SyncKeyToggle, _syncKeyVisible ? "隐藏" : "显示", _theme, fill, text,
            Hover(_layout.SyncKeyToggle) ? WinUi.State.Hover : WinUi.State.Normal, WinUi.Style.Subtle, 4f, stroke);

        WinUi.Button(canvas, _layout.SyncAutoUpload,
            _syncDraft.AutoUploadOnSave ? "保存后自动上传：开" : "保存后自动上传：关",
            _theme, fill, text,
            Hover(_layout.SyncAutoUpload) ? WinUi.State.Hover : WinUi.State.Normal,
            _syncDraft.AutoUploadOnSave ? WinUi.Style.Accent : WinUi.Style.Subtle, 4f, stroke);

        WinUi.Button(canvas, _layout.SyncAutoPull,
            _syncDraft.AutoPullOnStart ? "启动时自动拉取：开" : "启动时自动拉取：关",
            _theme, fill, text,
            Hover(_layout.SyncAutoPull) ? WinUi.State.Hover : WinUi.State.Normal,
            _syncDraft.AutoPullOnStart ? WinUi.Style.Accent : WinUi.Style.Subtle, 4f, stroke);

        WinUi.State opState(SKRect r) => _syncBusy ? WinUi.State.Disabled
            : Hover(r) ? WinUi.State.Hover : WinUi.State.Normal;

        WinUi.Button(canvas, _layout.SyncTest, _syncBusy ? "请稍候…" : "测试连接", _theme, fill, text,
            opState(_layout.SyncTest), WinUi.Style.Standard, 4f, stroke);
        WinUi.Button(canvas, _layout.SyncUpload, "立即上传", _theme, fill, text,
            opState(_layout.SyncUpload), WinUi.Style.Standard, 4f, stroke);
        WinUi.Button(canvas, _layout.SyncPull, "拉取合并", _theme, fill, text,
            opState(_layout.SyncPull), WinUi.Style.Standard, 4f, stroke);
        WinUi.Button(canvas, _layout.SyncSave, "保存配置", _theme, fill, text,
            Hover(_layout.SyncSave) ? WinUi.State.Hover : WinUi.State.Normal, WinUi.Style.Accent, 4f, stroke);
        WinUi.Button(canvas, _layout.SyncClose, "关闭", _theme, fill, text,
            Hover(_layout.SyncClose) ? WinUi.State.Hover : WinUi.State.Normal, WinUi.Style.Subtle, 4f, stroke);

        using var statusPaint = PluginFonts.TextPaint(11f);
        statusPaint.Color = _syncStatus.Contains("失败") || _syncStatus.Contains("无效") || _syncStatus.Contains("至少")
            || _syncStatus.Contains("无法") || _syncStatus.Contains("请填写")
            ? _theme.Error
            : _theme.Accent;
        string stText = IslandDraw.Truncate(statusPaint, _syncStatus, card.Width - 40f);
        PluginFonts.Fit(statusPaint, stText);
        canvas.DrawText(stText, card.Left + 20f, _layout.SyncTest.Bottom + 28f, statusPaint);

        using var tipPaint = PluginFonts.TextPaint(10f);
        tipPaint.Color = _theme.TextTertiary;
        string tip = "提示：多台电脑使用「拉取合并」会自动按账户去重，并补全缺失的密码 / 别名 / 平台字段。";
        PluginFonts.Fit(tipPaint, tip);
        canvas.DrawText(tip, card.Left + 20f, card.Bottom - 16f, tipPaint);
    }

    private void HandleSyncModalClick(float x, float y)
    {
        try
        {
            if (_focus != Focus.None)
            {
                CommitActiveField();
                _focus = Focus.None;
            }

            if (!_layout.SyncCard.Contains(x, y) || _layout.SyncClose.Contains(x, y))
            {
                _syncModalOpen = false;
                return;
            }

            if (_layout.SyncAppPwdToggle.Contains(x, y)) { _syncAppPwdVisible = !_syncAppPwdVisible; return; }
            if (_layout.SyncKeyToggle.Contains(x, y)) { _syncKeyVisible = !_syncKeyVisible; return; }
            if (_layout.SyncAutoUpload.Contains(x, y)) { _syncDraft.AutoUploadOnSave = !_syncDraft.AutoUploadOnSave; return; }
            if (_layout.SyncAutoPull.Contains(x, y)) { _syncDraft.AutoPullOnStart = !_syncDraft.AutoPullOnStart; return; }
            if (_layout.SyncSave.Contains(x, y)) { SaveSyncConfig(); return; }

            if (_syncBusy) return;

            if (_layout.SyncTest.Contains(x, y)) { RunSyncAction("test"); return; }
            if (_layout.SyncUpload.Contains(x, y)) { RunSyncAction("upload"); return; }
            if (_layout.SyncPull.Contains(x, y)) { RunSyncAction("pull"); return; }
        }
        finally
        {
            InvalidateRequested?.Invoke();
        }
    }

    private void SaveSyncConfig()
    {
        _syncDraft.ServerUrl = WebDavConfig.NormalizeServerUrl(_syncDraft.ServerUrl);
        _syncDraft.Username = (_syncDraft.Username ?? "").Trim();
        _syncDraft.RemotePath = WebDavConfig.NormalizeRemotePath(_syncDraft.RemotePath);
        _owner.SaveWebDavConfig(_syncDraft);
        _syncConfigured = _syncDraft.IsConfigured;
        _syncStatus = _syncConfigured
            ? "已加密保存云同步配置（DPAPI 本机保护）"
            : "已保存（请补全账号、应用密码及至少 8 位加密口令后启用自动同步）";
        SetStatus(_syncStatus);
    }

    private void RunSyncAction(string kind)
    {
        // 操作前先保存当前草稿配置，确保点击立即上传/拉取用的就是界面上的值
        var cfg = _syncDraft.Clone();
        cfg.ServerUrl = WebDavConfig.NormalizeServerUrl(cfg.ServerUrl);
        cfg.Username = (cfg.Username ?? "").Trim();
        cfg.RemotePath = WebDavConfig.NormalizeRemotePath(cfg.RemotePath);
        _owner.SaveWebDavConfig(cfg);
        _syncConfigured = cfg.IsConfigured;

        _syncBusy = true;
        _syncStatus = kind switch
        {
            "test" => "正在测试坚果云 / WebDAV 连接…",
            "upload" => "正在加密并上传到远端…",
            _ => "正在下载并解密合并…",
        };

        _ = Task.Run(async () =>
        {
            WebDavSyncResult result = kind switch
            {
                "test" => await WebDavSyncClient.TestAsync(cfg).ConfigureAwait(false),
                "upload" => await WebDavSyncClient.UploadAsync(cfg, _owner.Store).ConfigureAwait(false),
                _ => await WebDavSyncClient.PullAndMergeAsync(cfg, _owner.Store).ConfigureAwait(false),
            };

            lock (_sync)
            {
                _syncBusy = false;
                _syncStatus = result.Message;
                if (result.Ok && kind is "upload" or "pull")
                {
                    _syncDraft.LastSyncUtc = Totp.NowUnixSeconds();
                    _syncDraft.LastSyncNote = result.Message;
                    _owner.SaveWebDavConfig(_syncDraft);
                }
            }

            if (result.Ok && kind == "pull" && (result.Added > 0 || result.Updated > 0))
            {
                Reload(keepSyncModal: true);
                LayoutRefreshRequested?.Invoke();
            }

            InvalidateRequested?.Invoke();
        });
    }

    // ====================================================================
    // 测试探针（只读）
    // ====================================================================
    // 「光标在第几个字符」「选区是哪一段」「点哪一行选中了哪条」这些状态无法从像素上可靠断言
    // （去数画布像素既脆又难读）。把内部状态直接暴露给验证工程，这些行为才可能自动化回归。

    internal int ProbeCaretIndex { get { lock (_sync) return _edit.Caret; } }
    internal int ProbeSelectionStart { get { lock (_sync) return _edit.SelectionStart; } }
    internal int ProbeSelectionEnd { get { lock (_sync) return _edit.SelectionEnd; } }
    internal string ProbeFieldText { get { lock (_sync) return _edit.Text; } }
    internal string ProbeFocus { get { lock (_sync) return _focus.ToString(); } }
    internal int ProbeAccountCount { get { lock (_sync) return _accounts.Count; } }
    internal int ProbeSelected { get { lock (_sync) return _selected; } }
    internal string ProbeStatus { get { lock (_sync) return _status; } }
    internal bool ProbeIsDirty { get { lock (_sync) return _dirty; } }

    /// <summary>探针：偏好副本里「上岛」的记录数（验证面板的记下 → 保存模型用）。</summary>
    internal int ProbeIslandCount
    {
        get
        {
            lock (_sync)
            {
                return string.IsNullOrWhiteSpace(_prefs.IslandAccountIds)
                    ? 0
                    : _prefs.IslandAccountIds.Split(',', StringSplitOptions.RemoveEmptyEntries).Length;
            }
        }
    }
    internal string ProbePrompt { get { lock (_sync) return _prompt.ToString(); } }
    internal string ProbeDraftSecret { get { lock (_sync) return _draft.Secret; } }
    internal string ProbeDraftAlias { get { lock (_sync) return _draft.Alias; } }

    /// <summary>当前悬停元素的编号（0 = 没悬停在任何东西上）。用来断言「悬停是否会被感知」。</summary>
    internal int ProbeHoverTarget { get { lock (_sync) return _hoverTarget; } }

    /// <summary>探针：编辑器列（右列）内容的左边界（生产几何，不重抄常量）。</summary>
    internal float ProbeColumnLeft() { lock (_sync) return _layout.ColumnLeft; }

    /// <summary>当前草稿的密钥是不是「人手打的」（会触发那条防错位提示，见 <c>_secretTyped</c>）。</summary>
    internal bool ProbeSecretTyped { get { lock (_sync) return _secretTyped; } }

    /// <summary>某条账户此刻的验证码（验证「存进去的那条算出来的码对不对」用）。</summary>
    internal string ProbeCodeAt(int index, long unixSeconds)
    {
        lock (_sync)
        {
            if (index < 0 || index >= _accounts.Count) return "";
            return _accounts[index].CodeAt(unixSeconds);
        }
    }

    /// <summary>某条账户的归一化密钥（断言「粘贴进来的密钥被收拾成了什么」）。</summary>
    internal string ProbeSecretAt(int index)
    {
        lock (_sync)
        {
            if (index < 0 || index >= _accounts.Count) return "";
            return _accounts[index].Secret;
        }
    }

    /// <summary>某条账户的算法参数摘要（断言「默认 6 位 / 30 秒 / SHA1 有没有被改动」）。</summary>
    internal string ProbeAlgorithmAt(int index)
    {
        lock (_sync)
        {
            if (index < 0 || index >= _accounts.Count) return "";
            return _accounts[index].DescribeAlgorithm();
        }
    }

    /// <summary>把某个元素的矩形报给验证工程，测试才能算出「点哪里」。</summary>
    internal SKRect ProbeRect(string name)
    {
        lock (_sync)
        {
            EnsureLayout(_lastWidth > 0 ? _lastWidth : DefaultWidth, _lastHeight > 0 ? _lastHeight : DefaultHeight);
            return name switch
            {
                "Search" => _layout.Search,
                "List" => _layout.List,
                "Add" => _layout.Add,
                "Delete" => _layout.Delete,
                "MoveUp" => _layout.MoveUp,
                "MoveDown" => _layout.MoveDown,
                "Alias" => _layout.Alias,
                "Issuer" => _layout.Issuer,
                "Name" => _layout.Name,
                "Password" => _layout.Password,
                "Secret" => _layout.Secret,
                "Apply" => _layout.Apply,
                "Revert" => _layout.Revert,
                "ScanScreen" => _layout.ScanScreen,
                "ScanImage" => _layout.ScanImage,
                "CloudSync" => _layout.CloudSync,
                "HoverShowCode" => _layout.HoverShowCode,
                "PasteLink" => _layout.PasteLink,
                "Save" => _layout.Save,
                "Export" => _layout.Export,
                "Import" => _layout.Import,
                "OpenFolder" => _layout.OpenFolder,
                "Tutorial" => _layout.Tutorial,
                "KindTotp" => _layout.KindTotp,
                "KindSteam" => _layout.KindSteam,
                "Digits6" => _layout.Digits6,
                "Digits8" => _layout.Digits8,
                "Topmost" => _layout.Topmost,
                "PromptPrimary" => _layout.PromptPrimary,
                "PromptDanger" => _layout.PromptDanger,
                "PromptCancel" => _layout.PromptCancel,
                "Passphrase" => _layout.Passphrase,
                _ => default,
            };
        }
    }

    /// <summary>验证工程用的「点一下」：走与真实鼠标完全相同的那三条路径。</summary>
    internal void ProbeClick(float x, float y)
    {
        OnMouseDown(x, y);
        OnMouseUp(x, y);
    }
}
