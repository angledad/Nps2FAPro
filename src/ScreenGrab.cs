using System;
using System.Runtime.InteropServices;

namespace Nps2FA;

/// <summary>
/// 整屏抓图（GDI，纯 P/Invoke）—— 「截屏扫码」这条路的数据来源。
///
/// ★ 为什么用 GDI 的 BitBlt 而不是别的办法 ★
/// <list type="number">
///   <item><b>不引入任何新依赖</b>：GDI32/user32 是系统自带的。插件目前唯一的第三方依赖是
///         SkiaSharp（宿主已带），再为一个"抓一张图"的动作引入截图库不划算；</item>
///   <item><b>抓到的是真实屏幕像素</b>：宿主的窗口是分层窗口（<c>UpdateLayeredWindow</c>），
///         走 <c>BitBlt</c> 这条路拿到的就是屏幕上真正显示的东西 —— 包括浏览器里那个二维码；</item>
///   <item><b>不经过 DPI 虚拟化</b>：插件进程与宿主一样是 Per-Monitor V2 感知的，
///         <c>GetSystemMetrics</c> 因此返回**物理像素**，抓到的图与坐标是一套口径，
///         不需要做任何缩放换算（这一点如果搞错，症状是"二维码被缩放得模糊，偶尔扫不出"）。</item>
/// </list>
///
/// ★ 为什么把 P/Invoke 写在本文件、而不是放进 <see cref="NativeWindowApi"/> ★
/// <see cref="NativeWindowApi"/> 是从 NpsPushBridge 照搬过来的共用文件，尽量保持与上游一致；
/// 这里多出来的两个（<c>GetSystemMetrics</c> / <c>BitBlt</c>）只服务于抓屏这一件事，
/// 就地声明可以把"为了抓屏而新增的东西"圈在一个文件里。
/// 复用的是那个文件里的结构体（<see cref="NativeWindowApi.BITMAPINFO"/> 等），不重复定义。
///
/// ★ 抓的是"整个虚拟桌面"而不是"主屏" ★
/// 用户可能把浏览器放在副屏上。虚拟桌面对应的坐标原点可能为负（副屏在主屏左边时），
/// 这正好对应 <c>BitBlt</c> 的源坐标 —— 直接把虚拟桌面的左上角坐标传进去即可。
/// </summary>
internal static class ScreenGrab
{
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    /// <summary>直接拷贝源位图。</summary>
    private const uint Srccopy = 0x00CC0020;

    /// <summary>
    /// 把分层窗口也一并抓进来。少了它，某些渲染路径（尤其是硬件覆盖层）上的内容会是黑的。
    /// </summary>
    private const uint Captureblt = 0x40000000;

    /// <summary>像素数上限（防呆）：超过这个规模就拒绝抓取，避免内存被一次抓屏吃掉。</summary>
    private const long MaxPixels = 64L * 1024 * 1024;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height,
        IntPtr hdcSrc, int xSrc, int ySrc, uint rop);

    /// <summary>
    /// 抓下整个虚拟桌面并转成灰度图。失败返回 <c>null</c>，<paramref name="error"/> 里是一句可读原因。
    ///
    /// ⚠️ 调用方有责任**先把自己那个窗口藏起来**再调它 —— 否则抓到的图里会盖着配置窗口本身。
    /// 本方法只管抓，不管窗口显隐（那属于窗口层的事，见 <c>ConfigWindow.ScanQrFromScreen</c>）。
    /// </summary>
    public static QrImage? CaptureVirtualScreen(out string error)
    {
        error = "";
        IntPtr screenDc = IntPtr.Zero, memDc = IntPtr.Zero, dib = IntPtr.Zero, oldObj = IntPtr.Zero;

        try
        {
            int x = GetSystemMetrics(SmXVirtualScreen);
            int y = GetSystemMetrics(SmYVirtualScreen);
            int w = GetSystemMetrics(SmCxVirtualScreen);
            int h = GetSystemMetrics(SmCyVirtualScreen);

            if (w <= 0 || h <= 0) { error = "取不到屏幕尺寸"; return null; }
            if ((long)w * h > MaxPixels) { error = $"屏幕尺寸异常（{w}×{h}），已放弃抓取"; return null; }

            screenDc = NativeWindowApi.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) { error = "无法访问屏幕设备上下文"; return null; }

            memDc = NativeWindowApi.CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) { error = "无法创建内存设备上下文"; return null; }

            var info = new NativeWindowApi.BITMAPINFO();
            info.bmiHeader.biSize = (uint)Marshal.SizeOf<NativeWindowApi.BITMAPINFOHEADER>();
            info.bmiHeader.biWidth = w;
            // ★ 负高度 = 自上而下的位图 ★
            // 正的 biHeight 会得到"自下而上"的 DIB，于是抓到的图上下翻转 ——
            // 而翻转后的二维码**仍然是合法图像**，只是在解码时永远找不到定位图形，
            // 症状是"截屏扫码时好时坏、某些屏幕分辨率的机器上完全不能用"。
            info.bmiHeader.biHeight = -h;
            info.bmiHeader.biPlanes = 1;
            info.bmiHeader.biBitCount = 32;
            info.bmiHeader.biCompression = 0;   // BI_RGB

            dib = NativeWindowApi.CreateDIBSection(screenDc, ref info, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) { error = "无法创建位图缓冲区"; return null; }

            oldObj = NativeWindowApi.SelectObject(memDc, dib);

            if (!BitBlt(memDc, 0, 0, w, h, screenDc, x, y, Srccopy | Captureblt))
            {
                // 少数环境（远程桌面 / 受保护的视频层）会拒绝 CAPTUREBLT，退回普通拷贝再试一次。
                if (!BitBlt(memDc, 0, 0, w, h, screenDc, x, y, Srccopy))
                {
                    error = "屏幕内容拷贝失败";
                    return null;
                }
            }

            var buffer = new byte[(long)w * h * 4];
            if (buffer.Length == 0) { error = "抓到的图像为空"; return null; }
            Marshal.Copy(bits, buffer, 0, buffer.Length);

            return QrImage.FromBgra32(w, h, buffer, w * 4);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
        finally
        {
            try
            {
                if (memDc != IntPtr.Zero && oldObj != IntPtr.Zero) NativeWindowApi.SelectObject(memDc, oldObj);
                if (dib != IntPtr.Zero) NativeWindowApi.DeleteObject(dib);
                if (memDc != IntPtr.Zero) NativeWindowApi.DeleteDC(memDc);
                if (screenDc != IntPtr.Zero) NativeWindowApi.ReleaseDC(IntPtr.Zero, screenDc);
            }
            catch
            {
                // 释放阶段的异常不该影响"是否拿到了图"这个结论
            }
        }
    }
}
