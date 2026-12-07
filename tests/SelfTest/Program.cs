using System.Globalization;
using System.Text;
using Nps2FA;

namespace Nps2FA.SelfTest;

/// <summary>
/// 独立验证工程：**不启动宿主、不开真窗口**，把插件里所有「算错了就完蛋」的逻辑逐条跑一遍。
///
/// 覆盖范围（见同名方法的类）：
/// <list type="bullet">
///   <item><see cref="TotpTests"/> —— 验证码内核（RFC 6238 官方向量 + RFC 4648 向量 + 独立重算）；</item>
///   <item><see cref="TotpReferenceTests"/> —— 验证码与**独立参照实现**（另一套写法的 Python 实现）
///         的交叉验证：把真实世界样子的密钥（小写 / 分组 / 带空白）逐条比 8 个时间点，
///         盯的是「用户按平台页面上的样子粘进来能不能算出平台认可的那个码」；</item>
///   <item><see cref="OtpAuthTests"/> —— otpauth:// 链接解析（用户添加密钥最可靠的通路）；</item>
///   <item><see cref="VaultTests"/> —— 加密容器与 DPAPI（「防自行打开」的实证）；</item>
///   <item><see cref="StoreTests"/> —— 存储端到端（真的读写磁盘、导出/导入跨设备往返）；</item>
///   <item><see cref="PanelTests"/> —— 配置面板（真输入框的光标 / 选区 / 复制粘贴剪切 / 保存落盘）；</item>
///   <item><see cref="RenderPipelineTests"/> —— 窗口**合成链路**（窗口底色 → clip → 面板内容）
///         的像素级验证，抓的是「底色被面板抹掉 ⇒ 窗口透明、文字看不见」这类
///         **只看面板本身永远发现不了**的缺陷；</item>
///   <item><see cref="InteractionTests"/> —— 岛内组件的交互契约（左键展开详情页 / 右键打开配置窗口）
///         与详情页的自动收起时长；</item>
///   <item><see cref="DetailHitTests"/> —— 详情页的**命中范围**：只有点验证码才复制，
///         其他位置一律只「打开详情页」；命中矩形由像素差分钉在真实字形上；</item>
///   <item><see cref="DetailSizeTests"/> —— 详情页的**高度随内容自适应**（1 条矮、多条高，
///         超过 7 行改为列表内滚动），以及「条数跨过行数边界时换实例」这条唯一的重测通道；</item>
///   <item><see cref="QrTests"/> —— 「扫码添加」：自写二维码解码器（二值化 → 定位 → 采样 → RS 纠错 → 数据段）
///         对上**外部参考实现**产出的 41 张图片与四类标准表真值，外加两条图片来源与面板按钮的接线；</item>
///   <item><see cref="TutorialTests"/> —— 「配置教程」这条链路：文档定位 → Markdown 编译成完整 HTML →
///         两份文件落盘 → 面板按钮的几何与命中（真的会打开浏览器的那一步刻意不测，见该类注释）；</item>
///   <item><see cref="HostIntegrationTests"/> —— 按宿主的反射发现流程加载**真正要发出去的那个 dll**，
///         端到端验一遍（含「岛上显示的是哪一条的码」「点验证码进系统剪贴板」
///         以及「详情页必须画在宿主给的那个矩形里」）；</item>
///   <item><see cref="WindowProbeTests"/> —— 真实开窗探针（**默认不跑**，会闪窗口，见下）。</item>
/// </list>
///
/// 用法：<c>dotnet run --project tests/SelfTest -c Release</c>
/// 退出码 0 = 全部通过，1 = 有失败（可直接接进任何 CI）。
///
/// 可选开关（都排在 <c>--</c> 之后）：
/// <list type="bullet">
///   <item><c>--system-encoding</c> —— 输出改用系统 OEM 代码页（被 MSBuild 的 Exec 接住时才需要，见 Main 里的说明）；</item>
///   <item><c>--window-probe</c> —— 额外跑真实开窗探针：真的把配置窗口建出来再关掉，
///         用来证明「配置窗口本身开得起来」。会在屏幕上闪一下，所以默认关闭；</item>
///   <item><c>--export-tutorial</c> —— **只**走一遍「配置教程 → 落盘 → 编译 HTML」就退出（不跑任何用例、
///         不动浏览器），并把两份产物的路径打出来。想人工核对渲染效果时用，见 <see cref="ExportTutorial"/>。</item>
/// </list>
/// </summary>
internal static class Program
{
    /// <summary>
    /// ★ 必须是 STA ★ <see cref="HostIntegrationTests"/> 要断言「点一行之后**系统剪贴板**里
    /// 就是那个验证码」—— 而 <c>System.Windows.Forms.Clipboard</c> 只允许在 STA 线程上访问，
    /// 不是 STA 会抛 <see cref="ThreadStateException"/>（宿主本身是 <c>[STAThread]</c>，
    /// 所以这里也必须与宿主一致，否则测的就不是真实运行条件了）。
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        // ── 输出编码 ────────────────────────────────────────────────────
        // 默认写 UTF-8：终端、管道、CI 日志都按 UTF-8 接住，中文才是对的。
        //
        // 但 MSBuild 的 <c>Exec</c> 任务**没有** StandardOutputEncoding 参数（实测 MSB4064），
        // 它按 **OEM 代码页**解码子进程输出 —— 本机实测：控制台本身是 UTF-8(65001)，
        // 而 Exec 收到的是按 936 解出来的乱码（「全部通过」→「鍏ㄩ儴閫氳繃」）。
        // 那种情况下继续写 UTF-8，满屏中文全成乱码，而**失败信息恰好全是中文**，等于白跑一趟。
        // 所以构建目标会带上 --system-encoding，让本程序改用 OEM 代码页与之对齐。
        //
        // 即便如此仍不敢只靠它：编码对齐依赖「父进程按哪个代码页解码」这个外部事实，
        // 换台机器就可能变。所以最后还会打一行**纯 ASCII** 的结论（见 Report 之后），
        // 失败详情则另写一份 UTF-8 报告文件 —— 中文再乱码也不影响判断通过与失败。
        bool systemEncoding = args.Contains("--system-encoding", StringComparer.OrdinalIgnoreCase);

