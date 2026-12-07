using System.Reflection;
using System.Text;
using NotchPeninsula.Plugins;
using SkiaSharp;

namespace Nps2FA.SelfTest;

/// <summary>
/// 与宿主同源的集成测试：**加载真正要发出去的那个 dll**，按宿主自己的方式把它跑起来。
///
/// ★ 为什么不能只用「编译期能过」来保证 ★
/// 前面几组（<see cref="TotpTests"/> 等）都在同一个程序集里直接调源码；而宿主看到的是
/// 「把 dll 影子拷贝到临时目录 → <c>LoadFromAssemblyPath</c> → <c>asm.GetTypes()</c> 找
/// <c>INotchPlugin</c> 实现 → <c>Activator.CreateInstance</c> → 调 <c>Initialize</c>」这一整条链。
/// 这条链上的失败方式（类型不可见、没有公开无参构造、依赖解析不到、初始化抛异常）
/// **编译期一个都暴露不出来**，而它们的表现都是宿主里「插件加载失败」一句话。
///
/// 所以这里把那条链照着宿主的实现重放一遍，并且真的让插件干活：
/// <list type="bullet">
///   <item>真的调 <c>MeasureWidth</c> / <c>Draw</c>（画进真正的 Skia 画布），断言**确实画出了像素**；</item>
///   <item>真的模拟「点详情页第 N 行」，断言**验证码进了系统剪贴板**，且值与 RFC 6238 算出来的一致；</item>
///   <item>真的把岛上组件点一下，断言它调了 <c>ToggleDetailPage(自己的 Id)</c>。</item>
/// </list>
///
/// ★ 关于「岛上的文字」为什么要反射 ★
/// 本工程最想抓住的一类错误是「算法算对了、绘制也没崩，但岛上画的是另一条记录」。
/// 要抓它就得读到「岛上到底画了什么字」，而 SkiaSharp 没有给外部留这个口子：
/// <list type="number">
///   <item><c>SKCanvas.DrawText</c> **不是虚方法**（<c>IsVirtual == false</c>），子类覆写拦截不了；</item>
///   <item><c>SKPicture.Serialize()</c> 出来的 SKP **只保留字形、不保留原文**（实测：画了
///         <c>"公司 GitHub"</c> 与 <c>"174012"</c> 之后，序列化字节里既搜不到 UTF-8 也搜不到 UTF-16 的原文）。</item>
/// </list>
/// 因此 <see cref="TwoFactorWidget"/> 刻意把「验证码格该显示什么」抽成单一方法
/// <c>ComposeCodeText</c>，并让 <c>Draw</c> 直接使用它的返回值调 <c>DrawText</c> ——
/// 于是「这里反射读到的」与「岛上画出来的」必定是同一个字符串（见该方法的注释）。
/// 这是**生产代码里真实存在的单一组装点**，不是为测试另开的后门；底下还叠了两层证据：
/// 像素差分（换密钥库就换画面）与像素复原（移开鼠标再移回，逐像素还原）。
///
/// ★ 关于系统剪贴板 ★
/// 剪贴板是**全系统共享的单一资源**。在无交互会话 / 被策略隔离的环境（CI、安全沙箱）里，
/// 它的行为既不可用也不稳定 —— 本机实测：<c>Clipboard.SetText</c> 会成功，
/// 而插件真正调用的 <c>Clipboard.SetDataObject</c> 抛 <c>ExternalException</c>，
/// 且写进去的内容要过一会儿才读得回来。那种环境下硬断言
/// 「点一下之后剪贴板里就是那个码」只会得到**假失败**，而假失败比没有测试更糟 ——
/// 它会训练人忽略红灯。所以这里先探测能力（用插件同款 API，往返多次），再分两条路断言：
/// 可用 → 验真实复制；不可用 → 验「插件如实报告失败、不谎称已复制，并且一定给出反馈」。
/// </summary>
internal static class HostIntegrationTests
{
    /// <summary>宿主里岛内组件的行高（逻辑像素）—— 与宿主 <c>Renderer</c> 的布局一致。</summary>
    private const float IslandWidgetHeight = 29f;

    /// <summary>岛内组件差分渲染用的固定画布宽度（两边用同一个矩形才可比）。</summary>
    private const float IslandProbeWidth = 220f;

    /// <summary>详情页宽度（固定，与内容条数无关）。</summary>
    private const float DetailWidth = 460f;

    /// <summary>本组用例往密钥库里写了几条账户（见 Run 开头写入的那两条）。</summary>
    private const int SeededAccountCount = 2;

    /// <summary>
    /// 详情页高度 —— ★ 已随内容自适应（2026-09-27）★
    ///
    /// 这里**调用生产代码的 <see cref="TwoFactorDetailPage.HeightFor"/> 算出来**，而不是抄一个数字：
    /// 「条数 → 高度」这条关系式一旦被改动，本文件会立刻跟着变，而不是留着一个悄悄失真的期望值。
    /// 它同时还有第二重身份：下面有一条断言是「**分发包 dll** 里那个详情页 MeasureHeight 出来的
    /// 高度等于它」—— 于是它把「源码里的公式」与「真正发出去那份产物」钉在了一起。
    /// </summary>
    private static readonly float DetailHeight = TwoFactorDetailPage.HeightFor(SeededAccountCount);

    /// <summary>详情页列表几何（与 <c>TwoFactorDetailPage</c> 的 <c>ListTop</c> / <c>RowHeight</c> / <c>RowInner</c> 一致）。</summary>
    private const float DetailListTop = 42f;     // HeaderHeight(40) + 2
    private const float DetailRowHeight = 56f;
    private const float DetailRowInset = 4f;
    private const float DetailRowInnerHeight = 48f;

    /// <summary>头部「隐藏验证码」按钮的中心（排布见 <c>TwoFactorDetailPage.DrawHeader</c>）。</summary>
    private const float MaskButtonCenterX = DetailWidth - 14f - 60f - 8f - 86f / 2f;   // = 335
    private const float HeaderButtonCenterY = 20f;

    /// <summary>
    /// 验证码的绘制参数（与 <c>TwoFactorDetailPage.LayoutCode</c> 一致）。
    /// 用户 2026-09-27 之后「点某一行」必须落到**那串数字**上才会复制，
    /// 所以这几条测试需要能算出验证码在哪儿（见 <see cref="CodeCenter"/>）。
    /// </summary>
    private const float DetailCodeSize = 15.5f;
    private const float DetailCodeRightInset = 58f;       // 行内边距 14 + 右侧「剩余秒数 / 已复制」44
    private const float DetailCodeBaselineOffset = 21f;

    /// <summary>拖动静默性检查用的剪贴板哨兵（见「拖动滚动不能顺手复制」一段）。</summary>
    private const string DragSentinel = "Nps2FA.SelfTest.drag.sentinel";

    // ====================================================================
    // 程序集解析
    // ====================================================================
    //
    // ⚠️ 解析钩子【不在本类里】，见 HostResolver.cs —— 这不是洁癖，是被崩出来的一条时序约束：
    // 本类的静态字段初始化器现在会调用生产代码（DetailHeight 用 TwoFactorDetailPage.HeightFor 算），
    // 而那个类型实现了宿主的 IDetailPage。如果 [ModuleInitializer] 也住在本类，
    // 模块级 .cctor 为了「调那个方法」就得先初始化本类 → 本类的静态字段先去解析宿主类型 →
    // 此时解析钩子还没装 → 进程在 Main 之前就崩。搬到 HostResolver（一个宿主类型都不引用）后，
    // 钩子必定先于本类的静态构造装好。详细成因写在该文件里。

    // ====================================================================
    // 主流程
    // ====================================================================

