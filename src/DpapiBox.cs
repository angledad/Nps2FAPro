using System.Runtime.InteropServices;
using System.Text;

namespace Nps2FA;

/// <summary>
/// Windows 数据保护接口（DPAPI）的最小封装 —— <c>crypt32.dll</c> 的
/// <c>CryptProtectData</c> / <c>CryptUnprotectData</c>，**零第三方依赖**。
///
/// ── 为什么不用 .NET 的 <c>ProtectedData</c> ───────────────────────────────
/// <c>System.Security.Cryptography.ProtectedData</c> 在 .NET Core 之后**不在共享框架里**，
/// 它是一个独立的 NuGet 包。用它就意味着插件包里要多带一个
/// <c>System.Security.Cryptography.ProtectedData.dll</c>，还要依赖宿主的影子拷贝把依赖一起带走
/// （宿主确实会拷，但那是别人的实现细节，多一层就多一处可能失效的地方）。
/// 自己 P/Invoke 只多四十行，换来「单 dll 可分发」—— 与「能自己做的就不向外部借」是同一取舍。
///
/// ── 保护范围：<c>CurrentUser</c> ─────────────────────────────────────────
/// 密文与**当前 Windows 账户**绑定：把 <c>2fa.key</c> 拷到别的机器、或同一台机器上的另一个
/// 账户下，都无法解开（<c>CryptUnprotectData</c> 直接失败）。这正是我们要的 ——
/// 用户把插件目录整个拷走时，密钥库本身仍然打不开。
///
/// ⚠️ 代价必须说清楚：**重装系统 / 换电脑后，本地密钥也随之失效**。
/// 所以插件必须提供「导出加密备份 / 导入加密备份」（走口令 + PBKDF2，见 <see cref="VaultCrypto"/>），
/// 那是唯一的跨设备通路。这两件事是一对，缺了后者才是「不必要的麻烦」。
/// </summary>
internal static class DpapiBox
{
    /// <summary>禁止弹出任何 UI（服务/后台线程调用时必须）。</summary>
    private const uint CRYPTPROTECT_UI_FORBIDDEN = 0x01;

    /// <summary>
    /// 附加熵：把密文额外绑定到「本插件 + 本格式版本」。
    /// 好处是同机上的其它程序即便拿到 DPAPI 调用能力，也无法把我们的密文当成它自己的数据解开。
    /// </summary>
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Nps2FA.vault.dpapi.v1");

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DATA_BLOB pDataIn, string? szDataDescr,
        ref DATA_BLOB pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DATA_BLOB pDataIn, IntPtr ppszDataDescr,
        ref DATA_BLOB pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    /// <summary>用当前 Windows 账户的凭据加密一段数据。</summary>
    public static bool TryProtect(byte[] plaintext, out byte[] protectedBlob, out string error)
    {
        protectedBlob = Array.Empty<byte>();
        if (plaintext.Length == 0)
        {
            error = "待加密的数据为空";
            return false;
        }

        return TryCall(plaintext, protect: true, out protectedBlob, out error);
    }

    /// <summary>解密一段由本机、本账户加密的数据。</summary>
    public static bool TryUnprotect(byte[] protectedBlob, out byte[] plaintext, out string error)
    {
        plaintext = Array.Empty<byte>();
        if (protectedBlob.Length == 0)
        {
            error = "待解密的数据为空";
            return false;
        }

        return TryCall(protectedBlob, protect: false, out plaintext, out error);
    }

    /// <summary>
    /// 两条路径共用的一份实现。非托管内存管理是这里唯一的风险点，所以集中一处：
    /// 输入缓冲用 <see cref="Marshal.AllocHGlobal"/> 分配、<c>finally</c> 里一定释放；
    /// 输出缓冲由系统分配，必须用 <c>LocalFree</c> 归还（<b>不能</b>用 <c>FreeHGlobal</c>）。
    /// </summary>
    private static bool TryCall(byte[] input, bool protect, out byte[] output, out string error)
    {
        output = Array.Empty<byte>();
        IntPtr inputPtr = IntPtr.Zero;
        IntPtr entropyPtr = IntPtr.Zero;
        DATA_BLOB outBlob = default;

        try
        {
            inputPtr = Marshal.AllocHGlobal(input.Length);
            Marshal.Copy(input, 0, inputPtr, input.Length);
            entropyPtr = Marshal.AllocHGlobal(Entropy.Length);
            Marshal.Copy(Entropy, 0, entropyPtr, Entropy.Length);

            var inBlob = new DATA_BLOB { cbData = input.Length, pbData = inputPtr };
            var entropyBlob = new DATA_BLOB { cbData = Entropy.Length, pbData = entropyPtr };

            bool ok = protect
                ? CryptProtectData(ref inBlob, "Nps2FA vault key", ref entropyBlob, IntPtr.Zero, IntPtr.Zero,
                    CRYPTPROTECT_UI_FORBIDDEN, out outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero,
                    CRYPTPROTECT_UI_FORBIDDEN, out outBlob);

            if (!ok)
            {
                int code = Marshal.GetLastWin32Error();
                error = protect
                    ? $"系统加密失败（错误码 {code}）"
                    // 换机器 / 换账户时走的就是这一条：这是**预期内**的失败，文案要让用户知道下一步做什么
                    : $"系统解密失败（错误码 {code}）：密文与当前 Windows 账户绑定，换设备/系统后需要改用「导入备份」";
                return false;
            }

            if (outBlob.cbData <= 0 || outBlob.pbData == IntPtr.Zero)
            {
                error = "系统返回了空结果";
                return false;
            }

            output = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, output, 0, outBlob.cbData);
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            error = $"调用系统加密接口异常：{ex.Message}";
            return false;
        }
        finally
        {
            if (inputPtr != IntPtr.Zero) Marshal.FreeHGlobal(inputPtr);
            if (entropyPtr != IntPtr.Zero) Marshal.FreeHGlobal(entropyPtr);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }
}