        // 真实开窗探针（默认关）：会在屏幕上闪出配置窗口，并且要求当前会话有桌面。
        // 默认套件的原则是「不启动宿主、不开真窗口」，所以它必须显式打开。
        bool windowProbe = args.Contains("--window-probe", StringComparer.OrdinalIgnoreCase);
        try
        {
            if (systemEncoding)
            {
                System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
                Console.OutputEncoding = System.Text.Encoding.GetEncoding(
                    CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
            }
            else
            {
                Console.OutputEncoding = Encoding.UTF8;
            }
        }
        catch
        {
            // 设不了编码就退回运行时默认。这是纯显示问题，绝不该让整套验证跑不起来。
        }

        // 只导出教程就退出：**放在设置数据目录之前**，因为它不碰密钥库，
        // 也没有理由借用那套「隔离到临时目录」的机制（那条是给下面会删数据/篡改数据的用例用的）。
        if (args.Contains("--export-tutorial", StringComparer.OrdinalIgnoreCase))
            return ExportTutorial();

        // 只把二维码参考用例解一遍并逐张打印（不跑任何断言、不碰密钥库）。
        // 开发解码器时用：改一处算法就能立刻看到"哪些用例好了、哪些还不行、卡在哪一步"。
        if (args.Contains("--qr-cases", StringComparer.OrdinalIgnoreCase))
            return QrCaseProbe();

        // ────────────────────────────────────────────────────────────────
        // ★ 第一件事：把数据目录指到一个临时目录 ★
        //
        // 必须在**任何**代码碰到 PluginPaths 之前做完（它的解析结果在进程内只算一次）。
        // 这一步是整套验证的安全底线：下面会反复执行「保存 → 篡改 → 恢复备份 → 删除密钥」，
        // 一旦指错目录，被删掉的会是用户真实的 2FA 密钥库 —— 那是一次运行就毁掉全部账号的动作。
        // ────────────────────────────────────────────────────────────────
        string dataDir = Path.Combine(Path.GetTempPath(),
            "Nps2FA.SelfTest." + Guid.NewGuid().ToString("N")[..10]);

        Environment.SetEnvironmentVariable(PluginPaths.DataDirEnvVar, dataDir);

        Console.WriteLine("Nps2FA 独立验证");
        Console.WriteLine($"临时数据目录：{dataDir}");
        Console.WriteLine($"能否被 PluginPaths 正确接管：{PluginPaths.Folder}");
        Console.WriteLine($"数据位置说明：{PluginPaths.DescribeLocation()}");

        var runner = new TestRunner();
        bool isolated = PluginPaths.Folder.Equals(dataDir, StringComparison.OrdinalIgnoreCase);

        runner.Group("安全前提：验证过程必须与用户的真实数据完全隔离");
        runner.True(isolated,
            "数据目录已被环境变量接管到临时目录（否则下面的删除/篡改动作会动到用户的真实密钥库）");
        runner.True(dataDir.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase),
            "临时目录位于系统的 temp 下");