    public static void Run(TestRunner t)
    {
        // 幂等；正常情况下模块初始化器已经装过了
        HostResolver.Install();

        t.Group("打包产物：走宿主那套反射发现流程加载**真实 dll**");

        string? repoRoot = FindRepoRoot();
        if (repoRoot == null)
        {
            t.Info("未找到工程根目录（含 Nps2FA.csproj 的那一级），跳过与宿主同源的加载检查");
            return;
        }

        string distDir = Path.Combine(repoRoot, "dist", "Nps2FA");
        string pluginDll = Path.Combine(distDir, "Nps2FA.dll");
        string pluginJson = Path.Combine(distDir, "plugin.json");
        string? hostOutput = HostResolver.OutputDir();
        string hostDll = hostOutput == null ? "(未找到宿主输出目录)" : Path.Combine(hostOutput, "NotchPeninsula.dll");

        if (hostOutput == null || !File.Exists(hostDll))
        {
            t.Info($"宿主未编译（找不到 {hostDll}），跳过与宿主同源的加载检查");
            return;
        }

        if (!File.Exists(pluginDll))
        {
            t.True(false, $"分发包里有 Nps2FA.dll（期望 {pluginDll}）—— 先跑一次 dotnet build Nps2FA.csproj -c Release");
            return;
        }

        t.True(File.Exists(pluginJson), $"分发包里有 plugin.json（{pluginJson}）");

        string json = File.ReadAllText(pluginJson);
        t.True(json.Contains("Nps2FA.dll"),
            $"plugin.json 指向的入口 dll 与文件名一致（实际内容：{json.Replace("\r", "").Replace("\n", " ").Trim()}）");

        // 宿主把 NotchPeninsula 加载在默认上下文里；这里也必须加载进默认上下文，
        // 否则 INotchPlugin 会有两份不同的类型标识，is / cast 全部失效
        // （宿主自己的 PluginLoadContext 也是靠「已加载的程序集交回默认上下文」这一条来保证类型唯一的）。
        Assembly pluginAssembly;
        try
        {
            pluginAssembly = Assembly.LoadFrom(pluginDll);
        }
        catch (Exception ex)
        {
            t.True(false, $"加载分发包 dll 失败：{ex.GetType().Name} {ex.Message}");
            return;
        }

        // ★ 把时钟钉死 ★（`using var` 的作用域到本方法结束，出异常也会还原）
        //
        // 本组里有好几条「两帧必须逐字节相同」的断言，而详情页每一行都画了「剩余秒数」
        // 和一条按剩余比例伸缩的进度条 —— 两者**每秒都在变**。渲染 460×306 甚至 2000×351
        // 的画布要几十到几百毫秒，只要跨过一个整秒边界两帧就会**合法地**不同 ——
        // 那是假失败（实测：连跑 5 次里失败 1 次，差异落在第 1 行的「剩余秒数」文字上）。
        //
        // ⚠️ 必须**两份都钉**：详情页/岛内组件是从下面这个分发包 dll 里反射实例化出来的，
        // 那个程序集有它自己的一份 <c>Nps2FA.Totp</c> 静态状态；只钉本工程里那份完全不起作用
        // （实测确认过：钉了本工程那份之后断言照样间歇失败）。
        // 详见 Totp.ClockForTesting 的说明。
        using var frozenClock = FreezeClock(pluginAssembly);

        Type[] types;
        try
        {
            types = pluginAssembly.GetTypes();
            t.True(true, $"asm.GetTypes() 成功（共 {types.Length} 个类型）");
        }
        catch (ReflectionTypeLoadException ex)
        {
            t.True(false, "asm.GetTypes() 抛异常（宿主在这里就会判定加载失败）："
                          + string.Join("; ", ex.LoaderExceptions.Select(e => e?.Message)));
            return;
        }

        var pluginTypes = types
            .Where(type => !type.IsAbstract && !type.IsInterface && typeof(INotchPlugin).IsAssignableFrom(type))
            .ToArray();

        t.Eq(pluginTypes.Length, 1, "dll 里有且只有一个 INotchPlugin 实现（宿主只取第一个，多个则行为不可预测）");
        if (pluginTypes.Length != 1) return;

        Type pluginType = pluginTypes[0];
        t.True(pluginType.IsPublic, "插件类型是 public（宿主要跨程序集反射实例化它）");
        t.True(pluginType.GetConstructor(Type.EmptyTypes) != null, "插件类型有公开的无参构造");

        var plugin = (INotchPlugin)Activator.CreateInstance(pluginType)!;
        t.Eq(plugin.Id, "com.nps.twofactor", "插件 Id 稳定（它决定设置项前缀，发布后不可改）");
        t.Eq(plugin.DisplayName, "双因素验证", "插件显示名");
        t.Eq(plugin.Author, "拾光梦", "作者名（为空时宿主会退回读程序集元数据）");
        t.True(plugin.Version.Length > 0 && char.IsDigit(plugin.Version[0]),
            $"版本号来自 csproj 的 <Version>（实际：{plugin.Version}）");

        // ────────────────────────────────────────────────────────────────
        // ★ 版本号守护：csproj 的 <Version> == dll 里编进去的版本 == 兜底常量 ★
        //
        // 发布纪律里**最高频、也最难自己发现**的事故是「只升号不重编译」：
        // 改了 csproj 的号、忘了重新编译 → 市场显示新版本、用户装到手还是旧版本
        // （市场那边看版本号、用户那边跑的是 dll，两者不是一回事）。
        // 把这三者绑在一起，任何一处漂移都会当场变红：
        //   · csproj 与 dll 不一致 → 忘了重编译；
        //   · csproj 与兜底常量不一致 → 升号时漏改了 Nps2FAPlugin.FallbackVersion
        //     （它在读不到程序集元数据时才会用到，漂移会让版本号在那个极端情形下说谎）。
        // ────────────────────────────────────────────────────────────────
        string? versionRoot = FindRepoRoot();
        if (versionRoot is null)
        {
            t.Info("未找到工程根目录，跳过「csproj 版本 == dll 版本」的守护检查");
        }
        else
        {
            string csprojPath = Path.Combine(versionRoot, "Nps2FA.csproj");
            t.True(File.Exists(csprojPath), $"找到版本号真源 {csprojPath}");
            if (File.Exists(csprojPath))
            {
                var match = System.Text.RegularExpressions.Regex.Match(
                    File.ReadAllText(csprojPath), @"<Version>\s*([^<\s]+)\s*</Version>");
                t.True(match.Success, "Nps2FA.csproj 里有 <Version> 节点（版本号唯一真源）");
                if (match.Success)
                {
                    string declared = match.Groups[1].Value;
                    t.Eq(plugin.Version, declared,
                        $"★ 分发包 dll 里编进去的版本 == csproj 的 <Version>（{declared}）★"
                        + " —— 这条盯的是「只升号不重编译」：只改号不重编译时，市场显示新版本而用户装到手还是旧版本");
                    t.Eq(Nps2FAPlugin.FallbackVersion, declared,
                        "★ 兜底常量也与 csproj 一致 ★（它只在读不到程序集元数据时用；漂移会让版本号在那个情形下说谎）");
                }
            }
        }

        // ────────────────────────────────────────────────────────────────
        // 阶段 A：全新用户（没有密钥库）
        // ────────────────────────────────────────────────────────────────
        foreach (string path in UninstallArtifacts())
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch { /* 删不掉就让后面的断言去暴露 */ }
        }

        var emptyHost = new FakePluginHost();
        t.NoThrow(() => plugin.Initialize(emptyHost), "Initialize 不抛异常（抛了在宿主里就等于加载失败）");

        t.Eq(emptyHost.Widgets.Count, 1, "注册了 1 个岛内组件");
        IWidget widget = emptyHost.Widgets[0];
        t.Eq(widget.Id, "com.nps.twofactor.widget", "组件 Id");
        t.True(!string.IsNullOrEmpty(widget.DisplayName), "组件有显示名");
        t.True(widget.DetailPage != null, "组件提供了详情页（左键 / 右键才有东西可开）");
        t.False(widget.AcceptsFileDropWhenCollapsed, "组件不接收文件拖入（往验证码上拖文件没有语义）");

        t.True(emptyHost.Reminders.Count > 0, "空库时主动弹了一条引导提醒（否则用户面对的是一个空壳）");
        t.True(emptyHost.Reminders[0].OnClick != null,
            "提醒可点（点一下就是那个能解决问题的动作，而不是一句死提示）");
        t.True(emptyHost.Reminders[0].Title.Length > 0 && emptyHost.Reminders[0].Body.Length > 0, "提醒有标题与正文");
        t.True(emptyHost.Reminders[0].Duration > TimeSpan.Zero, "提醒有展示时长");

        float emptyWidth = widget.MeasureWidth(IslandWidgetHeight);
        t.True(emptyWidth > 0f, $"空库时组件宽度 = {emptyWidth:0.#} > 0（盾牌图标要看得见）");
        t.NoThrow(() =>
        {
            using var surface = NewSurface(emptyWidth, IslandWidgetHeight);
            widget.Draw(surface.Canvas, new SKRect(0, 0, emptyWidth, IslandWidgetHeight), Frame());
        }, "空库时岛内组件绘制不抛异常");

        t.True(widget.HitTest(4f, 4f, new SKRect(0, 0, emptyWidth, IslandWidgetHeight)).IsHit,
            "组件内部任意一点都算命中（整块可点）");
        t.False(widget.HitTest(-5f, 4f, new SKRect(0, 0, 60f, IslandWidgetHeight)).IsHit,
            "组件矩形之外不命中");

        // ────────────────────────────────────────────────────────────────
        // 阶段 B：有真实密钥库（由本工程按同一种格式写出来，插件原样读）
        // ────────────────────────────────────────────────────────────────
        t.Group("端到端：真的写出一个密钥库 → 插件读它 → 岛上显示 → 点行复制 → 鼠标交互");

        // 两条记录：第一条是 RFC 6238 的官方向量种子，第二条换成完全不同的密钥。
        // 两条是**必须的** —— 只有一条时「选中行」与「第 0 行」恒等，
        // 「点哪一行就是哪一行」和「悬停高亮」这两类接线错误根本无从暴露。
        var github = new TestAccount("公司 GitHub", "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", "GitHub", "alice@example.com");
        var gitlab = new TestAccount("个人 GitLab", "MZXW6YTBOI", "GitLab", "bob@example.com");

        byte[] keyGithub = DecodeSecret(github.Secret);
        byte[] keyGitlab = DecodeSecret(gitlab.Secret);

        // ★ 整段测试共用同一个主密钥 ★
        //   否则「换一份库」会把 2fa.key 也换掉，而已经在内存里加载过旧库的那个实例
        //   之后每次 Commit 都会写出「用旧密钥加密、配新密钥文件」的组合 —— 磁盘状态自相矛盾，
        //   而症状要等到某次重新 Load 才显现（那正是上一轮验证抓到的缺陷 #3 的形态）。
        byte[] masterKey = WriteVault(new[] { github, gitlab });

