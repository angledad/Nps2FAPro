using SkiaSharp;

namespace Nps2FA.SelfTest;

/// <summary>
/// 配置面板的验证 —— 也就是用户原始要求里最要紧的那几句：
/// 「**要用真实的输入框**，必须提供基础的**复制、粘贴、剪切**等功能，
///  点击保存后直接保存到本地对应的插件所处文件夹下」。
///
/// ★ 为什么这些必须自动化验证 ★
/// 光标的落点、选区的范围、「按了 Ctrl+X 之后框里还剩什么」这些东西**没有任何报错**，
/// 肉眼点一遍也只能验到「按下去有反应」。而它们的正确与否直接决定用户能不能把
/// 一长串 32 位 Base32 密钥准确地填进去 —— 差一位就是「验证码永远不对」。
/// 所以这里把面板当作一个可编程对象来驱动：点坐标、发字符、发按键、发滚轮，
/// 每一步之后断言内部状态（光标下标 / 选区 / 文本 / 焦点 / 是否脏 / 剪贴板）。
/// </summary>
internal static class PanelTests
{
    private const float Width = ConfigPanel.DefaultWidth;    // 1000
    private const float Height = ConfigPanel.DefaultHeight;  // 700
    private const float RowHeight = 38f;                     // ConfigPanel 的行高（与列表命中算法一致）

    private const string GitHubLink =
        "otpauth://totp/GitHub:alice%40example.com"
        + "?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&issuer=GitHub&algorithm=SHA1&digits=6&period=30";

    public static void Run(TestRunner t, string dataDir)
    {
        // 这一组要验的正是「从零开始添加第一条」，所以先把上一组（StoreTests）留下的密钥库清干净。
        // 顺带真的走一遍「全新用户」的路径 —— 那是最重要的一条路，也是唯一没有任何历史状态可依赖的一条。
        foreach (var path in new[] { PluginPaths.VaultFile, PluginPaths.KeyFile, PluginPaths.VaultBackupFile })
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch { /* 删不掉就让后面的断言去暴露 */ }
        }

        var host = new FakePanelHost();
        var panel = new ConfigPanel(host);
        panel.FileDialogRequested = (save, _, _) => save ? ExportPath(dataDir) : ImportPath(dataDir);

        bool topmostToggled = false;
        bool discardRequested = false;
        panel.TopmostToggleRequested = () => topmostToggled = true;
        panel.DiscardRequested = () => discardRequested = true;

        t.Group("配置面板：渲染（真画一遍，防住「绘制代码里有空引用」这类问题）");

        t.NoThrow(() => DrawOnce(panel), "在 1000×700 上完整绘制一帧");
        t.NoThrow(() => DrawOnce(panel, 840, 610), "在最小尺寸 840×610 上绘制一帧");
        t.NoThrow(() => DrawOnce(panel, 1600, 1000), "在放大尺寸 1600×1000 上绘制一帧");
        DrawOnce(panel);   // 回到默认尺寸，后续 ProbeRect 用它算布局

        t.Group("配置面板：初始状态");

        t.Eq(panel.ProbeAccountCount, 0, "初始没有账户");
        t.Eq(panel.ProbeFocus, "None", "初始没有焦点");
        t.False(panel.ProbeIsDirty, "初始不是「有未保存修改」");
        t.Eq(panel.ProbePrompt, "None", "初始没有提示条");

        t.Group("真输入框：光标、插入、退格、删除");

        Click(panel, "Add");
        t.Eq(panel.ProbeFocus, "Alias", "点「新增」后焦点自动落在别名框（用户接着就能打字）");
        t.Eq(panel.ProbeSelected, -1, "草稿态：没有选中任何已有记录");

        Type(panel, "Work GitHub");
        t.Eq(panel.ProbeFieldText, "Work GitHub", "输入的文字进入编辑框");
        t.Eq(panel.ProbeCaretIndex, 11, "光标停在末尾");
        t.True(panel.ProbeIsDirty, "改动了内容 → 标记为有未保存修改");

        panel.OnSpecialKey(0x24, false, false);                       // Home
        t.Eq(panel.ProbeCaretIndex, 0, "Home → 光标到开头");
        panel.OnSpecialKey(0x27, false, false);                       // Right
        panel.OnSpecialKey(0x27, false, false);                       // Right
        t.Eq(panel.ProbeCaretIndex, 2, "两次 → → 光标在第 2 个字符之前");

        Type(panel, "X");
        t.Eq(panel.ProbeFieldText, "WoXrk GitHub", "字符插在**光标处**（不是追加到末尾）");
        t.Eq(panel.ProbeCaretIndex, 3, "插入后光标前进一格");

        panel.OnChar('\b');
        t.Eq(panel.ProbeFieldText, "Work GitHub", "退格删掉光标前一个字符");
        t.Eq(panel.ProbeCaretIndex, 2, "退格后光标后退一格");

        panel.OnSpecialKey(0x2E, false, false);                       // Delete
        t.Eq(panel.ProbeFieldText, "Wok GitHub", "Delete 删掉**光标处**那个字符");
        t.Eq(panel.ProbeCaretIndex, 2, "Delete 后光标不动");

        panel.OnSpecialKey(0x23, false, false);                       // End
        t.Eq(panel.ProbeCaretIndex, 10, "End → 光标到末尾");

        t.Group("真输入框：选区与 Shift 扩展");

        panel.OnSpecialKey(0x24, shift: true, ctrl: false);            // Shift+Home
        t.Eq(panel.ProbeSelectionStart, 0, "Shift+Home 选区起点 = 0");
        t.Eq(panel.ProbeSelectionEnd, 10, "Shift+Home 选区终点 = 文本末尾");
        t.Eq(panel.ProbeCaretIndex, 0, "扩展选区时光标移到选区端（锚点留在原地）");

        panel.OnSpecialKey(0x23, shift: false, ctrl: false);           // End（取消选区）
        t.Eq(panel.ProbeSelectionStart, panel.ProbeSelectionEnd, "不按 Shift 时选区被取消");