        if (!isolated)
        {
            // 隔离失败就**什么都不跑** —— 宁可少验一轮，也不能拿用户的数据冒险。
            Console.WriteLine();
            Console.WriteLine("× 数据目录隔离失败，已中止全部验证（绝不拿用户的真实密钥库冒险）。");
            Console.WriteLine(VerdictLine(runner));
            Console.WriteLine($"       失败详情（UTF-8 报告）：{WriteFailureReport(runner)}");
            return 1;
        }

        try
        {
            TotpTests.Run(runner);
            OtpAuthTests.Run(runner);

            // 紧跟在自家向量之后：换一**套写法完全不同的实现**算同一批答案。
            // 「自家测试全绿」只证明自洽，这一组才回答用户那句「验证码输入进 GitHub 并没有成功」。
            TotpReferenceTests.Run(runner);

            VaultTests.Run(runner);
            StoreTests.Run(runner, dataDir);
            PanelTests.Run(runner, dataDir);

            // 窗口合成链路：把「窗口底色 + clip + 面板内容」三层按真窗口的顺序叠一遍，
            // 用像素断言钉住「底色有没有被面板抹掉」。放在 PanelTests 之后 ——
            // 它复用的正是后者那份「面板画得对不对」的前提。
            RenderPipelineTests.Run(runner);

            // 交互契约：纯逻辑 + 测试替身，不碰磁盘、不开窗口。
            // 放在集成测试之前 —— 它失败时（例如「右键没接到打开配置」）能立刻读出来，
            // 而不是被后面那一大段端到端噪声淹没。
            InteractionTests.Run(runner);

            // 详情页命中范围：测的是本工程自己那份 TwoFactorDetailPage（要用它的 internal 探针），
            // 覆盖「只有验证码能复制」这条用户 2026-09-27 明确要求的新契约。
            DetailHitTests.Run(runner);

            // 详情页高度自适应：同一份 TwoFactorDetailPage，覆盖用户 2026-09-27 的另一条要求
            // 「高度随内容多少自适应」。放在命中范围之后 —— 它复用的正是同一套行几何。
            DetailSizeTests.Run(runner);

            // 配置教程这条链路：文档定位 / Markdown → HTML / 落盘 / 面板按钮。
            // 纯逻辑 + 文件读写，不弹浏览器（见 TutorialTests 类注释里「不验什么」那段）。
            TutorialTests.Run(runner);

            // 扫码添加这条链路（用户 2026-09-29 要求）：自写解码器 + 两条图片来源 + 面板接线。
            // 判别力来自一份外部参考实现（Python qrcode 库）产出的 41 张图片与四类标准表真值，
            // 而不是"自己编码自己解码"的自洽 —— 见 QrTests 的类注释。
            QrTests.Run(runner);

            // 岛上显示三件套（用户 2026-10-05）：上岛轮播、悬浮才显示、收起态点码复制。
            // 轮播与悬浮对 ComposeCodeText 传确定时刻逐窗口断言；复制那组把组件真的画一帧再扫命中区。
            IslandDisplayTests.Run(runner);

            // 生命周期与系统残留清理（宿主 API 2026-10-17 新增 RegisterUninstallAction）：
            // 组件停用关窗 + 真正卸载时删临时产物（密钥库保留）。
            LifecycleTests.Run(runner);

            // 放在最后：它会加载 dist 里那个真正的 dll，并往数据目录里写真实密钥库；
            // 前面的用例都以「干净的临时目录」为前提，所以这组必须最后跑。
            HostIntegrationTests.Run(runner);

            // 可选：真实开窗探针。会在屏幕上真的闪一下窗口，所以默认不跑，
            // 只有显式传一个开关时才执行（见 WindowProbeTests 的类注释）。
            if (windowProbe) WindowProbeTests.Run(runner);
        }
        catch (Exception ex)
        {
            // 抛出来的异常本身就是一条失败（且比任何断言都严重：说明某条路径根本没有兜住）。
            // 记进 runner 而不是直接 return，这样列表末尾的失败统计与报告文件里都有它。
            runner.Crash("验证过程中抛出未处理的异常（某条路径根本没兜住）", ex);
            Console.WriteLine();
            Console.WriteLine(ex.ToString());
        }
        finally
        {
            TryCleanup(dataDir);
        }

