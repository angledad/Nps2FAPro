using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace Nps2FA.SelfTest;

/// <summary>
/// 把「去哪儿找宿主的 dll」装进默认加载上下文的解析钩子。
///
/// ★ 为什么这是一个**独立于 <see cref="HostIntegrationTests"/> 的类** ★
/// 本工程对 <c>NotchPeninsula</c> 是「编译期引用、运行时**不随包分发**」
/// （<c>Private="false"</c>，与插件工程同一个理由：运行时这些类型统一走宿主那一份）。
/// 于是测试进程必须自己从宿主的输出目录把 <c>NotchPeninsula.dll</c> 找出来，
/// 并且这件事**必须在任何代码碰到宿主类型之前完成**，否则抛的是
/// <see cref="FileNotFoundException"/>，而且看起来完全不像环境问题
/// （表现为「测试莫名其妙挂了」）。<see cref="ModuleInitializerAttribute"/>
/// 在整个模块加载时执行、比 <c>EntryPoint</c> 还早，是唯一没有时序风险的位置。
///
/// ⚠️ **但「模块初始化器」本身也有先决条件**（2026-09-27 踩到）⚠️
/// C# 会把 <c>[ModuleInitializer]</c> 方法挂到模块级 <c>.cctor</c> 上；而模块级 <c>.cctor</c>
/// 要去**调那个方法**，运行时就得先初始化方法所在的**类** —— 于是
/// 「类的静态构造」跑在「模块初始化器方法体」**之前**。
/// 之前这个初始化器和它的静态字段都住在 <see cref="HostIntegrationTests"/> 里，
/// 一旦该类出现任何**会碰到宿主类型**的静态字段初始化器（例如
/// <c>static readonly float H = TwoFactorDetailPage.HeightFor(n)</c>，
/// 而 <c>TwoFactorDetailPage</c> 实现了宿主的 <c>IDetailPage</c>），
/// 顺序就变成「先解析宿主类型 → 再装解析器」，实测直接崩在 <c>Main</c> 之前：
/// <code>
/// TypeInitializationException: The type initializer for 'HostIntegrationTests' threw an exception.
///  ---&gt; FileNotFoundException: Could not load file or assembly 'NotchPeninsula, Version=1.8.0.0'
/// </code>
/// 所以这个钩子连同它需要的目录推导**全部搬进本类**，并且本类**刻意一个宿主类型都不引用**：
/// 它静态构造时只碰 <c>bool</c> / <c>string</c> / BCL 反射类型，永远不会触发宿主程序集解析。
/// 与之相对，<see cref="HostIntegrationTests"/> 里的静态字段初始化器现在可以放心调用生产代码
/// （那正是「用生产代码的公式算期望值」这条测试设计所需要的）。
/// </summary>
internal static class HostResolver
{
    /// <summary>宿主目标框架标识（宿主 csproj 与被测插件 csproj 一致）。</summary>
    internal const string HostTfm = "net10.0-windows10.0.19041.0";

    private static bool _installed;
    private static bool _outputDirProbed;
    private static string? _outputDir;

    /// <summary>
    /// 装好解析钩子（幂等）。
    ///
    /// 本方法由模块初始化器在模块加载时自动调用；<see cref="HostIntegrationTests.Run"/>
    /// 里会再调一次，纯粹是为了防「模块初始化器没跑」这种极端情况（例如将来有人把本工程
    /// 改成被别的宿主加载、绕过了模块初始化）。
    /// </summary>
    [ModuleInitializer]
    internal static void Install()
    {
        if (_installed) return;
        _installed = true;

        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            string? dir = OutputDir();
            if (dir == null) return null;

            string candidate = Path.Combine(dir, name.Name + ".dll");
            return File.Exists(candidate) ? context.LoadFromAssemblyPath(candidate) : null;
        };
    }

    /// <summary>宿主输出目录（按本工程当前的构建配置推导，找不到再退另一档；结果缓存）。</summary>
    internal static string? OutputDir()
    {
        if (_outputDirProbed) return _outputDir;
        _outputDirProbed = true;

        try
        {
            string? hostRoot = FindHostRoot();
            if (hostRoot == null) return _outputDir = null;

            string? configuration = typeof(HostResolver).Assembly
                .GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration;

            var candidates = new List<string>();
            if (!string.IsNullOrEmpty(configuration))
                candidates.Add(Path.Combine(hostRoot, "bin", configuration, HostTfm));
            foreach (string fallback in new[] { "Release", "Debug" })
                candidates.Add(Path.Combine(hostRoot, "bin", fallback, HostTfm));

            _outputDir = candidates
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(dir => File.Exists(Path.Combine(dir, "NotchPeninsula.dll")));
        }
        catch
        {
            _outputDir = null;
        }

        return _outputDir;
    }

    /// <summary>
    /// 从本工程输出位置向上找到**宿主工程目录**。
    ///
    /// 刻意不写成「插件工程目录的父目录 + 固定目录名」：那种推导把两处目录的相对位置
    /// 硬编码进来，一旦目录调整（宿主目录就曾从 NotchPeninsula-main 改名为 NotchPeninsula）
    /// 报出来的会是「宿主未编译」—— 一个把人引向错误方向的诊断。向上找标志文件则永远自解释。
    /// </summary>
    private static string? FindHostRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            // 新旧两个目录名都认（NotchPeninsula-main 是曾用名；老检出可能还没改名）
            foreach (string name in new[] { "NotchPeninsula", "NotchPeninsula-main" })
            {
                string nested = Path.Combine(dir.FullName, name);
                if (File.Exists(Path.Combine(nested, "NotchPeninsula.csproj"))) return nested;
            }

            // 直接就位于宿主工程内部时（比如把测试输出拷到宿主旁边）也认
            if (File.Exists(Path.Combine(dir.FullName, "NotchPeninsula.csproj"))) return dir.FullName;

            dir = dir.Parent;
        }
        return null;
    }
}