        panel.OnChar('\u0001');                                        // Ctrl+A
        t.Eq(panel.ProbeSelectionStart, 0, "Ctrl+A 全选（起点）");
        t.Eq(panel.ProbeSelectionEnd, 10, "Ctrl+A 全选（终点）");

        t.Group("真输入框：复制 / 剪切 / 粘贴（走真实剪贴板通道）");

        Type(panel, "Y");                                              // 有选区时输入 = 替换选区
        t.Eq(panel.ProbeFieldText, "Y", "有选区时输入字符**替换**选区（编辑框的通行语义）");

        panel.OnChar('\u0001');                                        // Ctrl+A
        panel.OnChar('\u0003');                                        // Ctrl+C
        t.Eq(host.Clipboard, "Y", "Ctrl+C 把选中内容写进剪贴板");

        panel.OnChar('\u0018');                                        // Ctrl+X
        t.Eq(host.Clipboard, "Y", "Ctrl+X 同样写进剪贴板");
        t.Eq(panel.ProbeFieldText, "", "Ctrl+X 把内容从框里删掉");
        t.Eq(panel.ProbeCaretIndex, 0, "剪切后光标回到 0");

        panel.OnChar('\u0016');                                        // Ctrl+V
        t.Eq(panel.ProbeFieldText, "Y", "Ctrl+V 把剪贴板内容粘回来");
        t.Eq(panel.ProbeCaretIndex, 1, "粘贴后光标在插入内容之后");

        // 粘进中文（输入法上屏走的也是这条路：一次送入一串字符）
        host.Clipboard = "公司 GitHub";
        panel.OnChar('\u0001');
        panel.OnChar('\u0016');
        t.Eq(panel.ProbeFieldText, "公司 GitHub", "粘贴中文正常（不经 IME 直接送字符）");

        // ★ 剪贴板被别的程序占着时，剪切必须**放弃**而不是先把内容删掉 ★
        //   否则用户的密钥会凭空消失 —— 这是最不该发生的一种数据丢失。
        panel.OnChar('\u0001');
        host.ClipboardWritable = false;
        panel.OnChar('\u0018');                                        // Ctrl+X
        t.Eq(panel.ProbeFieldText, "公司 GitHub", "剪贴板写不进去时内容**原样保留**");
        t.True(panel.ProbeStatus.Contains("剪切失败"), $"并如实告知失败（实际：{panel.ProbeStatus}）");
        host.ClipboardWritable = true;

        t.Group("输入框：Ctrl+C 在没有选区时复制整格（密钥框最需要这个）");

        // 密钥框里要核对一长串 32 位密钥，拖选整段很麻烦 —— 没有选区时复制全部是有意的行为。
        Click(panel, "Secret");
        t.Eq(panel.ProbeFocus, "Secret", "点进密钥框");
        Type(panel, "MZXW6YTBOI");
        host.Clipboard = "";
        panel.OnChar('\u0003');                                        // Ctrl+C
        t.Eq(host.Clipboard, "MZXW6YTBOI", "没有选区时 Ctrl+C 复制整格内容");

        t.Group("Tab 在输入框之间循环");

        Click(panel, "Alias");
        t.Eq(panel.ProbeFocus, "Alias", "焦点 = 别名");
        panel.OnChar('\t');
        t.Eq(panel.ProbeFocus, "Issuer", "Tab → 平台");
        panel.OnChar('\t');
        t.Eq(panel.ProbeFocus, "Name", "Tab → 账号");
        panel.OnChar('\t');
        t.Eq(panel.ProbeFocus, "Secret", "Tab → 密钥");
        panel.OnChar('\t');
        t.Eq(panel.ProbeFocus, "Alias", "Tab 回到别名（循环）");

        t.Group("添加第一条：在密钥框里粘贴 otpauth:// 链接 = 整条自动填好");

        Click(panel, "Alias");
        panel.OnChar('\u0001');                                        // 全选
        Type(panel, "公司 GitHub");                                     // 替换掉之前的内容
        panel.OnChar('\t');                                            // → 平台（提交别名）
        panel.OnChar('\t');                                            // → 账号
        panel.OnChar('\t');                                            // → 密钥

        host.Clipboard = GitHubLink;
        panel.OnChar('\u0016');                                        // Ctrl+V
        t.True(panel.ProbeStatus.Contains("已识别"), $"粘贴链接后给出识别摘要（实际：{panel.ProbeStatus}）");
        t.Eq(panel.ProbeDraftAlias, "公司 GitHub", "已填的别名**不被**链接覆盖");
        t.Eq(panel.ProbeDraftSecret, "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", "密钥从链接里解析出来");
        t.Eq(panel.ProbeFocus, "None", "链接解析后焦点被摘掉（避免下一次输入把旧值写回去）");

        DrawOnce(panel);
        Click(panel, "Apply");
        t.Eq(panel.ProbeAccountCount, 1, "点「应用」后记录进入列表");
        t.True(panel.ProbeIsDirty, "有未保存的修改");

        t.Group("保存到插件自己的文件夹");

        t.True(host.Store.Count == 0, "「保存」之前存储里还没有东西（只是列表里有）");
        panel.OnChar('\u0013');                                        // Ctrl+S
        t.False(panel.ProbeIsDirty, "Ctrl+S 之后不再是「有未保存修改」");
        t.True(panel.ProbeStatus.Contains("已保存"), $"状态行确认保存成功（实际：{panel.ProbeStatus}）");
        t.Eq(host.Store.Count, 1, "存储里确实有了 1 条");

        t.True(File.Exists(PluginPaths.VaultFile), "密钥库文件真的写到了插件自己的文件夹下");
        t.True(File.Exists(PluginPaths.KeyFile), "主密钥文件也在那里");
        t.Eq(Path.GetDirectoryName(PluginPaths.VaultFile), dataDir, "两个文件都在插件的数据目录里");

