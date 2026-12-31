using NotchPeninsula.Plugins;
using SkiaSharp;

namespace Nps2FA;

/// <summary>
/// 宿主侧设置的键名。刻意全部带 <c>Hub.</c> 前缀 —— 这些键只在「插件设置中心」与
/// 本插件之间做镜像，不与原有的存储格式混用。
/// </summary>
internal static class HubKeys
{
    public const string IslandShowCode = "Hub.IslandShowCode";
    public const string HoverToShowCode = "Hub.HoverToShowCode";
    public const string MaskCodes = "Hub.MaskCodes";
    public const string NotifyOnCopy = "Hub.NotifyOnCopy";
    public const string Selected = "Hub.Selected";        // 账号在列表里的下标
    public const string IslandPrefix = "Hub.Island.";     // + 账号 Id
}

/// <summary>
/// 「插件设置中心」（NpsSettingsHub）的注入页。
///
/// ★ 数据的真源仍然是本插件的加密库（<see cref="AccountStore"/>）★
/// 设置中心只认宿主设置键（字符串），所以这里做的是**镜像**：中心 ↔ 宿主键 ↔ <see cref="PluginPrefs"/>。
/// 两个方向都在 <see cref="Nps2FAPlugin"/> 里，用一个重入标志防止互相触发。
///
/// 账号的「上岛」用 **账号 Id** 做键尾，不用下标 —— 下标会随增删漂移，
/// 而 Id 是稳定的，「删掉一个账号」不会让另一个账号莫名被取消勾选。
/// </summary>
internal sealed class HubSettingsPage : ISettingsPage, ICustomSettingsPage
{
    private readonly AccountStore _store;

    public HubSettingsPage(AccountStore store) => _store = store;

    public string Title => "2FA 快捷登录";

    public IReadOnlyList<SettingControl> Controls
    {
        get
        {
            var prefs = _store.PrefsSnapshot();
            var accounts = _store.Snapshot();
            var onIsland = SplitIds(prefs.IslandAccountIds);

            var list = new List<SettingControl>(8 + accounts.Length)
            {
                new HubToggle(HubKeys.IslandShowCode, "岛内显示验证码", prefs.IslandShowCode, "岛上显示",
                    "关掉后岛上只显示别名，更隐蔽。"),
                new HubToggle(HubKeys.HoverToShowCode, "悬浮才显示验证码", prefs.HoverToShowCode, "岛上显示",
                    "开着时平时遮码、鼠标悬浮才明文；优先级低于下面两个开关。"),
                new HubToggle(HubKeys.MaskCodes, "隐私遮码", prefs.MaskCodes, "岛上显示",
                    "所有位置都用圆点遮盖，点一下才短暂显示。"),
                new HubToggle(HubKeys.NotifyOnCopy, "复制后提醒", prefs.NotifyOnCopy, "岛上显示"),
            };

            // 账号上岛：一条一个勾选，标题用别名（没有别名就用平台名）
            if (accounts.Length > 0)
            {
                foreach (var a in accounts)
                {
                    string label = string.IsNullOrWhiteSpace(a.Title) ? "（未命名）" : a.Title;
                    if (!string.IsNullOrWhiteSpace(a.Issuer) && a.Issuer != a.Title)
                        label += $" · {a.Issuer}";
                    list.Add(new HubToggle(HubKeys.IslandPrefix + a.Id, label,
                        onIsland.Contains(a.Id), "账号上岛",
                        "勾选 = 这条出现在岛上；多条会按固定节奏轮换。"));
                }

                // 当前选中账号：设置中心只认「选项下标」，所以这里把账号顺序原样交出去
                string[] options = new string[accounts.Length];
                int selectedIndex = 0;
                for (int i = 0; i < accounts.Length; i++)
                {
                    options[i] = string.IsNullOrWhiteSpace(accounts[i].Title) ? $"账号 {i + 1}" : accounts[i].Title;
                    if (accounts[i].Id == prefs.SelectedAccountId) selectedIndex = i;
                }
                list.Add(new HubChoice(HubKeys.Selected, "当前选中账号", options, selectedIndex, "账号上岛",
                    "详情页默认高亮这一条。账号增删后选项顺序会变，请重新选择。"));
            }
            else
            {
                list.Add(new HubText("Hub.Hint", "尚无账号", "账号上岛", "请先在插件的配置窗口里添加",
                    0, "账号的增删改、导入导出与扫码都在插件的配置窗口里完成。"));
            }

            return list;
        }
    }