        var host = new FakePluginHost();
        var ready = (INotchPlugin)Activator.CreateInstance(pluginType)!;
        t.NoThrow(() => ready.Initialize(host), "有密钥库时 Initialize 不抛异常");
        t.Eq(host.Widgets.Count, 1, "仍然只注册 1 个组件");
        t.Eq(host.Reminders.Count, 0, "密钥库处于正常状态时不打扰用户（正常的插件不该在启动时刷存在感）");

        IWidget live = host.Widgets[0];
        IDetailPage detail = live.DetailPage!;

        float width = live.MeasureWidth(IslandWidgetHeight);
        t.True(width > 0f, $"有记录时组件宽度 = {width:0.#}");

        var islandRect = new SKRect(0, 0, width, IslandWidgetHeight);
        t.True(CountOpaquePixels(canvas => live.Draw(canvas, islandRect, Frame()), width, IslandWidgetHeight) > 0,
            "岛内组件**确实画出了像素**（不是一块透明区域）");

        // ---- ★ 岛上显示的到底是哪一条的码 ★ ----
        // 这一条把「算法内核」「记录选择」「内容组装」串起来了：算法单独测对、绘制单独不崩，
        // 但两者接错线（画的是另一条记录 / 画的是别名而不是码）只有端到端才看得出来。
        //
        // ⚠️ 期望值必须在**断言那一刻**重算：这一段要渲染很多帧、还要带 30ms 重试地读写剪贴板，
        //    累计耗时完全可能跨过 30 秒边界；用几秒前算好的常量去比对只会换来「偶发失败」，
        //    而偶发失败最后一定会被人忽略掉。
        string islandCode = IslandCode(live, Totp.NowUnixSeconds());
        string islandDigits = islandCode.Replace(" ", "");

        t.True(IsCurrentCode(islandDigits, keyGithub),
            $"岛上验证码格的内容就是第一条记录当前时间片的验证码（实际 \"{islandCode}\"，此刻正确值应为 {CurrentCode(keyGithub)}）");
        t.Eq(islandDigits.Length, 6, "去掉分组空格后正好 6 位");
        t.Eq(islandCode, IslandDraw.FormatCode(islandDigits, OtpKind.Totp),
            "分组方式走的就是共用的 IslandDraw.FormatCode（3+3）—— 岛上与详情页不会各分一套");
        t.Eq(IslandTitle(live), github.Alias, $"岛上别名格的内容就是这条记录的别名（实际 \"{IslandTitle(live)}\"）");
        t.False(IslandIsMasked(live), "默认不遮码（用户没关岛内显示、也没点过隐藏）");

        // 两条记录在同一时刻的码必须不同，否则下面「点哪一行就是哪一行」根本无从区分。
        // 用**固定时刻**而不是当前时刻：当前时刻下万一撞上（概率约百万分之一）会变成偶发失败。
        const long fixedTime = 1758800000;
        t.NotEq(
            Totp.Compute(keyGithub, OtpAlgorithm.Sha1, OtpKind.Totp, 6, 30, fixedTime),
            Totp.Compute(keyGitlab, OtpAlgorithm.Sha1, OtpKind.Totp, 6, 30, fixedTime),
            "两条记录在固定时刻的验证码不同（测试数据本身要能区分「哪一条」）");

        // ---- 岛上画的东西确实来自密钥库（换库就换脸） ----
        byte[] islandFromVaultA = RenderIsland(live);
        var soloGitLab = new TestAccount("个人 GitLab", gitlab.Secret, gitlab.Issuer, gitlab.Name);
        WriteVault(new[] { soloGitLab }, masterKey);
        var otherHost = new FakePluginHost();
        var otherPlugin = (INotchPlugin)Activator.CreateInstance(pluginType)!;
        t.NoThrow(() => otherPlugin.Initialize(otherHost), "换成另一份密钥库后 Initialize 不抛异常");
        byte[] islandFromVaultB = RenderIsland(otherHost.Widgets[0]);
        t.False(islandFromVaultA.AsSpan().SequenceEqual(islandFromVaultB),
            "换掉密钥库内容（别名与密钥都换）之后岛上画出的像素确实不同 —— 内容真的来自密钥库，不是写死的");
        t.Eq(IslandTitle(otherHost.Widgets[0]), gitlab.Alias, "另一份库读出来的是它自己的别名");
        WriteVault(new[] { github, gitlab }, masterKey);   // ★ 恢复：后面的断言都建立在「库里是那两条」之上

        // ---- 点组件 = 开详情页 ----
        live.OnLeftClick("toggle", 5f, 5f);
        t.True(host.ToggledDetailPages.Contains(live.Id), "左键点组件调用了 ToggleDetailPage(自己的 Id)");
        t.True(host.ToggledDetailPages.TrueForAll(id => id == live.Id), "只切换了自己的详情页（不抢别人的）");

        // ---- 详情页：尺寸、绘制 ----
        t.Eq(detail.MeasureWidth(), DetailWidth, "详情页宽度（固定 460，与条数无关）");
        t.Eq(detail.MeasureHeight(), DetailHeight,
            $"详情页高度 = 按 {SeededAccountCount} 条账户算出的高度（{DetailHeight}）—— "
            + "分发包 dll 里的那个详情页与源码里的公式算出来的是同一个值");
        t.False(detail.HitTest(100f, 70f, new SKRect(0, 0, DetailWidth, DetailHeight)).IsHit,
            "详情页 HitTest 恒不命中（刻意退出宿主的老那套，只走鼠标事件，以免拖动滚动时误触发）");

        var detailRect = new SKRect(0, 0, DetailWidth, DetailHeight);
        t.True(CountOpaquePixels(canvas => detail.Draw(canvas, detailRect, Frame()), DetailWidth, DetailHeight) > 0,
            "详情页**确实画出了像素**");

        // ---- ★ 详情页必须画在**宿主给的那个矩形**里，而不是画布原点 ★ ----
        // 这一条是用户 2026-09-26 报的「点盾牌后详情页没有任何内容」的守门断言。
        //
        // 宿主的详情页分支（Render/Renderer.cs）给的是**窗口绝对坐标**：
        //     var rect = new SKRect(left, 0f, left + currentWidth, currentHeight);
        // 其中 left = islandLeft + leftPluginBlock、islandLeft = (WINDOW_WIDTH − currentWidth) / 2；
        // 而 WINDOW_WIDTH = max(1200, MAX_ISLAND_WIDTH 1920) + 80 = 2000。
        // 于是岛体展开成 460 宽时 left = 770，之后宿主立刻把画布 ClipPath 到岛体圆角路径上。
        // 之前的实现只用了 rect.Width / rect.Height、默认 rect.Left == 0 ——
        // 整页内容被画到岛体左侧 770 像素之外，再被那条 ClipPath 整块剪掉，
        // 表现就是「岛体确实撑成了 460×306、里面一片空白」。
        // 当时验证工程恰好用 new SKRect(0, 0, 460, 306) 渲染，于是缺陷一路漏到了用户手上。
        //
        // ⚠️ 这两个高度是**跟着详情页高度走**的：Renderer.MAX_WINDOW_HEIGHT 的定义就是
        //    max(220, ActiveDetailHeight, …) + 45（见 Renderer.cs）。写死旧值会让
        //    「画在岛体内」这条断言在高度自适应之后自动失真 —— 它会变成在**另一个**窗口高度上
        //    验证一个**不再存在**的布局。
        const float hostWindowWidth = 2000f;                                  // Renderer.WINDOW_WIDTH
        float hostWindowHeight = DetailHeight + 45f;                          // Renderer.MAX_WINDOW_HEIGHT
        float hostIslandLeft = (hostWindowWidth - DetailWidth) / 2f;          // = 770

        var hostRect = new SKRect(hostIslandLeft, 0f, hostIslandLeft + DetailWidth, DetailHeight);

        (int insideRect, int outsideRect) = CountOpaquePixelsAround(
            canvas => detail.Draw(canvas, hostRect, Frame()), hostWindowWidth, hostWindowHeight, hostRect);

        t.True(insideRect > 0,
            $"详情页在**宿主真实矩形**（left={hostIslandLeft}、岛体窗口宽 {hostWindowWidth}）里画出了 {insideRect} 个像素"
            + " —— 内容确实落在岛体内，不会被宿主的 ClipPath 剪掉");
        t.Eq(outsideRect, 0,
            "详情页没有把任何像素画到那个矩形之外（画到外面 = 被岛体圆角路径裁掉 = 用户看到一片空白）");

        // 更强的一条：把那块从整窗画布里裁出来，必须与「标准探针矩形」下的渲染**逐字节相同** ——
        // 证明内容不只是「落在了正确的位置」，而是整幅画面完全一致（连一个抗锯齿像素都没偏）。
        (byte[] hostFrame, int hostStride) = RenderPixelsWithStride(
            canvas => detail.Draw(canvas, hostRect, Frame()), hostWindowWidth, hostWindowHeight);
        byte[] cropped = CropPixels(hostFrame, hostStride,
            (int)hostIslandLeft, 0, (int)DetailWidth, (int)DetailHeight);
        t.BytesEq(cropped, RenderDetail(detail),
            "带偏移的宿主矩形下渲染出的那一块，与标准矩形下的渲染逐字节相同（内容对、位置也对）");