        int exitCode = runner.Report();
        Console.WriteLine(VerdictLine(runner));
        if (runner.Failed > 0) Console.WriteLine($"       失败详情（UTF-8 报告）：{WriteFailureReport(runner)}");
        else Console.WriteLine($"（临时数据目录已清理：{dataDir}）");
        return exitCode;
    }

    /// <summary>
    /// 只在命令行里跑二维码参考用例（<c>--qr-cases</c>），逐张打印「解得开没有 / 卡在哪一步」。
    ///
    /// ★ 为什么需要一个"只跑这一段"的开关 ★
    /// 解码器有九个阶段，失败时的**报错点**往往不在真正出错的那一步
    /// （例如采样偏了，报出来的是"纠错失败"）。开发时需要在十几秒内看到
    /// 「这批用例里哪几张好、哪几张坏、坏的那张走到哪一步断了」，而不是等整套 3800 多条断言跑完。
    /// 它不是断言（不参与 CI 判定），只是调试用的输入输出台。
    /// </summary>
    private static int QrCaseProbe()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "data", "qr");
        string cases = Path.Combine(dir, "cases.jsonl");
        if (!File.Exists(cases))
        {
            Console.WriteLine($"× 找不到用例清单：{cases}");
            return 1;
        }

        Console.WriteLine($"二维码参考用例（--qr-cases）");
        Console.WriteLine($"用例目录：{dir}");

        // 真值矩阵（用来把"采样错了多少个模块"单独量化出来）
        var truth = new Dictionary<string, bool[,]>(StringComparer.Ordinal);
        string matrixFile = Path.Combine(dir, "matrices.txt");
        if (File.Exists(matrixFile))
        {
            string? curId = null;
            int curSize = 0, row = 0;
            bool[,]? cur = null;

            foreach (string raw in File.ReadAllLines(matrixFile))
            {
                if (raw.Length == 0 || raw[0] == '#') continue;

                var head = raw.Split('\t');
                if (head.Length == 3 && int.TryParse(head[2], out int sz))
                {
                    curId = head[0]; curSize = sz; row = 0; cur = new bool[sz, sz];
                    continue;
                }

                if (cur is null || curId is null || row >= curSize) continue;
                if (raw.Length < curSize) continue;
                for (int c = 0; c < curSize; c++) cur[row, c] = raw[c] == '1';
                if (++row >= curSize) truth[curId] = cur;
            }
        }

        // 功能图形占位表自检：数据模块数必须恰好等于 8×总码字数（与图片无关，纯表的一致性）。
        //
        // ★ 为什么这条必须存在 ★
        // 少标一个功能模块 ⇒ 读码时多读一个比特 ⇒ 后面所有码字整体移位，纠错必然失败。
        // 而它的现象与"采样错了"一模一样。这条断言把"表不对"从图片用例里彻底剥离出来。
        // 另外还把整张表导出成文本，供 data/qr/diff_function_mask.py 与参考实现逐格比对。
        var maskDump = new System.Text.StringBuilder();
        Console.WriteLine();
        Console.WriteLine("版本  尺寸  数据模块  应用比特  剩余位  差");
        for (int v = 1; v <= 40; v++)
        {
            int size = v * 4 + 17;
            var fm = QrTables.FunctionMask(v);
            int func = 0;
            for (int r = 0; r < size; r++)
                for (int c = 0; c < size; c++)
                    if (fm[r, c]) func++;
            int data = size * size - func;

            var cell = QrEccTable.Get(v, 1)!;
            var cv = cell.Value;
            int total = cv.Count1 * cv.DataWords1 + cv.Count2 * cv.DataWords2 + (cv.Count1 + cv.Count2) * cv.EcCodewords;
            int rem = QrTables.RemainderBits(v);
            int need = total * 8 + rem;
            if (data != need || v <= 3 || v >= 38)
                Console.WriteLine($"  v{v,-3} {size,-5} {data,-9} {total * 8,-9} {rem,-7} {data - need:+#;-#;0}");

            maskDump.Append('V').Append(v).Append('\n');
            for (int r = 0; r < size; r++)
            {
                for (int c = 0; c < size; c++) maskDump.Append(fm[r, c] ? '1' : '0');
                maskDump.Append('\n');
            }
        }
        string maskPath = Path.Combine(Path.GetTempPath(), "Nps2FA.qr.functionmask.txt");
        try { File.WriteAllText(maskPath, maskDump.ToString()); Console.WriteLine($"功能图形占位表已导出：{maskPath}"); }
        catch { }
        Console.WriteLine();

        int ok = 0, bad = 0;
        var failed = new List<string>();
        var sampling = new List<(string Id, int Diff)>();

        foreach (string line in File.ReadAllLines(cases))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = System.Text.Json.JsonDocument.Parse(line);
            var root = doc.RootElement;
            string id = root.GetProperty("id").GetString() ?? "?";
            string file = root.GetProperty("file").GetString() ?? "?";
            string expect = root.GetProperty("text").GetString() ?? "";
            int version = root.GetProperty("version").GetInt32();

            string path = Path.Combine(dir, file);
            string? got;
            string how;

            try
            {
                var img = QrImage.FromFile(path, out string readError);
                if (img is null) { got = null; how = "读图失败：" + readError; }
                else
                {
                    var grid = QrDecode.SampleMatrix(img, out string sampleHow);
                    if (grid is null) { got = null; how = "定位/采样：" + sampleHow; }
                    else
                    {
                        got = QrDecode.Decode(img, out string decodeWhy);
                        how = decodeWhy.Length > 0 ? decodeWhy : sampleHow;
                    }
                }
            }
            catch (Exception ex)
            {
                got = null;
                how = "异常：" + ex.Message;
            }

            bool pass = got == expect;
            int gridDiff = -1;

            // 顺带量化采样质量：与真值矩阵比有多少格不同（-1 = 该用例没有真值矩阵）
            if (truth.TryGetValue(id, out var mt))
            {
                var img = QrImage.FromFile(path, out _);
                var grid = img is null ? null : QrDecode.SampleMatrix(img, out _);
                if (grid is not null && grid.GetLength(0) == mt.GetLength(0))
                {
                    gridDiff = 0;
                    for (int r = 0; r < mt.GetLength(0); r++)
                        for (int c = 0; c < mt.GetLength(1); c++)
                            if (grid[r, c] != mt[r, c]) gridDiff++;
                }
            }

            if (!pass && bad < 2)
            {
                var diagImg = QrImage.FromFile(path, out _);
                if (diagImg is not null) Console.WriteLine($"   [诊断 {id}] " + QrDecode.Diagnose(diagImg));
            }

            if (pass) ok++;
            else
            {
                bad++;
                failed.Add(id);
                string gotShow = got is null ? "（解不出）" : got.Length > 48 ? got[..48] + "…" : got;
                string expShow = expect.Length > 48 ? expect[..48] + "…" : expect;
                Console.WriteLine($"× {id,-14} v{version,-2} 采样差 {gridDiff,3} 格 期望「{expShow}」 实际「{gotShow}」 ← {how}");
            }
            sampling.Add((id, gridDiff));
            _ = version;
        }

        Console.WriteLine();
        Console.WriteLine("采样与真值矩阵不符的用例（0 = 完全一致）：");
        foreach (var (id, diff) in sampling)
            if (diff != 0) Console.WriteLine($"  {id,-14} 差 {diff} 格");
        if (sampling.TrueForAll(x => x.Diff == 0)) Console.WriteLine("  （全部逐位一致）");

        Console.WriteLine();
        Console.WriteLine($"通过 {ok} / 失败 {bad}");
        Console.WriteLine(bad == 0 ? "[QR] OK" : "[QR] FAILED " + string.Join(" ", failed));
        return bad == 0 ? 0 : 1;
    }

    /// <summary>
    /// 只跑「配置教程 → 落盘 → 编译 HTML」这一段并把产物路径打出来（<c>--export-tutorial</c>）。
    ///
    /// ★ 为什么不把它做成一套断言 ★
    /// 插件走的是「定位文档 → 落盘 → 编译 → **唤起浏览器**」，其中唤起浏览器那一步
    /// 在自动化里既没法断言、也不该反复触发（每跑一次用例就弹一个窗口）。
    /// 那一步的行为由 <c>TutorialTests</c> 用「不打开时是否如实报告失败」间接钉住；
    /// 而「渲染出来的排版到底对不对」是**要人眼看**的，这里给出与插件**完全同一条链路**
    /// （同一个 <c>TutorialHtmlExporter.Export(TutorialDoc, bool)</c>）的产物路径，
    /// 打开那个 HTML 就等于看到用户点「配置教程」之后浏览器里出现的东西。
    ///
    /// 刻意传 <c>openBrowser: false</c>：这是命令行工具，不该有「跑一下命令就弹出浏览器」的副作用。
    /// </summary>
    private static int ExportTutorial()
    {
        var doc = new TutorialDoc();
        TutorialHtmlExporter.Result result = TutorialHtmlExporter.Export(doc, openBrowser: false);

        Console.WriteLine("配置教程导出（--export-tutorial）");
        Console.WriteLine($"源文档：{(doc.Found ? doc.Path : "（未找到：已按程序集目录逐级向上找 配置教程.md）")}");

        if (!doc.Found)
        {
            Console.WriteLine($"× {result.Describe()}");
            Console.WriteLine("[EXPORT] FAILED");
            return 1;
        }

        bool wroteBoth = File.Exists(result.MarkdownPath) && File.Exists(result.HtmlPath);
        Console.WriteLine($"Markdown 产物：{result.MarkdownPath}");
        Console.WriteLine($"HTML 产物：{result.HtmlPath}");
        Console.WriteLine($"HTML 大小：{(File.Exists(result.HtmlPath) ? new FileInfo(result.HtmlPath).Length.ToString() : "?")} 字节");
        Console.WriteLine($"浏览器：{(result.Opened ? "已唤起" : "未唤起（本开关刻意不动浏览器）")}");
        Console.WriteLine(wroteBoth ? "[EXPORT] OK" : $"[EXPORT] FAILED（产物没落盘：{result.Describe()}）");
        return wroteBoth ? 0 : 1;
    }

    /// <summary>
    /// 一行**纯 ASCII** 的结论。★ 为什么中文报告之外还要有它 ★
    /// 控制台上中文能不能正常显示，取决于「读取方按哪个代码页解码」这个外部事实 ——
    /// 被 MSBuild 的 <c>Exec</c> 捕获时就可能整片乱码（实测就是这样）。
    /// 结论行写成纯 ASCII 后，无论谁接住、按哪个代码页解码，**通过与失败都绝不会看错**。
    /// </summary>
    private static string VerdictLine(TestRunner runner)
        => runner.Failed == 0
            ? $"[SELFTEST] PASSED assertions={runner.Passed}"
            : $"[SELFTEST] FAILED failures={runner.Failed} passed={runner.Passed}";

    /// <summary>
    /// 把失败清单另写一份 UTF-8 报告文件，返回它的路径。
    ///
    /// 与 <see cref="VerdictLine"/> 同一个理由：报告里的中文**恰恰是最关键的信息**
    /// （「期望什么 / 实际什么」），一旦因为代码页不对变成乱码就等于没有信息。
    /// 写成文件则与任何代码页无关，用记事本打开就能读。
    /// </summary>
    private static string WriteFailureReport(TestRunner runner)
    {
        string path = Path.Combine(Path.GetTempPath(), "Nps2FA.SelfTest.failures.txt");
        try
        {
            var text = new StringBuilder();
            text.AppendLine($"Nps2FA 独立验证 —— 失败清单（{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}）");
            text.AppendLine($"失败 {runner.Failed} 项 / 通过 {runner.Passed} 项");
            text.AppendLine();

            foreach (string failure in runner.Failures)
                text.AppendLine("• " + failure).AppendLine();

            File.WriteAllText(path, text.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            return path;
        }
        catch (Exception ex)
        {
            return $"(报告写不出来：{ex.Message})";
        }
    }

    /// <summary>
    /// 清理临时目录。删不掉也不算失败（文件可能被别的东西占着），只是留个话给使用者。
    /// 取消环境变量是必须的：本进程内的其它代码若之后再解析 PluginPaths，会重新走自动探测。
    /// </summary>
    private static void TryCleanup(string dataDir)
    {
        try
        {
            Environment.SetEnvironmentVariable(PluginPaths.DataDirEnvVar, null);
        }
        catch
        {
            // 清不掉环境变量也无所谓，进程马上就要结束了
        }

        try
        {
            if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"（临时目录未能删除：{dataDir} —— {ex.Message}）");
        }
    }
}
