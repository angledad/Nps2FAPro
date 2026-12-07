namespace Nps2FA.SelfTest;

/// <summary>
/// 插件生命周期与系统残留清理（宿主 API 2026-10-17 新增 <c>RegisterUninstallAction</c>）。
///
/// ── 为什么要专门一组 ────────────────────────────────────────────────────
/// 「插件关了但东西还留着」是最难被用户说清、也最难在上线后被发现的缺陷：
/// 配置窗口是自建 HWND（宿主完全不知道它存在）、教程导出文件在 <c>%TEMP%</c> 里
/// （用户不会去翻）、抓屏的 GDI 对象（进程句柄表里看不见）。
/// 这些都不是「功能不对」，而是「功能对了但留下了垃圾」——只能靠断言盯住。
///
/// ── 两条清理通道、两个时机（这是本组的核心）──────────────────────────────
/// <list type="bullet">
///   <item><b>禁用 / 重载 / 卸载</b>：宿主逐个调用已注册组件的 <c>OnDeactivate</c> →
///         关掉配置窗口（否则屏幕上留一个幽灵窗口，直到宿主进程退出）；</item>
///   <item><b>只有真正卸载</b>：宿主执行 <c>RegisterUninstallAction</c> 登记的动作 →
///         关窗 + 删 <c>%TEMP%\Nps2FA\</c> 里的教程副本。</item>
/// </list>
/// 无论哪条，**密钥库与密钥都不在清理范围**：那是用户资产，卸载重装后应该还在。
/// 本组专门有一条断言盯着「清理之后 vault 还在」。
/// </summary>
internal static class LifecycleTests
{
    public static void Run(TestRunner t)
    {
        t.Group("生命周期：插件关闭时的系统残留清理（宿主 API 2026-10-17）");

        // ====================================================================
        // ① 组件停用 = 关闭自建窗口（禁用 / 重载 / 卸载都会走到）
        // ====================================================================
        var widgetOwner = new FakeTwoFactorHost();
        var widget = new TwoFactorWidget(widgetOwner);

        t.Eq(widgetOwner.CloseTransientUiCalls, 0, "还没停用时不该关窗");
        widget.OnDeactivate();
        t.Eq(widgetOwner.CloseTransientUiCalls, 1,
            "★ 组件 OnDeactivate 关掉自建窗口 ★ —— 宿主不知道这个 HWND，不关就是幽灵窗口");
        widget.OnDeactivate();
        t.Eq(widgetOwner.CloseTransientUiCalls, 2,
            "重复停用也只是再调一次（幂等由实现保证，不能抛）");

        // ====================================================================
        // ② Initialize 把清理动作登记给宿主（真正卸载时执行）
        // ====================================================================
        var host = new FakePluginHost();
        var plugin = new Nps2FAPlugin();
        t.NoThrow(() => plugin.Initialize(host), "插件初始化成功");

        t.Eq(host.UninstallActionRegistrations, 1,
            "★ 初始化时恰好登记了一个「卸载前操作」★（不是零：卸载会留垃圾；不是多个：重复注册会互相覆盖）");
        t.True(host.UninstallAction is not null, "登记的动作可以被宿主取到并执行");
        t.Eq(host.Widgets.Count, 1, "组件照常注册（清理登记不挤占任何既有流程）");

        // ====================================================================
        // ③ 执行卸载清理：临时产物没了、用户资产还在
        // ====================================================================
        string exportDir = TutorialHtmlExporter.OutputDirectory();
        t.True(exportDir.Length > 0, $"能定位到导出目录（{exportDir}）");

        if (exportDir.Length > 0)
        {
            Directory.CreateDirectory(exportDir);
            string sentinel = Path.Combine(exportDir, "lifecycle-selftest.txt");
            File.WriteAllText(sentinel, "这条文件只由验证工程创建，用来证明卸载清理真的删掉了临时产物");
            t.True(File.Exists(sentinel), "前置：导出目录里放了一个哨兵文件");

            // 用户资产：vault / key 在别处，清理后必须原样保留
            bool vaultBefore = File.Exists(PluginPaths.VaultFile);
            bool keyBefore = File.Exists(PluginPaths.KeyFile);

            t.NoThrow(host.RunUninstallAction, "执行卸载前操作不抛异常");

            t.False(Directory.Exists(exportDir),
                "★ 卸载后导出目录（%TEMP%\\Nps2FA）被整个删掉 ★ —— 教程副本是可再生的临时产物，不该留成垃圾");
            t.Eq(File.Exists(PluginPaths.VaultFile), vaultBefore,
                "★ 密钥库**保留** ★（用户资产：卸载重装后应该还能接着用）");
            t.Eq(File.Exists(PluginPaths.KeyFile), keyBefore,
                "★ 主密钥文件同样保留 ★");
        }

        // ====================================================================
        // ④ 老宿主兼容：没有 RegisterUninstallAction 也必须能加载
        // ====================================================================
        var legacyHost = new FakePluginHost { ThrowOnUninstallActionRegistration = true };
        var legacyPlugin = new Nps2FAPlugin();

        t.NoThrow(() => legacyPlugin.Initialize(legacyHost),
            "★ 老宿主（没有卸载清理 API）上初始化不抛 ★ —— 插件不能因为一条清理 API 就加载失败");
        t.Eq(legacyHost.Widgets.Count, 1,
            "老宿主上组件照常注册（功能完整，只是卸载时不做清理）");
        t.Eq(legacyHost.UninstallActionRegistrations, 0, "老宿主上自然没有登记成功");

        // ====================================================================
        // ⑤ 清理动作可重复执行（宿主异常重试 / 用户重装再卸载）
        // ====================================================================
        t.NoThrow(plugin.CleanupSystemResidue, "清理动作重复执行不抛（导出目录已经不存在了）");
        t.False(Directory.Exists(exportDir), "再次执行后目录仍然不存在（不会凭空造出一个空目录）");
    }
}