        // ---- ★ 展开动画中途，鼠标坐标也必须换算回设计坐标系 ★ ----
        // rect 在动画期间是插值尺寸（这里取恰好一半 → scale = 0.5），鼠标坐标按同一个 rect 给。
        // 命中判定在设计坐标系里做，所以必须先除以 scale 才找得到那个按钮。
        // 观测手段用「悬停高亮」而不是点按钮：它零副作用，不会动剪贴板、不会开窗口、不会改偏好。
        detail.OnMouseLeave();
        byte[] noHover = RenderDetail(detail);

        var halfRect = new SKRect(hostIslandLeft, 0f,
            hostIslandLeft + DetailWidth / 2f, DetailHeight / 2f);
        DrawOnce(canvas => detail.Draw(canvas, halfRect, Frame()), hostWindowWidth, hostWindowHeight);

        // 目标：设计坐标系里的「隐藏验证码」按钮中心；在 scale = 0.5 的帧里它的详情页内坐标是一半
        detail.OnMouseMove(MaskButtonCenterX / 2f, HeaderButtonCenterY / 2f);
        byte[] halfScaleHover = RenderDetail(detail);

        t.False(noHover.AsSpan().SequenceEqual(halfScaleHover),
            "展开动画中途（rect 只有一半、scale=0.5）把鼠标放在按钮上，按钮仍然亮起 —— "
            + "鼠标坐标被正确换算回了设计坐标系（少了这步换算，面板已经画到 460 宽、点击位置却还按动画初期算）");
        detail.OnMouseLeave();
        t.BytesEq(RenderDetail(detail), noHover, "复位后画面与「从未悬停」逐字节一致");

        // 展开动画期间宿主给的 rect 是插值尺寸 —— 必须也能画（这是最容易崩的一帧）
        t.NoThrow(() => DrawOnce(canvas => detail.Draw(canvas, new SKRect(0, 0, 130f, 34f), Frame()), 130f, 34f),
            "动画中间态（130×34）也能安全绘制");
        t.NoThrow(() => DrawOnce(canvas => detail.Draw(canvas, new SKRect(0, 0, 0f, 0f), Frame()), 8f, 8f),
            "零尺寸矩形不崩（弹簧动画的极端帧）");
        t.NoThrow(() =>
        {
            using var surface = NewSurface(DetailWidth, DetailHeight);
            live.Draw(surface.Canvas, SKRect.Empty, Frame());
        }, "宿主给出空矩形时岛内组件绘制不崩（宿主布局被挤没时会出现）");

        // ---- 鼠标离开岛体：必须复位悬停状态 ----
        // 放在所有剪贴板动作**之前**：这一段用的是逐像素还原的严格断言，
        // 而复制之后行里会显示「已复制」并带 1.5 秒计时，任何随时间变化的字都会让比对失真。
        //
        // ★ 先按**稳态矩形**画一帧再动鼠标 ★
        // 鼠标坐标的换算锚定在「最近一帧用的那个矩形」上 —— 因为宿主给鼠标事件传的就是
        // 「窗口坐标 − 当前矩形左上角」（见 Renderer.DispatchDetailPageMouse*）。
        // 而上面刚画过动画中间态（130×34 → scale≈0.11）与零尺寸帧，映射还停在缩放状态，
        // 此时用稳态坐标去点会算到几千像素之外去。这不是测试在将就，而是还原宿主的真实顺序：
        // 鼠标事件永远紧跟在同一帧的矩形之后派发。
        RenderDetail(detail);

        // ① 头部按钮：悬停只影响这一块，而整页渲染在时钟钉死的条件下是**确定的**
        //   （这一点很关键：详情页每行都画了「剩余秒数」和随时间伸缩的进度条，
        //     不钉时钟的话「逐像素复原」会随机假失败），所以可以做「移开 → 再移回必须逐像素复原」。
        detail.OnMouseMove(MaskButtonCenterX, HeaderButtonCenterY);
        byte[] buttonHovered = RenderDetail(detail);
        detail.OnMouseLeave();
        byte[] afterLeave = RenderDetail(detail);
        t.False(buttonHovered.AsSpan().SequenceEqual(afterLeave),
            "鼠标离开岛体后头部按钮的悬停高亮被复位（渲染像素确实变了）");

        detail.OnMouseMove(MaskButtonCenterX, HeaderButtonCenterY);
        byte[] buttonHoveredAgain = RenderDetail(detail);
        t.True(buttonHovered.AsSpan().SequenceEqual(buttonHoveredAgain),
            "鼠标移回同一位置后画面**逐像素复原** —— 证明上面那处差异确实来自悬停，而不是别的东西在变");

        // ② 列表行：第 1 行此刻是「未选中」的那一行，悬停高亮才有可见效果
        detail.OnMouseMove(200f, RowCenterY(1));
        byte[] rowHovered = RenderDetail(detail);
        detail.OnMouseLeave();
        byte[] rowLeft = RenderDetail(detail);
        t.False(rowHovered.AsSpan().SequenceEqual(rowLeft),
            "鼠标离开岛体后列表行的悬停高亮也被复位（未选中行才看得出来）");

        // ---- 点行 = 复制那一行的验证码 ----
        // 这个测试跑在**用户的真实桌面**上，而它必须真的走一遍系统剪贴板 ——
        // 也就是说会把用户此刻复制着的东西顶掉。先留档（必须在能力探测之前：探测本身也会写剪贴板），
        // 用完放回去。
        //
        // ⚠️ 下面这次探测只用来**提示环境状况**，不再用来决定断言哪条路径：
        // 它只是一瞬间的快照，而本环境的剪贴板可能在一次运行**中途**失效
        // （实测：探测 3 轮全过，真正复制时却被别的程序占住）。
        // 判据已改为「这一次复制实际发生了什么」（见下面两处 copySucceeded）。
        object? savedClipboard = SaveClipboard();
        bool clipboardUsable = ClipboardUsable();
        t.Info(clipboardUsable
            ? "本环境的系统剪贴板此刻可用 → 两条路径（成功 / 如实报告失败）都按实际结果断言"
            : "注意：本环境此刻读不到系统剪贴板（ExternalException，常见于无交互会话 / 安全沙箱）"
              + " → 实际会走「插件如实报告失败，而不是谎称已复制」那条路径");

