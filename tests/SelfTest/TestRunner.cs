namespace Nps2FA.SelfTest;

/// <summary>
/// 极简断言器。刻意不用测试框架：本工程的目的是「一条命令跑出通过/失败清单，退出码可判」，
/// 引入 xUnit/NUnit 会带来还原成本与一堆看不见的约定，而这里真正需要的东西只有三件事 ——
/// 断言、失败时**打印实际值与期望值**、统计通过数。
///
/// ★ 失败信息必须带实际值 ★ 只说「不一致」的断言等于没断言：
/// 验证工程的价值正是在出错那一刻直接指出「实际是什么」，而不是让人再去加日志跑一遍。
/// </summary>
internal sealed class TestRunner
{
    private readonly List<string> _failures = new();

    public int Passed { get; private set; }
    public int Failed => _failures.Count;

    /// <summary>失败清单（每条已含「期望 / 实际」两行）。供调用方另写一份报告文件用。</summary>
    public IReadOnlyList<string> Failures => _failures;

    public void Group(string name)
    {
        Console.WriteLine();
        Console.WriteLine($"── {name} ──────────────────────────────────────────");
    }

    public void Info(string message) => Console.WriteLine($"   · {message}");

    /// <summary>断言布尔条件为真。</summary>
    public void True(bool condition, string what)
    {
        if (condition) { Passed++; return; }
        Fail(what, "true", "false");
    }

    public void False(bool condition, string what) => True(!condition, what);

    /// <summary>断言两个值相等（失败时打印可读的表示，字符串加引号以便看出空白差异）。</summary>
    public void Eq<T>(T actual, T expected, string what)
    {
        if (EqualityComparer<T>.Default.Equals(actual, expected)) { Passed++; return; }
        Fail(what, Show(expected), Show(actual));
    }

    public void NotEq<T>(T actual, T unexpected, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, unexpected)) { Passed++; return; }
        Fail(what + "（不应等于该值）", "≠ " + Show(unexpected), Show(actual));
    }

    /// <summary>
    /// 字节序列相等（十六进制输出，截断到 48 字节以便阅读）。
    ///
    /// ★ 失败时必须指出**第一个不同的字节在哪个 offset** ★
    /// 只把两份十六进制前 48 字节打出来等于没说 —— 一张 460×306 的渲染结果是 563040 字节，
    /// 开头全是透明的 0，两边看起来一模一样，人根本不知道差异在哪儿（实测踩过）。
    /// 所以这里额外定位首个差异字节，并把**它所在的那个像素**的 BGRA 一起打出来。
    /// </summary>
    public void BytesEq(byte[] actual, byte[] expected, string what)
    {
        if (actual.AsSpan().SequenceEqual(expected)) { Passed++; return; }

        int limit = Math.Min(actual.Length, expected.Length);
        int diff = -1;
        for (int i = 0; i < limit; i++)
        {
            if (actual[i] != expected[i]) { diff = i; break; }
        }

        string detail = diff < 0
            ? $"长度不同：期望 {expected.Length} 字节，实际 {actual.Length} 字节（前 {limit} 字节完全相同）"
            : $"第一个不同的字节在 offset {diff}（第 {diff / 4} 个像素、通道 {ChannelName(diff % 4)}）："
              + $"期望 0x{expected[diff]:X2}、实际 0x{actual[diff]:X2}；"
              + $"该像素期望 {PixelText(expected, diff)}、实际 {PixelText(actual, diff)}"
              + $"（共 {actual.Length} 字节）";

        _failures.Add($"{what}\n      期望：{Hex(expected)}\n      实际：{Hex(actual)}\n      差异：{detail}");
        Console.WriteLine($"   × {what}");
        Console.WriteLine($"       期望：{Hex(expected)}");
        Console.WriteLine($"       实际：{Hex(actual)}");
        Console.WriteLine($"       差异：{detail}");
    }

    private static string ChannelName(int channel) => channel switch
    {
        0 => "B", 1 => "G", 2 => "R", _ => "A",
    };

    /// <summary>把 offset 所在的 4 字节像素按 BGRA 打出来（渲染结果是 Bgra8888 + 预乘）。</summary>
    private static string PixelText(byte[] bytes, int offset)
    {
        int start = offset / 4 * 4;
        if (start + 3 >= bytes.Length) return "(不足一个像素)";
        return $"#{bytes[start + 3]:X2}{bytes[start + 2]:X2}{bytes[start + 1]:X2}{bytes[start]:X2}";
    }

    /// <summary>浮点近似相等（进度条比例之类）。</summary>
    public void Near(float actual, float expected, float tolerance, string what)
    {
        if (Math.Abs(actual - expected) <= tolerance) { Passed++; return; }
        Fail(what, expected.ToString("0.####"), actual.ToString("0.####"));
    }

    /// <summary>断言「这段代码会抛异常」，用于「非法输入不能静默通过」这类要求。</summary>
    public void Throws(Action action, string what)
    {
        try
        {
            action();
            Fail(what, "抛出异常", "没有抛出（静默通过）");
        }
        catch
        {
            Passed++;
        }
    }

    /// <summary>断言「这段代码不抛异常」—— 面向「渲染线程每帧调用，绝不能炸」类的要求。</summary>
    public void NoThrow(Action action, string what)
    {
        try
        {
            action();
            Passed++;
        }
        catch (Exception ex)
        {
            Fail(what, "不抛异常", $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 记录一条「整个过程崩了」而不是「某条断言不成立」的失败。
    ///
    /// ★ 为什么它也要进失败清单 ★ 未捕获异常比断言失败更严重（说明某条路径根本没兜住），
    /// 但如果只往控制台打一行就 <c>return</c>，它就会从失败统计和报告文件里消失 ——
    /// 而报告文件恰恰是唯一不受代码页影响的那份记录。两个通道看到的必须是同一件事。
    /// </summary>
    public void Crash(string what, Exception ex) => Fail(what, "不抛异常", $"{ex.GetType().Name}: {ex.Message}");

    private void Fail(string what, string expected, string actual)
    {
        _failures.Add($"{what}\n      期望：{expected}\n      实际：{actual}");
        Console.WriteLine($"   × {what}");
        Console.WriteLine($"       期望：{expected}");
        Console.WriteLine($"       实际：{actual}");
    }

    private static string Show<T>(T value) => value switch
    {
        null => "null",
        string s => "\"" + s + "\"",
        _ => value.ToString() ?? "null",
    };

    private static string Hex(byte[] data)
    {
        if (data.Length == 0) return "(空)";
        int take = Math.Min(data.Length, 48);
        string text = Convert.ToHexString(data, 0, take);
        return data.Length > take ? text + $"…（共 {data.Length} 字节）" : text;
    }

    /// <summary>打印总结并返回进程退出码（0 = 全通过）。</summary>
    public int Report()
    {
        Console.WriteLine();
        Console.WriteLine(new string('═', 62));

        if (_failures.Count == 0)
        {
            Console.WriteLine($"√ 全部通过：{Passed} 项断言");
            return 0;
        }

        Console.WriteLine($"× 失败 {_failures.Count} 项 / 通过 {Passed} 项：");
        foreach (var failure in _failures) Console.WriteLine("   • " + failure);
        return 1;
    }
}