    private static HashSet<string> SplitIds(string raw)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (string s in (raw ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            set.Add(s);
        return set;
    }

    // ====================================================================
    // 自绘区：账号概览（自绘区收不到滚轮与键盘，所以这里只读）
    // ====================================================================

    public float MeasureHeight()
    {
        int n = Math.Min(4, _store.Count);
        return 26f + n * 24f + (_store.Count > 4 ? 14f : 0f) + 22f;
    }

    public void Draw(SKCanvas canvas, SKRect rect, RenderTheme theme)
    {
        float x = rect.Left + 12f;
        var text = theme.TextColor.WithAlpha(255);
        var sub = theme.SubTextColor.WithAlpha(230);

        var accounts = _store.Snapshot();
        Text(canvas, $"账号概览（共 {accounts.Length} 个）", x, rect.Top + 16f, 12f, text, bold: true);

        long now = Totp.NowUnixSeconds();
        var onIsland = SplitIds(_store.PrefsSnapshot().IslandAccountIds);

        int shown = Math.Min(4, accounts.Length);
        for (int i = 0; i < shown; i++)
        {
            var a = accounts[i];
            float y = rect.Top + 30f + i * 24f;

            // 上岛指示灯：亮 = 在岛上
            bool on = onIsland.Contains(a.Id);
            using (var dot = new SKPaint
            {
                IsAntialias = true,
                Color = on ? theme.TextColor.WithAlpha(255) : theme.SubTextColor.WithAlpha(90),
            })
            {
                canvas.DrawCircle(x + 3f, y + 9f, 3f, dot);
            }

            string label = string.IsNullOrWhiteSpace(a.Title) ? "（未命名）" : a.Title;
            Text(canvas, label, x + 14f, y + 13f, 11.5f, text, bold: false);

            // 剩余时间：一条细进度条 + 秒数（不显示验证码本身，概览不需要把码摊在屏幕上）
            float ratio = Totp.RemainingRatio(a.Kind, a.Period, now);
            int left = Totp.RemainingSeconds(a.Kind, a.Period, now);
            float barX = x + 160f;
            const float barW = 90f;
            using (var track = new SKPaint
            {
                IsAntialias = true,
                Color = theme.SubTextColor.WithAlpha(60),
            })
            {
                canvas.DrawRoundRect(new SKRect(barX, y + 5f, barX + barW, y + 8f), 1.5f, 1.5f, track);
            }
            using (var fill = new SKPaint
            {
                IsAntialias = true,
                Color = theme.TextColor.WithAlpha(200),
            })
            {
                canvas.DrawRoundRect(new SKRect(barX, y + 5f, barX + Math.Max(2f, barW * ratio), y + 8f),
                    1.5f, 1.5f, fill);
            }
            Text(canvas, $"{left}s", barX + barW + 8f, y + 11f, 10.5f, sub, bold: false);
        }

        float tipY = rect.Top + 30f + shown * 24f + (_store.Count > 4 ? 12f : 0f) + 12f;
        string tip = _store.Count > 4
            ? "还有更多账号；增删改、导入导出与扫码都在插件的配置窗口里。"
            : "增删改、导入导出与扫码都在插件的配置窗口里。";
        Text(canvas, tip, x, tipY, 10.5f, sub, bold: false);
    }

    public void OnMouseDown(float x, float y) { }
    public void OnMouseMove(float x, float y) { }
    public void OnMouseUp(float x, float y) { }

    /// <summary>单行文本：借 <see cref="PluginFonts"/> 的宿主字体（UI 字体含中文），不留常驻画笔。</summary>
    private static void Text(SKCanvas canvas, string text, float x, float baseline, float size,
        SKColor color, bool bold)
    {
        using var paint = PluginFonts.TextPaint(size, color);
        paint.FakeBoldText = bold;
        canvas.DrawText(text, x, baseline, paint);
    }
}


// ---- 控件形态：设置中心按属性名识别，名字必须对（详见接入文档 4.1）----

internal sealed record HubChoice(
    string Key, string Label, string[] Options, int DefaultIndex, string? Section,
    string? Description = null) : SettingControl(Key, Label);

internal sealed record HubToggle(
    string Key, string Label, bool DefaultValue, string? Section, string? Description = null)
    : SettingControl(Key, Label);

internal sealed record HubText(
    string Key, string Label, string? Section, string? Placeholder = null,
    int MaxLength = 128, string? Description = null) : SettingControl(Key, Label);