        try
        {
            int reminderBase = host.Reminders.Count;

            // 点在这串数字上（不是行里随便一处）—— 现在是「只有验证码能点」。
            (float codeX, float codeY) = CodeCenter(0, FormattedCurrentCode(keyGithub));
            ClickDetail(detail, codeX, codeY);
            // 读回会滞后（见 SafeClipboardText 的说明），所以**重试到「像一个 6 位码」为止**；
            // 重试到底还是读不到就返回最后一次读到的内容，让下面的断言如实指出实际是什么。
            string afterClick = ReadClipboardUntil(IsSixDigitCode);
            List<ReminderData> clickReminders = host.Reminders.Skip(reminderBase).ToList();
            t.Info($"点第 1 行之后收到的提醒：{Describe(clickReminders)}");

            // ★ 判据按「这一次复制**实际**发生了什么」选，而不是用运行开始时的那次探测 ★
            // 本环境的剪贴板可能在一次运行**中途**失效（实测：启动时探测 3 轮全过，
            // 真正复制时却被别的程序占住）—— 那一次插件的行为其实**是对的**
            // （它如实说了「剪贴板被其它程序占用，请稍后再试」），
            // 而按旧判据（只看开头那次探测）整组断言会集体假失败，指向一个并不存在的插件问题。
            //
            // 两条路径都验、且都验到位，插件蒙混不过去：
            //   报告成功 → 必须拿得出**外部事实**：系统剪贴板里真的是那个码；
            //   报告失败 → 必须说清是哪一条、为什么失败，且正文里也不许出现「已复制」。
            bool copySucceeded = clickReminders.Any(r => r.Title.Contains("已复制"));
            if (copySucceeded)
            {
                t.True(IsCurrentCode(afterClick, keyGithub),
                    $"点第 1 行后**系统剪贴板里就是那一条的正确 6 位验证码**（实际 \"{afterClick}\"，"
                    + $"此刻正确值应为 {CurrentCode(keyGithub)}）");
                t.Eq(afterClick.Length, 6, "剪贴板里是纯 6 位码（不含分组空格，方便直接粘贴）");
                t.True(afterClick.All(char.IsAsciiDigit), "剪贴板里只有数字");
                t.True(clickReminders.Any(r => r.Title.Contains(github.Alias)),
                    "提醒标题里带上别名，多条记录时能确认复制的是哪一条");
                t.True(clickReminders.Any(r => r.Body.Contains(FormattedCurrentCode(keyGithub))
                                               || r.Body.Contains(FormattedNextCode(keyGithub))),
                    $"提醒正文里带上**分组后**的码，用户能顺便核对剪贴板对不对（实际：{Describe(clickReminders)}）");
            }
            else
            {
                t.Eq(clickReminders.Count, 1, "剪贴板写不进去时，点一行仍然必须给出**恰好一次**反馈（不能静默什么都不说）");
                t.True(clickReminders.Any(r => r.Title.Contains(github.Alias) || r.Body.Contains("剪贴板")),
                    $"反馈里要么说清是哪一条，要么如实说是剪贴板被占用（实际：{Describe(clickReminders)}）");
                t.True(clickReminders.Any(r => r.Body.Contains("剪贴板")),
                    $"失败提醒必须说清是剪贴板的问题 —— 用户才知道该重试，而不是以为插件坏了"
                    + $"（实际：{Describe(clickReminders)}）");
                t.False(clickReminders.Any(r => r.Body.Contains("已复制")),
                    "失败提醒的**正文**里也不出现「已复制」字样（正文同样会展示给用户，只查标题不够）");
                t.True(clickReminders.Any(r => r.Body.Contains("稍后") || r.Body.Contains("重试")),
                    $"失败提醒要给出可执行的下一步（用户才知道该重试，而不是以为插件坏了）"
                    + $"（实际：{Describe(clickReminders)}）");
            }

            // ---- 拖动滚动不能顺手复制 ----
            //
            // ★ 这一段的判据分两层，主次不能颠倒 ★
            // 真正证明「拖动不算点击」的是下面那条**提醒数没变** ——
            // 插件每次复制都会弹提醒，无论成功还是失败（不可用时它会如实说「剪贴板被占用」），
            // 所以「提醒数没变」等价于「根本没有发生复制」，完全不依赖剪贴板能不能读。
            // 而「剪贴板内容没变」只是**冗余确认**，偏偏它是唯一依赖外部状态的判据：
            // 本环境的剪贴板读回会滞后，实测同一次运行里前后两次读可能分别返回空串与一个陈旧值
            // （正是这个现象造成过一条指向插件的假失败）。所以这里先**放进一个已知哨兵**再比 ——
            // 有确定的参照物、且能稳定读回时才做这层比对，读不稳就如实跳过。
            int beforeDrag = host.Reminders.Count;
            bool sentinelPlaced = false;
            try
            {
                System.Windows.Forms.Clipboard.SetDataObject(DragSentinel, true);
                sentinelPlaced = ReadStableClipboardText() == DragSentinel;
            }
            catch
            {
                sentinelPlaced = false;
            }

            // 起点就在验证码上 —— 这样这条断言才有判别力：若「按下 → 拖动」被当成点击，
            // 复制必然发生，而复制必然弹提醒。
            detail.OnMouseDown(codeX, codeY);
            detail.OnMouseMove(codeX, codeY + 40f);   // 超过拖动阈值（6px）
            detail.OnMouseUp(codeX, codeY + 40f);

            string? clipboardAfterDrag = ReadStableClipboardText();
            if (sentinelPlaced && clipboardAfterDrag != null)
            {
                t.Eq(clipboardAfterDrag, DragSentinel, "「按下 → 拖动 → 抬起」不算点击，剪贴板不被写入");
            }
            else
            {
                t.Info("剪贴板在本环境不可用 / 读回不稳，跳过「拖动不写剪贴板」的比对"
                    + " —— 拖动到底有没有触发复制，由下一条「提醒数没变」独立证明");
            }
            t.Eq(host.Reminders.Count, beforeDrag, "拖动也没有弹出复制提醒");

            // ---- 点第 2 行：复制第 2 条的码，岛上跟着切到第 2 条 ----
            // 「岛上显示哪一条」跟着「用户点了哪一行」走，这是插件的既有设计：
            // 一次点击同时完成「复制这条」与「下次打开就显示这条」。
            int beforeSecond = host.Reminders.Count;
            (float codeX1, float codeY1) = CodeCenter(1, FormattedCurrentCode(keyGitlab));
            ClickDetail(detail, codeX1, codeY1);
            string afterSecond = ReadClipboardUntil(IsSixDigitCode);
            List<ReminderData> secondReminders = host.Reminders.Skip(beforeSecond).ToList();

            // 同第一处：按这一次复制**实际**的结果选判据（本环境的剪贴板可能中途失效）。
            if (secondReminders.Any(r => r.Title.Contains("已复制")))
            {
                t.True(IsCurrentCode(afterSecond, keyGitlab),
                    $"点第 2 行复制的是**第 2 条**的验证码（实际 \"{afterSecond}\"，"
                    + $"此刻第 2 条的正确值应为 {CurrentCode(keyGitlab)}）");
                t.True(secondReminders.Any(r => r.Title.Contains(gitlab.Alias)),
                    "第 2 行的提醒标题里是第 2 条的别名（两条记录绝不会认错）");
            }
            else
            {
                t.True(secondReminders.Count >= 1, "点第 2 行也必须给出反馈（不能静默）");
                t.True(secondReminders.Any(r => r.Title.Contains(gitlab.Alias) || r.Body.Contains("剪贴板")),
                    $"复制没成功时同样要说清是哪一条 / 为什么失败（实际：{Describe(secondReminders)}）");
            }

            t.Eq(IslandTitle(live), gitlab.Alias,
                $"点过第 2 行之后，岛上跟着切到第 2 条（实际 \"{IslandTitle(live)}\"）");
            string switched = IslandCode(live, Totp.NowUnixSeconds()).Replace(" ", "");
            t.True(IsCurrentCode(switched, keyGitlab),
                $"岛上验证码也随之切到第 2 条的（实际 \"{switched}\"，此刻第 2 条的正确值应为 {CurrentCode(keyGitlab)}）");
            t.False(IsCurrentCode(switched, keyGithub),
                "切过去的确实是第 2 条而不是仍然停在第 1 条");
        }
        finally
        {
            RestoreClipboard(savedClipboard);
        }

        // ---- 遮码按钮：只改偏好，不动数据 ----
        detail.OnMouseDown(MaskButtonCenterX, HeaderButtonCenterY);
        detail.OnMouseUp(MaskButtonCenterX, HeaderButtonCenterY);
        t.NoThrow(() => DrawOnce(canvas => detail.Draw(canvas, detailRect, Frame()), DetailWidth, DetailHeight),
            "切换遮码后仍能正常绘制");
        t.True(IslandIsMasked(live), "点过「隐藏验证码」之后岛上进入遮码状态");
        string maskedIsland = IslandCode(live, Totp.NowUnixSeconds());
        t.False(maskedIsland.Any(char.IsAsciiDigit),
            $"遮码后岛上验证码格不再含明文数字（实际 \"{maskedIsland}\"）");
        t.Eq(maskedIsland, IslandDraw.MaskCode(OtpKind.Totp),
            "遮码时画的是与原文同形状的遮盖串（长度不泄露信息量之外的东西）");
        t.Eq(IslandTitle(live), gitlab.Alias, "遮码只影响验证码格，别名照常显示（否则不知道这是哪一条）");

        // ---- 重复 Initialize 不该炸（宿主热重载时会重新实例化并初始化）----
        var second = new FakePluginHost();
        t.NoThrow(() => ((INotchPlugin)Activator.CreateInstance(pluginType)!).Initialize(second),
            "重新实例化并 Initialize 不抛异常（对应宿主的热重载）");
        t.Eq(second.Widgets.Count, 1, "热重载后仍然只注册 1 个组件");