        var fromDisk = new AccountStore();
        fromDisk.Load();
        t.Eq(fromDisk.State, VaultState.Ready, "从磁盘重新打开：可用");
        t.Eq(fromDisk.Count, 1, "从磁盘重新打开：1 条");
        var saved = fromDisk.Snapshot()[0];
        t.Eq(saved.Alias, "公司 GitHub", "落盘后别名一致");
        t.Eq(saved.Issuer, "GitHub", "落盘后平台一致");
        t.Eq(saved.Name, "alice@example.com", "落盘后账号一致");
        t.Eq(saved.Secret, "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", "落盘后密钥一致");

        t.Group("添加第二条：在密钥框里粘贴**裸 Base32** 必须是普通粘贴");

        Click(panel, "Add");
        Type(panel, "裸密钥条目");
        panel.OnChar('\t');                                            // → 平台
        Type(panel, "ACME");
        panel.OnChar('\t');                                            // → 账号
        Type(panel, "bob");
        panel.OnChar('\t');                                            // → 密钥

        host.Clipboard = "MZXW6YTBOI======";
        panel.OnChar('\u0016');
        t.Eq(panel.ProbeFocus, "Secret", "裸密钥走的是普通粘贴（焦点仍在密钥框）");
        t.Eq(panel.ProbeFieldText, "MZXW6YTBOI======", "粘贴进框里的就是剪贴板原文");

        DrawOnce(panel);
        Click(panel, "Apply");
        t.Eq(panel.ProbeAccountCount, 2, "第二条进入列表");
        Click(panel, "Save");
        t.Eq(panel.ProbeAccountCount, 2, "点「保存」成功（记录数不变）");

        var twoAccounts = new AccountStore();
        twoAccounts.Load();
        t.Eq(twoAccounts.Count, 2, "两条都已落盘");
        t.True(twoAccounts.Snapshot().Any(a => a.Issuer == "ACME"), "第二条（ACME）也在磁盘上");

        t.Group("列表：点击选中、上移下移、删除（带确认）");

        panel.Reload();
        t.Eq(panel.ProbeAccountCount, 2, "重新装载后有 2 条");

        ClickListSlot(panel, 0);
        t.Eq(panel.ProbeSelected, 0, "点列表第 1 行 → 选中第 1 条");

        Click(panel, "MoveDown");
        t.Eq(panel.ProbeSelected, 1, "下移后选中项跟着走");
        Click(panel, "MoveUp");
        t.Eq(panel.ProbeSelected, 0, "上移回来");

        // 滚轮只滚列表，不该改变选中项（否则「想翻页看看」会意外切换正在看的账户）
        int selectedBeforeWheel = panel.ProbeSelected;
        panel.OnWheel(200f, panel.ProbeRect("List").MidY, -3f);
        t.Eq(panel.ProbeSelected, selectedBeforeWheel, "滚轮滚动不改变当前选中项");

        // 删除必须**先确认**：密钥删掉不可恢复，一次误点就没了
        Click(panel, "Delete");
        t.Eq(panel.ProbePrompt, "ConfirmDelete", "点删除弹出确认条");
        Click(panel, "PromptCancel");
        t.Eq(panel.ProbePrompt, "None", "取消后提示条收起");
        t.Eq(panel.ProbeAccountCount, 2, "取消删除后记录仍在");

        Click(panel, "Delete");
        Click(panel, "PromptPrimary");
        t.Eq(panel.ProbePrompt, "None", "确认后提示条收起");
        t.Eq(panel.ProbeAccountCount, 1, "确认后确实删掉了一条");
        t.True(panel.ProbeIsDirty, "删除属于未保存的修改");

        t.Group("未保存就关窗口：必须问，而且「取消」要真的取消");

        t.True(panel.HandleCloseRequest(), "有未保存修改时，关窗请求被面板接管");
        t.Eq(panel.ProbePrompt, "ConfirmDiscard", "弹出「保存并关闭 / 放弃并关闭 / 取消」");
        Click(panel, "PromptCancel");
        t.Eq(panel.ProbePrompt, "None", "点「取消」后提示条收起");
        t.False(discardRequested, "点「取消」**没有**触发关窗");

        // 「保存并关闭」
        t.True(panel.HandleCloseRequest(), "再次请求关窗，仍然要问");
        Click(panel, "PromptPrimary");
        t.True(discardRequested, "点「保存并关闭」触发了关窗");
        t.False(panel.ProbeIsDirty, "关窗前已完成保存");

        var afterDelete = new AccountStore();
        afterDelete.Load();
        t.Eq(afterDelete.Count, 1, "删除结果已落盘");

        // 没有未保存修改时，关窗不该再问
        discardRequested = false;
        panel.Reload();
        t.False(panel.HandleCloseRequest(), "没有未保存修改时，关窗请求直接放行（不弹无谓的确认）");
        t.False(discardRequested, "而且没有触发额外的关窗回调");

        // 「放弃并关闭」
        Click(panel, "Alias");
        Type(panel, "改一下");
        t.True(panel.HandleCloseRequest(), "改动后请求关窗 → 又弹确认");
        Click(panel, "PromptDanger");
        t.True(discardRequested, "点「放弃并关闭」触发了关窗");
        var afterDiscard = new AccountStore();
        afterDiscard.Load();
        t.Eq(afterDiscard.Count, 1, "「放弃」没有把改动写进磁盘");
        panel.Reload();

        t.Group("详情页/标题条：置顶按钮的命中必须优先于拖动窗口");

        var topmostRect = panel.ProbeRect("Topmost");
        t.True(panel.WantsMouseAt(topmostRect.MidX, topmostRect.MidY),
            "置顶按钮处 → 面板接管鼠标（否则会被当成拖窗口，按钮等于半死）");
        t.False(panel.WantsMouseAt(Width / 2f, topmostRect.MidY),
            "标题条其它位置 → 交还给窗口拖动");
        t.False(panel.WantsMouseAt(Width / 2f, Height / 2f), "内容区 → 交还给窗口（用于缩放命中）");

        Click(panel, "Topmost");
        t.True(topmostToggled, "点置顶按钮触发了窗口侧回调");
        // 标题条本身不该被当成按钮：点标题条空白处什么也不该发生
        topmostToggled = false;
        panel.ProbeClick(topmostRect.Left - 120f, topmostRect.MidY);
        t.False(topmostToggled, "点标题条空白处不触发置顶");