        // ---- 配置教程：**分发包里那个 dll 自己就带着教程正文**（用户不必再手动放 md）----
        //
        // ★ 为什么这条必须落在这一组 ★
        // TutorialTests 验的是**源码编进本工程**的那份（internal 直接可见）；
        // 宿主加载的是分发包 dll，走的是反射这条路 —— 两条路能出的错不一样
        // （类型可见性、程序集身份、以及「dist 里那份是不是旧的」）。这里就把
        // 真正发出去的那个程序集扒开看一遍。
        //
        // 这条盯的是用户那句话：「直接把 配置教程.md 写进 dll 变成单文件，
        // 这样也不需要用户手动把 md 放进指定目录下了」。所以要证明两件事：
        //   ① 分发包 dll 里**确实有**教程正文，且与仓库那份逐字相同（不是空资源、不是旧版）；
        //   ② 默认实例取的就是它（Path 空串 = 一个外部文件都不需要）。
        // 另加一条**反优先级**的看守：磁盘上摆一个同名却内容不同的 md，
        // 内置那份必须赢 —— 否则「装了新版插件、看的却是上一版说明」会静默发生。
        //
        // 同时保留「回退路径」的看守（显式 preferEmbedded: false）：万一资源被剥掉，
        // 还能靠 <exe 目录>\plugins\Nps2FA\ 找到那份文档。宿主里也只有这个位置能中：
        // 向上查找够不到「下一层」，影子拷贝又只带 dll/json/pdb/config/xml/txt（不含 .md）。
        // 测试进程的输出目录就是等价的「exe 目录」，所以在这儿搭出那两层即可。
        string hostShapedDir = Path.Combine(AppContext.BaseDirectory, "plugins", "Nps2FA");
        string hostShapedTutorial = Path.Combine(hostShapedDir, "配置教程.md");
        try
        {
            Directory.CreateDirectory(hostShapedDir);
            File.WriteAllText(hostShapedTutorial, "# 宿主布局里的教程（分发包 dll 那条路）\n");

            Type tutorialDocType = pluginAssembly.GetType("Nps2FA.TutorialDoc")
                ?? throw new InvalidOperationException("分发包 dll 里找不到 Nps2FA.TutorialDoc");

            // ── ① 分发包 dll 的内置正文 ──
            var embeddedText = (string?)tutorialDocType.GetMethod("EmbeddedText")!
                .Invoke(null, null);
            t.True(!string.IsNullOrEmpty(embeddedText),
                "★★ 分发包 dll 里带着配置教程正文 ★★ —— 这就是「用户不需要手动放 md」的直接证据");
            t.Eq(tutorialDocType.GetField("EmbeddedResourceName")!.GetRawConstantValue(), "Nps2FA.Docs.Tutorial.md",
                "分发包 dll 里的资源名与源码常量一致（改过 LogicalName 却忘了同步常量的话，这一条会先红）");

            string? tutorialRepoRoot = FindRepoRoot();
            if (tutorialRepoRoot is not null)
            {
                string repoDoc = Path.Combine(tutorialRepoRoot, "配置教程.md");
                t.True(File.Exists(repoDoc), $"仓库里有 配置教程.md（{repoDoc}）");
                t.Eq(embeddedText, File.ReadAllText(repoDoc),
                    "★ 分发包 dll 里的教程与仓库那份**逐字相同** ★"
                    + " —— 这同时排除了「dist 里那份是旧构建产物」和「资源没编进去只能读到空串」");
            }

            // ── ② 默认实例：内容来自内置资源，不需要任何外部文件 ──
            object shippedDoc = Activator.CreateInstance(tutorialDocType)!;
            t.Eq(tutorialDocType.GetProperty("Source")!.GetValue(shippedDoc)!.ToString(), "Embedded",
                "分发包 dll 的默认实例取的是内置资源（宿主里跑的就是这条）");
            t.Eq((string)tutorialDocType.GetProperty("Path")!.GetValue(shippedDoc)!, "",
                "内置那条路没有文件路径 —— 「单文件」就是这个意思");
            t.True((bool)tutorialDocType.GetProperty("Found")!.GetValue(shippedDoc)!,
                "Found 为真（「未找到」那条失败分支不会被走到）");
            string shippedText = (string)tutorialDocType.GetProperty("Text")!.GetValue(shippedDoc)!;
            t.True(shippedText.Contains("双因素验证"),
                "读到的是**本插件的**教程正文，而不是别的什么文档");
            t.False(shippedText.Contains("宿主布局里的教程（分发包 dll 那条路）"),
                "★ 磁盘上那个同名 md 顶不掉内置正文 ★ —— 否则会出现「装了新版插件、看的却是上一版说明」");

            // ---- 扫码添加：分发包 dll 里真的带着解码能力 ----
            // QrTests 那组用的是"直接编进验证工程的那份源码"；这里在**真正要发出去的那个 dll** 上再验一遍
            // （反射调 Nps2FA.QrDecode.Decode，喂一张参考图片，看它能不能解出正确的 otpauth 链接）。
            QrTests.CheckShippedDll(t, pluginAssembly);

            // ── ③ 回退路径：资源缺席时，靠插件常驻位置仍能定位到磁盘文件 ──
            object fallbackDoc = Activator.CreateInstance(tutorialDocType, new object[] { false })!;
            t.Eq((string)tutorialDocType.GetProperty("Path")!.GetValue(fallbackDoc)!, hostShapedTutorial,
                "★ 关掉内置资源后，分发包 dll 仍能在宿主布局下定位到 plugins\\Nps2FA\\配置教程.md ★"
                + " —— 这是「万一资源被剥掉」的兜底（修复前这里会得到空串）");
            t.True((bool)tutorialDocType.GetProperty("Found")!.GetValue(fallbackDoc)!,
                "回退路径也拿到了内容（Found 为真）");
        }
        finally
        {
            try { if (File.Exists(hostShapedTutorial)) File.Delete(hostShapedTutorial); } catch { }
            try
            {
                string pluginsRoot = Path.Combine(AppContext.BaseDirectory, "plugins");
                if (Directory.Exists(hostShapedDir) && Directory.GetFileSystemEntries(hostShapedDir).Length == 0)
                    Directory.Delete(hostShapedDir);
                if (Directory.Exists(pluginsRoot) && Directory.GetFileSystemEntries(pluginsRoot).Length == 0)
                    Directory.Delete(pluginsRoot);
            }
            catch { /* 清不掉无害：它只是本工程输出目录里的空壳 */ }
        }
    }

    // ====================================================================
    // 时钟
    // ====================================================================

    /// <summary>
    /// 把**两份** <c>Nps2FA.Totp</c> 的时钟都钉在当前这一整秒上，返回一个「还原」用的句柄。
    ///
    /// ★ 为什么是两份 ★
    /// 本组的详情页 / 岛内组件是从**分发包里的真 dll** 反射实例化出来的（见类注释），
    /// 那个程序集里有它自己的 <c>Nps2FA.Totp</c> 静态状态 —— 只钉本工程里那一份，
    /// 被测对象照样按真实时间变（实测：钉了本工程那份之后，「两帧逐字节一致」仍然 5 次里失败 1 次，
    /// 差异落在第 1 行的「剩余秒数」文字上）。所以本工程那份（保证「期望值」与之一致）
    /// 与分发包那份（保证「被测对象的渲染」稳定）都要钉。
    ///
    /// 用 <c>using var x = FreezeClock(asm);</c> 的形式调用 —— 作用域到所在方法结束，
    /// **出异常也会还原**，不会把冻结状态漏给后面的用例。
    /// </summary>
    private static IDisposable FreezeClock(Assembly pluginAssembly)
    {
        long frozen = Totp.NowUnixSeconds();

        Func<long>? previousLocal = Totp.ClockForTesting;
        Totp.ClockForTesting = () => frozen;

        // 分发包那份：internal 成员用反射照样进得去（本类本来就靠这条通路驱动真 dll）。
        // 找不到就**明确报错**，而不是静默跳过 —— 静默跳过等于把假失败的隐患留在里面，
        // 而症状（间歇性红）比一条清晰的 MissingMemberException 难查得多。
        PropertyInfo remoteClock = pluginAssembly.GetType("Nps2FA.Totp")
            ?.GetProperty("ClockForTesting", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            ?? throw new MissingMemberException(
                "分发包的 Nps2FA.Totp 上找不到 ClockForTesting（验证工程用的时钟接缝不见了 —— "
                + "没有它，「两帧逐字节一致」这类断言会退化成赌「两次渲染没跨过整秒边界」）");

        object? previousRemote = remoteClock.GetValue(null);
        remoteClock.SetValue(null, (Func<long>)(() => frozen));

        // ★ 守卫自证 ★
        // 「设置成功」不等于「生效」：真正要确认的是**从分发包那个程序集里读出来的时间**已经不动了。
        // 不验这一下的话，守卫可能悄悄失效（比如将来 Totp 改了名或改了实现），
        // 而症状是「断言又变成间歇性红」—— 比在这里直接抛一条清晰的错难查得多。
        MethodInfo? pluginNow = pluginAssembly.GetType("Nps2FA.Totp")
            ?.GetMethod("NowUnixSeconds", BindingFlags.Static | BindingFlags.Public);
        long observed = pluginNow == null ? -1L : (long)pluginNow.Invoke(null, null)!;
        if (observed != frozen)
        {
            throw new InvalidOperationException(
                $"分发包 dll 那一份 Totp 的时钟没被钉住（期望读到 {frozen}，实际读到 {observed}）—— "
                + "没有它，「两帧逐字节一致」这类断言会退化成赌「两次渲染没跨过整秒边界」，"
                + "表现为间歇性假失败。请检查 Totp.ClockForTesting 这个接缝是否还在。");
        }

        return new ClockHandle(previousLocal, remoteClock, previousRemote);
    }

    private sealed class ClockHandle(Func<long>? previousLocal, PropertyInfo remote, object? previousRemote) : IDisposable
    {
        public void Dispose()
        {
            Totp.ClockForTesting = previousLocal;
            remote.SetValue(null, previousRemote);
        }
    }

    // ====================================================================
    // 观测岛内文字（反射到组件自己的单一组装点）
    // ====================================================================

    /// <summary>
    /// 读出岛内组件「此刻验证码格显示的文本」。见类注释：这是 SkiaSharp 之外唯一诚实的观测路径，
    /// 而且读到的就是 <c>Draw</c> 交给 <c>DrawText</c> 的那个字符串。
    /// 取的是旧的单参重载（= 悬浮着、允许明文）；带悬浮参数的观测另有新断言（见 QrTests 之后的组）。
    /// </summary>
    private static string IslandCode(object widget, long nowUnixSeconds)
    {
        MethodInfo method = widget.GetType().GetMethod(
            "ComposeCodeText", BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null, types: new[] { typeof(long) }, modifiers: null)
            ?? throw new MissingMethodException($"{widget.GetType().FullName}.ComposeCodeText(long)（组件接口变了？）");

        object slot = method.Invoke(widget, new object[] { nowUnixSeconds })
            ?? throw new InvalidOperationException("ComposeCodeText 返回了 null");

        PropertyInfo text = slot.GetType().GetProperty("Text")
            ?? throw new MissingMemberException($"{slot.GetType().FullName}.Text");

        return (string?)text.GetValue(slot) ?? "";
    }

    /// <summary>读出岛内组件「此刻别名格显示的文本」（已按最大宽度截断）。</summary>
    private static string IslandTitle(object widget)
    {
        PropertyInfo property = widget.GetType().GetProperty(
            "CurrentTitle", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMemberException($"{widget.GetType().FullName}.CurrentTitle（组件接口变了？）");

        return (string?)property.GetValue(widget) ?? "";
    }

    /// <summary>读出岛内组件「此刻是否处于遮码状态」。</summary>
    private static bool IslandIsMasked(object widget)
    {
        PropertyInfo property = widget.GetType().GetProperty(
            "IsCodeMasked", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMemberException($"{widget.GetType().FullName}.IsCodeMasked（组件接口变了？）");

        return (bool?)property.GetValue(widget) ?? false;
    }

    // ====================================================================
    // 测试数据
    // ====================================================================

    /// <summary>写进测试密钥库的一条记录。</summary>
    private readonly record struct TestAccount(string Alias, string Secret, string Issuer, string Name);

    /// <summary>本插件在数据目录里会产生的东西（集成测试前后要清干净）。</summary>
    private static string[] UninstallArtifacts() => new[]
    {
        PluginPaths.VaultFile,
        PluginPaths.KeyFile,
        PluginPaths.VaultBackupFile,
    };

    /// <summary>把 Base32 密钥解成字节 —— 期望值必须同样从密钥串推出来，否则等于自己给自己发答案。</summary>
    private static byte[] DecodeSecret(string secret)
    {
        if (!Totp.TryDecodeBase32(secret, out byte[] bytes, out string error))
            throw new InvalidOperationException($"测试用的密钥不是合法 Base32：{secret}（{error}）");
        return bytes;
    }

    // ---- 验证码的期望值：**每次调用都重算**，不用几秒前算好的常量 ----
    // 这一段测试要渲染几十帧、还要带 30ms 重试地读写剪贴板，累计耗时完全可能跨过 30 秒边界；
    // 拿旧常量去比对只会换来偶发失败，而偶发失败最后一定会被人忽略掉。

    /// <summary>此刻的 6 位验证码。</summary>
    private static string CurrentCode(byte[] key)
        => Totp.Compute(key, OtpAlgorithm.Sha1, OtpKind.Totp, 6, 30, Totp.NowUnixSeconds());

    /// <summary>下一窗口的 6 位验证码（用于容忍 1 秒级的时钟抖动）。</summary>
    private static string NextCode(byte[] key)
        => Totp.Compute(key, OtpAlgorithm.Sha1, OtpKind.Totp, 6, 30, Totp.NowUnixSeconds() + 1);

    /// <summary>分组后的当前码。</summary>
    private static string FormattedCurrentCode(byte[] key) => IslandDraw.FormatCode(CurrentCode(key), OtpKind.Totp);

    /// <summary>分组后的下一窗口码。</summary>
    private static string FormattedNextCode(byte[] key) => IslandDraw.FormatCode(NextCode(key), OtpKind.Totp);

    /// <summary>
    /// <paramref name="candidate"/> 是不是「此刻或下一秒」的正确验证码。
    /// 插件的 <c>Totp.NowUnixSeconds()</c> 与本测试的调用不是同一次读取，允许 1 秒抖动即可。
    /// </summary>
    private static bool IsCurrentCode(string? candidate, byte[] key)
        => candidate != null && (candidate == CurrentCode(key) || candidate == NextCode(key));

    /// <summary>
    /// 用**同一种容器格式**写出一份真实的密钥库，让插件原样去读；返回使用的主密钥。
    ///
    /// 这一步刻意不在插件的程序集里做（那等于让被测代码自己造测试数据），
    /// 而是用本工程自己那份 <see cref="VaultCrypto"/> / <see cref="DpapiBox"/> 写出来 ——
    /// 于是一次通过同时说明了两件事：格式的定义与实现是对得上的，
    /// 而且**发出去的那份 dll 真的能打开由独立实现写出的文件**。
    /// </summary>
    /// <param name="accounts">要写进去的记录。</param>
    /// <param name="masterKey">复用已有的主密钥；传 null 表示新生成一个。</param>
    private static byte[] WriteVault(IReadOnlyList<TestAccount> accounts, byte[]? masterKey = null)
    {
        masterKey ??= VaultCrypto.RandomBytes(VaultCrypto.KeySize);

        if (!DpapiBox.TryProtect(masterKey, out byte[] wrappedKey, out string protectError))
            throw new InvalidOperationException($"集成测试无法包装主密钥：{protectError}");

        File.WriteAllBytes(PluginPaths.KeyFile, wrappedKey);

        var document = new StringBuilder();
        document.Append("{\"Schema\":1,")
                .Append("\"Prefs\":{\"IslandShowCode\":true,\"MaskCodes\":false,\"NotifyOnCopy\":true,")
                .Append("\"SelectedAccountId\":\"\"},\"Accounts\":[");

        for (int i = 0; i < accounts.Count; i++)
        {
            TestAccount account = accounts[i];
            if (i > 0) document.Append(',');

            document.Append('{')
                    .Append($"\"Id\":\"{Guid.NewGuid():N}\",")
                    .Append($"\"Alias\":{JsonString(account.Alias)},")
                    .Append($"\"Issuer\":{JsonString(account.Issuer)},")
                    .Append($"\"Name\":{JsonString(account.Name)},")
                    .Append($"\"Secret\":\"{account.Secret}\",")
                    .Append("\"Algorithm\":\"Sha1\",\"Kind\":\"Totp\",\"Digits\":6,\"Period\":30,")
                    .Append($"\"CreatedUtc\":{1758800000 + i}")
                    .Append('}');
        }

        document.Append("]}");

        File.WriteAllBytes(PluginPaths.VaultFile,
            VaultCrypto.Seal(Encoding.UTF8.GetBytes(document.ToString()), masterKey, VaultKeyMode.DpapiWrapped, 0));

        return masterKey;
    }

    private static string JsonString(string value)
        => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>把一批提醒压成一行，便于在断言失败信息里直接看到「到底弹了什么」。</summary>
    private static string Describe(IEnumerable<ReminderData> reminders)
    {
        string text = string.Join(" / ", reminders.Select(r => $"「{r.Title}」{r.Body}"));
        return text.Length == 0 ? "(一条都没有)" : text;
    }

    // ====================================================================
    // 系统剪贴板（能力探测 + 快照还原）
    // ====================================================================

    /// <summary>
    /// 探测本进程能不能真的用系统剪贴板。见类注释：不能用的环境里硬断言只会得到假失败。
    ///
    /// ★ 两个细节都是实测踩出来的，不能省 ★
    /// <list type="number">
    ///   <item><b>必须用插件真正调用的那个 API</b>：本机受限环境下
    ///         <c>Clipboard.SetText</c> 会成功、而 <c>Clipboard.SetDataObject</c> 抛
    ///         <c>ExternalException</c> —— 拿前者当证据就会把「不可用」误判成「可用」，
    ///         然后换来一条指向插件的假失败；</item>
    ///   <item><b>必须往返多次</b>：同一个环境下剪贴板的读回还是**滞后**的
    ///         （刚写进去的内容要过一会儿才读得到），单次探测会把这种不稳定当成可用。</item>
    /// </list>
    /// </summary>
    private static bool ClipboardUsable()
    {
        const string marker = "Nps2FA.SelfTest.clipboard.probe";
        const int rounds = 3;

        for (int attempt = 0; attempt < rounds; attempt++)
        {
            try
            {
                System.Windows.Forms.Clipboard.SetDataObject(marker, true);
                if (System.Windows.Forms.Clipboard.GetText() != marker) return false;
            }
            catch
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 尽力保存用户此刻的剪贴板内容（这个测试跑在真实桌面上，不该顺手清掉人家复制着的东西）。
    /// 读不到就返回 null，还原时什么也不做。
    /// </summary>
    private static object? SaveClipboard()
    {
        try { return System.Windows.Forms.Clipboard.GetDataObject(); }
        catch { return null; }
    }

    /// <summary>把 <see cref="SaveClipboard"/> 存下来的内容放回剪贴板；失败不影响验证结论。</summary>
    private static void RestoreClipboard(object? saved)
    {
        if (saved == null) return;
        try { System.Windows.Forms.Clipboard.SetDataObject(saved, true); }
        catch { /* 还原不成功只是「用户剪贴板没恢复」，不该把它算成插件的问题 */ }
    }

    /// <summary>读系统剪贴板文本（它可能被别的程序占着；读到就返回，读不到返回空串）。</summary>
    private static string SafeClipboardText()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                return System.Windows.Forms.Clipboard.ContainsText()
                    ? System.Windows.Forms.Clipboard.GetText() ?? ""
                    : "";
            }
            catch
            {
                Thread.Sleep(30);
            }
        }
        return "";
    }

    /// <summary>
    /// 稳定地读一次剪贴板文本：读到**连续两次相同**才认，读不稳就返回 <c>null</c>。
    ///
    /// ★ 为什么不能只读一次 ★ 本环境的剪贴板读回会**滞后**（见 <see cref="ClipboardUsable"/> 的说明），
    /// 单次读可能拿到空串或一个陈旧值。于是「前后两次读一致」这种断言会拿两个都不可靠的值去比 ——
    /// 实测踩到过一条指向插件的假失败：拖动前后两次读分别返回了 "" 与探针写入的旧标记。
    /// 返回 <c>null</c> 让调用方**跳过**那条比对，而不是把环境的抖动记成插件的错。
    /// </summary>
    private static string? ReadStableClipboardText(int rounds = 8)
    {
        string previous = SafeClipboardText();
        for (int attempt = 0; attempt < rounds; attempt++)
        {
            Thread.Sleep(25);
            string current = SafeClipboardText();
            if (current == previous) return current;
            previous = current;
        }
        return null;
    }

    /// <summary>「看起来就是一个 6 位验证码」—— 不含分组空格，全是数字。</summary>
    private static bool IsSixDigitCode(string text)
        => text.Length == 6 && text.All(char.IsAsciiDigit);

    /// <summary>
    /// 反复读剪贴板直到满足条件（本环境的读回会滞后，一次读不可信）；
    /// 超时后返回**最后一次**读到的内容 —— 让断言如实指出实际是什么，而不是含糊其辞。
    /// </summary>
    private static string ReadClipboardUntil(Func<string, bool> predicate, int attempts = 10)
    {
        string last = "";
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            last = SafeClipboardText();
            if (predicate(last)) return last;
            Thread.Sleep(20);
        }
        return last;
    }

    // ====================================================================
    // 渲染工具
    // ====================================================================

    /// <summary>详情页里第 <paramref name="index"/> 行的纵向中心（几何与 <c>DrawRows</c> 一致）。</summary>
    private static float RowCenterY(int index)
        => DetailListTop + index * DetailRowHeight + DetailRowInset + DetailRowInnerHeight / 2f;

    /// <summary>在某一点按下并**原地**抬起（= 一次点击；含拖动的话就不是点击了）。</summary>
    private static void ClickDetail(IDetailPage page, float x, float y)
    {
        page.OnMouseDown(x, y);
        page.OnMouseUp(x, y);
    }

    /// <summary>
    /// 第 <paramref name="index"/> 行**验证码文字的中心**（设计坐标系）。
    ///
    /// ★ 为什么必须专门算它 ★
    /// 用户 2026-09-27 的反馈之后，详情页里只有「点在验证码那一段上」才会复制，
    /// 点这一行的别处只会「打开详情页」（见 <c>TwoFactorDetailPage</c> 的类注释）。
    /// 若这里还按老写法点 (200, RowCenterY)，测的就成了「点了一个不复制的地方，
    /// 然后断言它复制了」—— 断言会失败，而失败原因与被测行为毫无关系。
    ///
    /// 位置由本文件按字形度量**独立**推出来（行右缘 − 右侧预留 − 半个文字宽），
    /// 不用生产代码的探针：那个探针在分发包那份程序集里，这里跨程序集读不到；
    /// 而「两套算法算出的位置一致」本身就是一条证据（见 <see cref="DetailHitTests"/>）。
    /// </summary>
    private static (float X, float Y) CodeCenter(int index, string display)
    {
        using var paint = PluginFonts.TextPaint(DetailCodeSize);
        PluginFonts.Fit(paint, display);
        float advance = paint.MeasureText(display);

        float right = DetailWidth - 14f - DetailCodeRightInset;
        float top = DetailListTop + index * DetailRowHeight + DetailRowInset;
        return (right - advance / 2f, top + DetailCodeBaselineOffset);
    }

    /// <summary>构造一帧渲染上下文（与宿主给插件的那份形状一致）。</summary>
    private static WidgetFrame Frame() => new(
        new RenderTheme(
            new SKColor(240, 240, 240),   // TextColor
            new SKColor(160, 160, 160),   // SubTextColor
            new SKColor(32, 32, 32),      // BackgroundColor
            1f,                           // GlobalDpi
            12f),                         // NotchBottomRadius
        255,                              // Alpha
        0f,                               // TextOffsetY
        null,                             // Bars
        false);                           // IsHovered

    private static SKSurface NewSurface(float width, float height)
    {
        var info = new SKImageInfo(
            Math.Max(1, (int)Math.Round(width)),
            Math.Max(1, (int)Math.Round(height)),
            SKColorType.Bgra8888, SKAlphaType.Premul);
        return SKSurface.Create(info);
    }

    private static void DrawOnce(Action<SKCanvas> draw, float width, float height)
    {
        using var surface = NewSurface(width, height);
        surface.Canvas.Clear(SKColors.Transparent);
        draw(surface.Canvas);
    }

    /// <summary>把岛内组件画到一个**固定尺寸**的矩形里并取出像素（两个实例才可比）。</summary>
    private static byte[] RenderIsland(IWidget widget)
        => RenderPixels(canvas => widget.Draw(canvas, new SKRect(0, 0, IslandProbeWidth, IslandWidgetHeight), Frame()),
            IslandProbeWidth, IslandWidgetHeight);

    /// <summary>
    /// 把详情页渲染成像素（用于「两帧是否相同」的比对）。
    ///
    /// ★ 这是**标准探针**，用的是 (0, 0) 起的矩形 ★ —— 只适合做「两帧差异」的横向比对，
    /// 不适合证明「宿主给的矩形下也能画对」：宿主给的矩形带着岛体偏移（left ≈ 770）。
    /// 后者由专门的断言覆盖（见 Run 里「详情页必须画在宿主给的那个矩形里」一段）——
    /// 两件事必须分开测，当初正是只测了标准探针才让「内容画到岛体外」的缺陷漏了过去。
    /// </summary>
    private static byte[] RenderDetail(IDetailPage page)
        => RenderPixels(canvas => page.Draw(canvas, new SKRect(0, 0, DetailWidth, DetailHeight), Frame()),
            DetailWidth, DetailHeight);

    /// <summary>渲染一帧并取出像素字节。</summary>
    private static byte[] RenderPixels(Action<SKCanvas> draw, float width, float height)
        => RenderPixelsWithStride(draw, width, height).Bytes;

    /// <summary>
    /// 渲染一帧，连**行跨度**一起给出来。画布尺寸可以大于绘制区域 ——
    /// 这正是宿主的真实形态：「整窗画布 + 岛体 ClipPath」，所以要按行裁剪时不能假定 <c>RowBytes == Width * 4</c>。
    /// </summary>
    private static (byte[] Bytes, int RowBytes) RenderPixelsWithStride(Action<SKCanvas> draw, float width, float height)
    {
        using var surface = NewSurface(width, height);
        surface.Canvas.Clear(SKColors.Transparent);
        draw(surface.Canvas);
        using var image = surface.Snapshot();
        using var bitmap = SKBitmap.FromImage(image);
        return (bitmap.Bytes, bitmap.RowBytes);
    }

    /// <summary>从整幅 BGRA 像素里裁一块（按行拷贝，忽略行尾 padding）。</summary>
    private static byte[] CropPixels(byte[] bgra, int rowBytes, int x, int y, int width, int height)
    {
        var result = new byte[width * height * 4];
        for (int row = 0; row < height; row++)
            Buffer.BlockCopy(bgra, (y + row) * rowBytes + x * 4, result, row * width * 4, width * 4);
        return result;
    }

    /// <summary>数一数画出来有多少个不透明像素 —— 用来断言「确实画了东西」而不是一块全透明。</summary>
    private static int CountOpaquePixels(Action<SKCanvas> draw, float width, float height)
    {
        (int inside, _) = CountOpaquePixelsAround(draw, width, height, new SKRect(0, 0, width, height));
        return inside;
    }

    /// <summary>
    /// 数不透明像素，并**按矩形内外分开统计**。
    ///
    /// 「外面 == 0」这一半才是重点：宿主的画布是整窗大小、内容靠岛体 ClipPath 裁切，
    /// 一旦插件把内容画到矩形之外，用户看到的就是一块空白 —— 而那既不会报错、也不会让任何
    /// 「画了东西没有」的断言失败（画了，只是画在看不见的地方）。所以要专门数外面。
    /// </summary>
    private static (int Inside, int Outside) CountOpaquePixelsAround(
        Action<SKCanvas> draw, float width, float height, SKRect rect)
    {
        using var surface = NewSurface(width, height);
        surface.Canvas.Clear(SKColors.Transparent);
        draw(surface.Canvas);

        using var image = surface.Snapshot();
        using var bitmap = SKBitmap.FromImage(image);

        int inside = 0, outside = 0;
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                if (bitmap.GetPixel(x, y).Alpha <= 0) continue;

                bool inRect = x >= rect.Left && x < rect.Right && y >= rect.Top && y < rect.Bottom;
                if (inRect) inside++;
                else outside++;
            }
        }

        return (inside, outside);
    }

    // ====================================================================
    // 目录定位
    // ====================================================================

    /// <summary>从程序集所在位置向上找到工程根目录（含 Nps2FA.csproj 的那一级）。</summary>
    internal static string? FindRepoRoot() => FindUpward("Nps2FA.csproj");

    /// <summary>从程序集所在位置向上找某一级标志文件。</summary>
    internal static string? FindUpward(string markerFileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, markerFileName))) return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }
}