        t.Group("搜索框：过滤列表但不影响数据");

        int countBeforeSearch = panel.ProbeAccountCount;
        Click(panel, "Search");
        t.Eq(panel.ProbeFocus, "Search", "点进搜索框");
        Type(panel, "zzz-不可能匹配");
        t.Eq(panel.ProbeAccountCount, countBeforeSearch, "搜索不改变记录总数（只是视图过滤）");

        int selectedDuringEmptyView = panel.ProbeSelected;
        ClickListSlot(panel, 0);
        t.Eq(panel.ProbeSelected, selectedDuringEmptyView, "过滤到空列表时点列表不会误选中任何东西");

        // ⚠️ 点列表会把焦点从搜索框摘掉（点内容区提交并取消焦点是标准编辑框行为），
        //    所以要接着改关键词就必须先点回搜索框。
        t.Eq(panel.ProbeFocus, "None", "点列表后焦点被摘掉（避免下一次输入跑到列表上）");
        Click(panel, "Search");
        panel.OnChar('\u0001');
        Type(panel, "GitHub");
        t.Eq(panel.ProbeFieldText, "GitHub", "搜索框里现在是新关键词");
        t.Eq(panel.ProbeAccountCount, countBeforeSearch, "换个关键词后总数仍不变");

        panel.OnChar('\u0001');
        panel.OnChar('\b');
        t.Eq(panel.ProbeFieldText, "", "清空搜索框");

        t.Group("导出加密备份：口令太短要拦住，合法口令则真的产出文件");

        Click(panel, "Export");
        t.Eq(panel.ProbePrompt, "ExportPassphrase", "点导出 → 弹出设置备份口令的提示条");
        t.Eq(panel.ProbeFocus, "Passphrase", "口令框自动获得焦点");

        Type(panel, "short");
        panel.OnChar('\r');                                            // 回车提交
        t.Eq(panel.ProbePrompt, "ExportPassphrase", "口令太短时不关提示条（让用户接着改）");
        t.True(panel.ProbeStatus.Contains("8 位"), $"如实说明长度要求（实际：{panel.ProbeStatus}）");
        t.False(File.Exists(ExportPath(dataDir)), "被拦住时没有产生备份文件");

        panel.OnChar('\u0001');
        Type(panel, BackupPassphrase);
        panel.OnChar('\r');
        t.Eq(panel.ProbePrompt, "None", "合法口令提交后提示条收起");
        t.True(File.Exists(ExportPath(dataDir)), "备份文件真的产出了");
        t.True(panel.ProbeStatus.Contains("已导出"), $"状态行确认导出（实际：{panel.ProbeStatus}）");

        byte[] exported = File.ReadAllBytes(ExportPath(dataDir));
        t.True(VaultCrypto.LooksLikeVault(exported), "导出的是加密容器（不是明文 JSON）");
        t.True(VaultCrypto.TryReadHeader(exported, out var exportHeader, out _), "导出文件头部可读");
        t.Eq(exportHeader.Mode, VaultKeyMode.Passphrase, "导出的是口令模式（可跨设备）");

        t.Group("导入备份：口令错要报错，口令对则合并进列表");

        int countBeforeImport = panel.ProbeAccountCount;

        Click(panel, "Import");
        t.Eq(panel.ProbePrompt, "ImportPassphrase", "点导入 → 选择文件后弹出输入口令的提示条");
        t.Eq(panel.ProbeFocus, "Passphrase", "口令框自动获得焦点");

        Type(panel, "definitely-wrong");
        panel.OnChar('\r');
        t.Eq(panel.ProbePrompt, "ImportPassphrase", "口令错误时不关提示条");
        t.True(panel.ProbeStatus.Contains("口令") || panel.ProbeStatus.Contains("失败"),
            $"如实说明失败原因（实际：{panel.ProbeStatus}）");
        t.Eq(panel.ProbeAccountCount, countBeforeImport, "失败时列表不变");

        panel.OnChar('\u0001');
        Type(panel, BackupPassphrase);
        panel.OnChar('\r');
        t.Eq(panel.ProbePrompt, "None", "口令正确后提示条收起");
        t.True(panel.ProbeStatus.Contains("导入"), $"状态行确认导入（实际：{panel.ProbeStatus}）");
        t.True(panel.ProbeAccountCount >= countBeforeImport, "导入不会减少记录");

        t.Group("空密钥库：新用户打开配置时不该是死路");

        foreach (var path in new[] { PluginPaths.VaultFile, PluginPaths.KeyFile, PluginPaths.VaultBackupFile })
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch { /* 同上 */ }
        }

        var freshHost = new FakePanelHost();
        var freshPanel = new ConfigPanel(freshHost);
        t.Eq(freshPanel.ProbeAccountCount, 0, "全新用户打开配置：没有记录");
        t.NoThrow(() => DrawOnce(freshPanel), "空库时也能正常绘制");
        t.False(freshPanel.IsDirty, "空库初始不是脏的");
        DrawOnce(freshPanel);
        Click(freshPanel, "Add");
        t.Eq(freshPanel.ProbeFocus, "Alias", "空库时点「新增」直接进入编辑状态");
        Type(freshPanel, "第一条");
        DrawOnce(freshPanel);
        Click(freshPanel, "Apply");
        t.Eq(freshPanel.ProbeAccountCount, 0, "密钥为空时点「应用」不会产生一条算不出码的空记录");
        t.True(freshPanel.ProbeStatus.Contains("密钥"), $"并说明原因是密钥（实际：{freshPanel.ProbeStatus}）");

        UserFeedbackRound(t, dataDir);
    }

    // ====================================================================
    // 用户实测反馈（2026-09-26 那一轮的配置界面部分）
    // ====================================================================

    /// <summary>
    /// 用户报的三条与配置界面有关的问题，逐条变成会失败的断言：
    /// <list type="number">
    ///   <item>「应用修改的按钮宽度异常」—— 操作行曾经是一个**整行宽的强调条**，
    ///         上面还叠着「撤销编辑」「从剪贴板解析链接」两个按钮；</item>
    ///   <item>由此连带：那两个按钮**从上线起就没被点到过**（命中判断里 Apply 排在最前且包含整行）；
    ///         而「从剪贴板解析链接」正是把平台给的 otpauth 链接导进来的入口；</item>
    ///   <item>「配置界面一卡一卡的」—— 悬停 / 拖选 / 点列表都不请求重绘，界面只在光标闪烁那种
    ///         顺带的重绘上「跳」一下。</item>
    /// </list>
    /// 这一组自带干净数据，不依赖前面用例留下的状态。
    /// </summary>
    private static void UserFeedbackRound(TestRunner t, string dataDir)
    {
        foreach (var path in new[] { PluginPaths.VaultFile, PluginPaths.KeyFile, PluginPaths.VaultBackupFile })
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch { /* 删不掉就让后面的断言去暴露 */ }
        }

        var host = new FakePanelHost();
        var panel = new ConfigPanel(host);
        panel.FileDialogRequested = (save, _, _) => save ? ExportPath(dataDir) : ImportPath(dataDir);
        DrawOnce(panel);

        // ---------------------------------------------------------------
        t.Group("操作行几何：三个按钮并排、互不重叠、主操作在右（用户报「应用修改按钮宽度异常」）");

        var apply = panel.ProbeRect("Apply");
        var revert = panel.ProbeRect("Revert");
        var pasteLink = panel.ProbeRect("PasteLink");
        var row = panel.ProbeRect("Alias");     // 左边界 = fieldLeft、右边界 = 右列右端，正好是「可用整行」

        t.False(apply.IsEmpty, "「应用修改」有实际尺寸");
        t.False(revert.IsEmpty, "「撤销编辑」有实际尺寸");
        t.False(pasteLink.IsEmpty, "「从剪贴板解析链接」有实际尺寸");

        // ★ 这一条就是「宽度异常」本身 ★ 旧实现里 Apply 的左边界等于 fieldLeft（整行宽）。
        t.True(apply.Width < row.Width / 2f,
            $"「应用修改」不再占满整行（{apply.Width:0} < 整行 {row.Width:0} 的一半）");
        t.Eq(apply.Right, row.Right, "「应用修改」贴右端（WinUI 的主操作位置）");

        t.False(Overlaps(apply, revert), "「应用修改」与「撤销编辑」不重叠（曾经前者完全包含后者）");
        t.False(Overlaps(apply, pasteLink), "「应用修改」与「从剪贴板解析链接」不重叠");
        t.False(Overlaps(revert, pasteLink), "「撤销编辑」与「从剪贴板解析链接」不重叠");

        // 最锋利的那一条：旧实现里这两个中心点都落在 Apply 的矩形内 ——
        // 而命中判断里 Apply 排在最前，于是「点它们等于点应用修改」。
        t.False(apply.Contains(revert.MidX, revert.MidY), "「撤销编辑」的中心不在「应用修改」的矩形内（旧实现在）");
        t.False(apply.Contains(pasteLink.MidX, pasteLink.MidY), "「从剪贴板解析链接」的中心不在「应用修改」的矩形内（旧实现在）");

        // 视觉顺序：撤销编辑 | 从剪贴板解析链接 | 应用修改
        t.True(revert.Right <= pasteLink.Left, "「撤销编辑」在「从剪贴板解析链接」左边");
        t.True(pasteLink.Right <= apply.Left, "「从剪贴板解析链接」在「应用修改」左边");
        t.Eq(revert.Top, apply.Top, "三个按钮在同一行（顶边一致）");
        t.Eq(revert.Bottom, apply.Bottom, "三个按钮在同一行（底边一致）");
        t.Eq(pasteLink.Top, apply.Top, "三个按钮在同一行（顶边一致）");

        // 宽度必须容得下文案 —— 否则文字会被按钮边缘裁掉（那也是一种「宽度异常」）
        AssertFits(t, apply, "添加到列表", "「应用修改」");
        AssertFits(t, apply, "应用修改", "「应用修改」");
        AssertFits(t, revert, "撤销编辑", "「撤销编辑」");
        AssertFits(t, pasteLink, "从剪贴板解析链接", "「从剪贴板解析链接」");

        // 在最小窗口尺寸下也不能挤在一起（840×610 是窗口侧允许的下限）
        DrawOnce(panel, ConfigPanel.MinWidth, ConfigPanel.MinHeight);
        var smallApply = panel.ProbeRect("Apply");
        var smallRevert = panel.ProbeRect("Revert");
        var smallPaste = panel.ProbeRect("PasteLink");
        t.False(Overlaps(smallApply, smallRevert), "最小窗口下「应用修改」与「撤销编辑」仍不重叠");
        t.False(Overlaps(smallApply, smallPaste), "最小窗口下「应用修改」与「从剪贴板解析链接」仍不重叠");
        t.True(smallRevert.Left >= panel.ProbeRect("Alias").Left - 0.01f,
            "最小窗口下「撤销编辑」仍在右列内容区之内（没有跑到左列的列表上）");
        DrawOnce(panel);   // 回到默认尺寸

        // ---------------------------------------------------------------
        t.Group("点击路由：三个按钮各自干自己的那件事（旧实现里两个点了等于按「应用修改」）");

        const string GitHubLink =
            "otpauth://totp/GitHub:alice%40example.com"
            + "?secret=" + TotpReferenceTests.GitHubSecret
            + "&issuer=GitHub&algorithm=SHA1&digits=6&period=30";

        var routeHost = new FakePanelHost { Clipboard = GitHubLink };
        var route = new ConfigPanel(routeHost);
        DrawOnce(route);

        t.Eq(route.ProbeAccountCount, 0, "起手没有任何记录");

        Click(route, "PasteLink");
        // ★ 判别性断言 ★ 「密钥被解析进来了」只有 ParseFromClipboard → ApplyOtpAuth 会做到；
        //   旧实现里这一下走的是 ApplyDraft（草稿密钥为空 → 只会留下一句「密钥不能为空」）。
        t.Eq(route.ProbeDraftSecret, TotpReferenceTests.GitHubSecret,
            "★ 点「从剪贴板解析链接」真的解析了链接（草稿里的密钥变成链接里那一条）★");
        t.True(route.ProbeStatus.Contains("已识别"), $"并给出了识别结果（实际：{route.ProbeStatus}）");
        t.Eq(route.ProbeAccountCount, 0, "解析只是填草稿，不会顺手把记录加进列表");

        Click(route, "Revert");
        // ★ 判别性断言 ★ 「新账户」这句状态只有 RevertDraft → AddNewDraft 会说；
        //   旧实现里这一下同样走 ApplyDraft（把刚解析出来的草稿直接加进列表）。
        t.True(route.ProbeStatus.Contains("新账户"),
            $"★ 点「撤销编辑」真的走了撤销（而不是把草稿应用进列表）★ 实际：{route.ProbeStatus}");
        t.Eq(route.ProbeAccountCount, 0, "点「撤销编辑」不会往列表里加记录");
        t.Eq(route.ProbeDraftSecret, "", "撤销之后草稿是干净的");

        Click(route, "Apply");
        t.Eq(route.ProbeAccountCount, 0, "草稿已被撤销（密钥为空），此时点「应用修改」仍然不会产生空记录");

        // 「应用修改」本身要能工作：重新解析一次再点它
        Click(route, "PasteLink");
        Click(route, "Apply");
        t.Eq(route.ProbeAccountCount, 1, "★ 点「应用修改」把记录加进了列表 ★");
        t.Eq(route.ProbeSecretAt(0), TotpReferenceTests.GitHubSecret, "落库的密钥是归一化后的 Base32 原文");

        // ---------------------------------------------------------------
        t.Group("悬停 / 拖选 / 点列表都要有即时反馈（用户报「配置界面一卡一卡的」）");

        int redraws = 0;
        route.InvalidateRequested = () => redraws++;

        // ★ 先离开一次 ★ 上面那次点击把鼠标停在「应用修改」上，悬停状态已经建立过了；
        //   不清掉的话第一条断言等于在验「同一处再报一次不算变化」——那是另一件事。
        route.OnMouseLeave();
        redraws = 0;

        var target = route.ProbeRect("Apply");
        route.OnMouseMove(target.MidX, target.MidY);
        t.Eq(redraws, 1, "★ 鼠标移到按钮上会请求一次重绘 ★（悬停高亮才能立刻出现）");
        t.True(route.ProbeHoverTarget != 0, "并且确实识别出了「正悬停在某个元素上」");

        route.OnMouseMove(target.MidX + 1f, target.MidY);
        route.OnMouseMove(target.MidX + 2f, target.MidY);
        t.Eq(redraws, 1, "在同一个按钮内继续移动**不再**重复请求重绘（否则鼠标一划就是上百次整窗重绘）");

        var other = route.ProbeRect("Save");
        route.OnMouseMove(other.MidX, other.MidY);
        t.Eq(redraws, 2, "移到另一个控件才再请求一次重绘（反馈即时、次数受控）");
        t.True(route.ProbeHoverTarget != 0, "新位置同样被识别");

        route.OnMouseLeave();
        t.Eq(redraws, 3, "★ 鼠标离开窗口会请求重绘 ★（否则最后一个高亮会一直亮着）");
        t.Eq(route.ProbeHoverTarget, 0, "离开后不再认为自己悬停在任何元素上");

        // 点列表选一条记录：旧实现里这条路径完全不重绘，界面看起来就是「点了没反应」
        Click(route, "Add");
        route.OnChar('\u0001');
        Type(route, "第二家 GitHub");
        var secretField = route.ProbeRect("Secret");
        route.ProbeClick(secretField.Left + 6f, secretField.MidY);
        routeHost.Clipboard = "JBSWY3DPEHPK3PXP";
        route.OnChar('\u0016');
        Click(route, "Apply");
        t.Eq(route.ProbeAccountCount, 2, "第二条记录已就绪（下面的点列表断言需要它）");

        redraws = 0;
        var list = route.ProbeRect("List");
        route.ProbeClick(list.Left + 40f, list.Top + 4f + RowHeight * 1 + RowHeight / 2f);
        t.Eq(route.ProbeSelected, 1, "点列表第 2 行选中了第 2 条");
        // 一次点击最多会提出两处重绘请求（光标/选中 + 悬停位置变化），窗口层会把同一批
        // 合并成一次真正的重绘（见 PanelWindow.RequestRedraw）。这里钉的是「不能一次都不提」——
        // 旧实现里这条路径 0 次请求，选中变了画面却纹丝不动。
        t.True(redraws >= 1, $"★ 点列表选中也会请求重绘 ★（实际 {redraws} 次；旧实现是 0 次）");

        // ---------------------------------------------------------------
        t.Group("从 GitHub 复制密钥到出码：端到端（真的过输入框、真的落盘、再真读回来）");

        var e2eHost = new FakePanelHost();
        var e2e = new ConfigPanel(e2eHost);
        DrawOnce(e2e);

        Click(e2e, "Add");
        Type(e2e, "公司 GitHub");

        // 把密钥**按平台页面上的样子**粘进密钥框（大写、四位一组空格）
        var secretBox = e2e.ProbeRect("Secret");
        e2e.ProbeClick(secretBox.Left + 6f, secretBox.MidY);
        e2eHost.Clipboard = "MFRG GZDF MZTW Q2LK NNWG 23TP OBYX E43U";
        e2e.OnChar('\u0016');                       // Ctrl+V
        t.Eq(e2e.ProbeFieldText, "MFRG GZDF MZTW Q2LK NNWG 23TP OBYX E43U", "密钥原样粘进了输入框");

        Click(e2e, "Apply");
        t.Eq(e2e.ProbeAccountCount, 1, "点「应用修改」后列表里有了一条");
        t.Eq(e2e.ProbeSecretAt(0), TotpReferenceTests.GitHubSecret, "空格被去掉、统一大写后落库");
        t.Eq(e2e.ProbeAlgorithmAt(0), "6 位 / 30 秒 / SHA1", "默认算法参数与 GitHub 的要求一致");

        Click(e2e, "Save");
        t.True(File.Exists(PluginPaths.VaultFile), "点「保存」后密钥库文件真的出现在插件目录下");
        t.False(e2e.ProbeIsDirty, "保存之后不再是「有未保存的修改」");
        t.True(e2e.ProbeStatus.Contains("已保存"), $"状态行确认保存（实际：{e2e.ProbeStatus}）");

        // ★ 真的从磁盘读回来算码 ★ —— 这才是用户拿到的那个码（内存里对不代表写盘后还对）
        var reloaded = new AccountStore();
        reloaded.Load();
        var stored = reloaded.Snapshot();
        t.Eq(stored.Length, 1, "落盘再读回来还是 1 条记录");

        if (stored.Length == 1)
        {
            t.Eq(stored[0].Secret, TotpReferenceTests.GitHubSecret, "读回来的密钥与存进去的一致");
            t.Eq(stored[0].Alias, "公司 GitHub", "别名也一起存住了");

            for (int i = 0; i < TotpReferenceTests.Times.Length; i++)
            {
                string got = stored[0].CodeAt(TotpReferenceTests.Times[i]);
                t.Eq(got, TotpReferenceTests.GitHubSecretCodes[i],
                    $"★ 落盘往返之后算出的码 == 独立参照实现的答案 @ t={TotpReferenceTests.Times[i]} ★");
            }
        }

        t.False(e2e.ProbeSecretTyped, "Ctrl+V 粘进密钥框的密钥不被当成「手打」");

        // ---------------------------------------------------------------
        t.Group("手打密钥的当场提示（用户报「验证码输入进 GitHub 并没有成功」的防复发）");

        // 手抄密钥最要命的地方：**错的串仍然是合法 Base32** —— 长度不变、字母表不变，
        // 于是插件算得出码、也验不出错，只有平台会说「验证码不对」，用户完全无从下手。
        // 所以「这条密钥是人打的」本身必须被说出来。
        var typedHost = new FakePanelHost();
        var typed = new ConfigPanel(typedHost);
        typed.InvalidateRequested = () => { };
        DrawOnce(typed);

        Click(typed, "Add");
        Type(typed, "手打的那条");

        var box = typed.ProbeRect("Secret");
        typed.ProbeClick(box.Left + 6f, box.MidY);
        t.False(typed.ProbeSecretTyped, "还没有输入时不算「手打」");

        Type(typed, "JBSW");
        t.True(typed.ProbeSecretTyped, "★ 在密钥框里敲字之后被记为「手打」★");
        t.True(typed.ProbeStatus.Contains("手抄"),
            $"并当场把风险说清楚（实际：{typed.ProbeStatus}）");

        // 粘贴会把它复位 —— 粘贴进来的是平台原文，不存在错位
        typedHost.Clipboard = "JBSWY3DPEHPK3PXP";
        typed.OnChar('\u0001');                 // 全选
        typed.OnChar('\u0016');                 // Ctrl+V
        t.False(typed.ProbeSecretTyped, "粘贴之后不再算「手打」（提示随之消失）");
        t.Eq(typed.ProbeFieldText, "JBSWY3DPEHPK3PXP", "粘贴的内容进入输入框");

        // 切到别的记录 / 新建草稿时也要复位，否则提示会在毫不相干的记录上挂着
        Click(typed, "Apply");
        Click(typed, "Add");
        t.False(typed.ProbeSecretTyped, "新建草稿时提示复位");

        RunIslandPrefTests(t, dataDir);
    }

    /// <summary>
    /// 岛上显示的两个开关（用户 2026-10-05）：编辑区下方「悬浮时才显示验证码」+ 列表行尾「上岛」指示灯。
    ///
    /// ★ 面板内的开关必须走「记下 → 保存」模型 ★
    /// 保存按钮会把整个偏好副本写回密钥库 —— 开关若绕开它直接写库，
    /// 写进去的值会被下一次保存**悄悄覆盖**（「刚点亮的开关灭回去」就是这么来的）。
    /// 下面专门有一条断言盯着这一点：点开关后 Store 里**必须还是旧值**，保存后才翻转。
    /// </summary>
    private static void RunIslandPrefTests(TestRunner t, string dataDir)
    {
        t.Group("岛上显示开关：悬浮才显示 + 上岛指示灯（用户 2026-10-05）");

        var host = new FakePanelHost();
        var panel = new ConfigPanel(host);
        panel.InvalidateRequested = () => { };
        panel.FileDialogRequested = (save, _, _) => save ? ExportPath(dataDir) : ImportPath(dataDir);
        DrawOnce(panel);

        // 先造一条账户进列表（「上岛」开关画在列表行尾，列表空时无处可点）
        Click(panel, "Add");
        Type(panel, "工作 GitHub");
        Click(panel, "Apply");
        Click(panel, "Save");
        t.False(panel.ProbeIsDirty, "前置：账户已保存（起点是干净状态）");

        // ---- 「悬浮时才显示验证码」 ----
        var hoverShow = panel.ProbeRect("HoverShowCode");
        var scan = panel.ProbeRect("ScanScreen");
        var apply = panel.ProbeRect("Apply");
        t.True(hoverShow.Width > 0f, "编辑区有「悬浮时才显示验证码」开关");
        t.Eq(hoverShow.Top, scan.Bottom + 8f, "它紧贴在扫码行的下一行（间距 8）");
        t.Eq(hoverShow.Right, apply.Right, "与操作行右对齐");
        t.True(hoverShow.Left >= panel.ProbeColumnLeft(), "完整落在编辑器列内（不溢出到列表列）");
        t.True(hoverShow.Bottom <= ConfigPanel.DefaultHeight - 96f, "仍在页脚上方");
        t.False(hoverShow.IntersectsWith(scan), "与扫码行互不重叠");

        t.True(host.Store.PrefsSnapshot().HoverToShowCode, "前置：偏好默认开启（用户要求的本体行为）");
        Click(panel, "HoverShowCode");
        t.True(panel.ProbeIsDirty, "点开关 = 改了未保存内容（与其他编辑动作同一模型）");
        t.True(panel.ProbeStatus.Contains("保存"), $"状态行提醒还要保存才生效（实际：{panel.ProbeStatus}）");
        t.True(host.Store.PrefsSnapshot().HoverToShowCode,
            "★ 还没保存时**写库的值不变** ★ —— 否则下一次保存会把开关悄悄翻回去");

        Click(panel, "Save");
        t.False(host.Store.PrefsSnapshot().HoverToShowCode, "★ 保存后开关真正落库（true → false）★");
        Click(panel, "HoverShowCode");
        Click(panel, "Save");
        t.True(host.Store.PrefsSnapshot().HoverToShowCode, "再点一次 + 保存 = 翻回 true（开关是可逆的）");

        // ---- 列表行尾「上岛」指示灯 ----
        var list = panel.ProbeRect("List");
        var row = new SKRect(list.Left + 4f, list.Top + 4f, list.Right - 4f, list.Top + 4f + RowHeight - 2f);
        var toggle = new SKRect(row.Right - 26f, row.MidY - 11f, row.Right - 4f, row.MidY + 11f);

        t.Eq(panel.ProbeIslandCount, 0, "前置：没有任何记录上岛（走旧行为）");
        t.False(panel.ProbeSelected >= 0, "前置：没有选中行（开关点击不该顺手选中）");

        panel.ProbeClick(toggle.MidX, toggle.MidY);
        t.True(panel.ProbeIsDirty, "点指示灯 = 改了未保存内容");
        t.True(panel.ProbeStatus.Contains("已上岛"), $"状态行说清是哪条、干了什么（实际：{panel.ProbeStatus}）");
        t.Eq(panel.ProbeIslandCount, 1, "★ 副本里记下了这条 ★（等保存落库）");
        t.Eq(host.Store.PrefsSnapshot().IslandAccountIds, "", "同样：没保存前写库的值不变");
        t.Eq(panel.ProbeSelected, -1, "★ 点指示灯**不选中**那一行 ★（两种命中区域挨着，语义必须分开）");

        Click(panel, "Save");
        t.True(host.Store.PrefsSnapshot().IslandAccountIds.Length > 0, "保存后这条真的上岛了");

        // 再点一次 = 下岛（可逆）
        panel.ProbeClick(toggle.MidX, toggle.MidY);
        t.True(panel.ProbeStatus.Contains("已下岛"), $"再点一次走下岛（实际：{panel.ProbeStatus}）");
        Click(panel, "Save");
        t.Eq(host.Store.PrefsSnapshot().IslandAccountIds, "", "保存后回到空队列（旧行为）");

        // 行身其余位置照旧 = 选行（开关不能吃掉选行手势）
        panel.ProbeClick(row.Left + 40f, row.MidY);
        t.True(panel.ProbeSelected >= 0, "点行身仍然 = 选中该行（旧契约不回退）");
    }

    /// <summary>
    /// 按钮宽度必须容得下它自己的文案。
    /// 字号取 <c>WinUi.Button</c> 实际用的那一档（调用方传进去的是 <c>new SKPaint{...}</c>，
    /// 也就是 <c>SKPaint.TextSize</c> 的默认值 12）—— 变号这里就会跟着变，所以写成常量并注明来源。
    /// </summary>
    private const float ButtonTextSize = 12f;

    private static void AssertFits(TestRunner t, SKRect rect, string label, string what)
    {
        using var paint = PluginFonts.TextPaint(ButtonTextSize);
        PluginFonts.Fit(paint, label);
        float textWidth = paint.MeasureText(label);

        t.True(rect.Width >= textWidth + 16f,
            $"{what} 的宽度容得下文案「{label}」（矩形 {rect.Width:0} ≥ 文字 {textWidth:0} + 16 内边距）");
    }

    /// <summary>
    /// 两个矩形是否真的**互相侵占**。边贴边不算重叠 —— 这里要验的是「命中区不互相吞掉」，
    /// 而贴着边的两个矩形在 <c>SKRect.Contains</c> 的语义下并不会误命中对方。
    /// 不直接用 <c>SKRect.IntersectsWith</c>：那套边界取闭/取的语义随版本可能变，
    /// 而「谁包含谁的哪个点」是这里唯一要钉住的事实。
    /// </summary>
    private static bool Overlaps(SKRect a, SKRect b)
        => a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;

    private const string BackupPassphrase = "Backup-Pass-2026";

    private static string ExportPath(string dataDir) => Path.Combine(dataDir, "panel-export.npsbk");

    private static string ImportPath(string dataDir) => ExportPath(dataDir);

    // ====================================================================
    // 驱动工具
    // ====================================================================

    /// <summary>真画一帧（走完整的绘制代码路径）。</summary>
    private static void DrawOnce(ConfigPanel panel, float width = Width, float height = Height)
    {
        var info = new SKImageInfo((int)width, (int)height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.Transparent);
        panel.Draw(surface.Canvas, (int)width, (int)height);
    }

    /// <summary>点某个命名元素的正中心（与真实鼠标走同一条路径：按下 + 抬起）。</summary>
    private static void Click(ConfigPanel panel, string name)
    {
        var rect = panel.ProbeRect(name);
        panel.ProbeClick(rect.MidX, rect.MidY);
    }

    /// <summary>点列表的第 slot 行（坐标算法与面板内部的命中算法一致）。</summary>
    private static void ClickListSlot(ConfigPanel panel, int slot)
    {
        var list = panel.ProbeRect("List");
        panel.ProbeClick(list.Left + 40f, list.Top + 4f + RowHeight * slot + RowHeight / 2f);
    }

    /// <summary>逐字符输入（等价于输入法上屏 / 键盘输入）。</summary>
    private static void Type(ConfigPanel panel, string text)
    {
        foreach (var ch in text) panel.OnChar(ch);
    }
}
