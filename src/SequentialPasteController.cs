using System.Runtime.InteropServices;

namespace Nps2FA;

/// <summary>
/// 一键三连粘贴控制器：点一下「三连」后，把「邮箱 → 密码 → 实时 2FA 验证码」排进队列，
/// 用户在目标登录页连续按三次 <c>Ctrl+V</c>，每次粘贴完自动把下一项装进剪贴板。
///
/// ── 关键设计细节 ────────────────────────────────────────────────────────
/// <list type="bullet">
///   <item><b>延迟切换</b>：检测到 <c>Ctrl+V</c> 后等待 ~240ms（或 V 抬起后 130ms）再切下一项，
///         确保浏览器 / 客户端已经把当前剪贴板内容读走；</item>
///   <item><b>实时算码</b>：第 3 项（2FA 验证码）不在点按钮时提前算死，而是在第 2 次粘贴完成、
///         真正要装入剪贴板的那一刻调用 <see cref="TwoFactorAccount.CodeAt"/> 现算，跨 30 秒边界也不过期；</item>
///   <item><b>密码防泄</b>：写入密码时附带 Windows 剪贴板标记
///         <c>ExcludeClipboardContentFromMonitorProcessing</c> 与 <c>CanIncludeInClipboardHistory = 0</c>，
///         避免密码被记入 Win+V 历史或云同步；灵动岛提醒绝不显示密码明文；</item>
///   <item><b>按需挂载 &amp; 自动退场</b>：只在三连队列激活期间起一个轻量后台线程挂 <c>WH_KEYBOARD_LL</c>，
///         完成、按 <c>Esc</c>、按 <c>Ctrl+C/X</c>、60 秒无操作或插件停用时立即摘钩并退出，平时零开销。</item>
/// </list>
/// </summary>
internal sealed class SequentialPasteController : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private const int WmTimer = 0x0113;
    private const int WmQuit = 0x0012;

    private const int VkControl = 0x11;
    private const int VkEscape = 0x1B;
    private const int VkC = 0x43;
    private const int VkV = 0x56;
    private const int VkX = 0x58;

    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;

    private const long IdleTimeoutMs = 60_000;
    private const long AdvanceDelayOnKeyDownMs = 260;
    private const long AdvanceDelayAfterKeyUpMs = 130;

    private enum StepKind { Email, Password, Totp }

    private sealed record PasteStep(StepKind Kind, string Label, string StaticValue, bool IsSecret);

    private readonly Action<string, string> _notify;
    private readonly object _gate = new();
    private ActiveSession? _session;
    private bool _disposed;

    public SequentialPasteController(Action<string, string> notify)
    {
        _notify = notify;
    }

    /// <summary>返回指定账号当前是否处于三连队列中（返回 (当前第几步1-based, 总步数)，未激活返回 (0, 0)）。</summary>
    public (int Current, int Total) ActiveProgress(string accountId)
    {
        lock (_gate)
        {
            if (_session is { IsAlive: true } s && string.Equals(s.Account.Id, accountId, StringComparison.Ordinal))
                return (s.CurrentStepOneBased, s.TotalSteps);
            return (0, 0);
        }
    }

    /// <summary>开始某条记录的三连粘贴队列。</summary>
    public bool Start(TwoFactorAccount account)
    {
        if (account is null) return false;

        var steps = BuildSteps(account);
        if (steps.Count == 0)
        {
            _notify("2FA 快捷登录", $"{account.Title} 没有可复制的账号、密码或有效密钥");
            return false;
        }

        // 先结束上一轮（如果有）
        Cancel(silent: true);

        ActiveSession session;
        lock (_gate)
        {
            if (_disposed) return false;
            session = new ActiveSession(this, account.Clone(), steps);
            _session = session;
        }

        return session.Start();
    }

    /// <summary>取消当前队列（若有）。</summary>
    public void Cancel(bool silent = true)
    {
        ActiveSession? prev;
        lock (_gate)
        {
            prev = _session;
            _session = null;
        }
        prev?.Stop(silent ? null : "已取消三连粘贴");
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        Cancel(silent: true);
    }

    private void OnSessionEnded(ActiveSession ended)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_session, ended)) _session = null;
        }
    }

    private static List<PasteStep> BuildSteps(TwoFactorAccount account)
    {
        var steps = new List<PasteStep>(3);
        if (!string.IsNullOrWhiteSpace(account.Name))
            steps.Add(new PasteStep(StepKind.Email, "邮箱", account.Name.Trim(), IsSecret: false));
        if (!string.IsNullOrWhiteSpace(account.Password))
            steps.Add(new PasteStep(StepKind.Password, "密码", account.Password, IsSecret: true));
        if (!string.IsNullOrWhiteSpace(account.Secret) && Totp.TryDecodeBase32(account.Secret, out _, out _))
            steps.Add(new PasteStep(StepKind.Totp, "验证码", "", IsSecret: false));
        return steps;
    }

    /// <summary>
    /// 使用 Win32 原生剪贴板 API 写入文本；当 <paramref name="isSecret"/> 为 true 时
    /// 附带 <c>ExcludeClipboardContentFromMonitorProcessing</c> 与 <c>CanIncludeInClipboardHistory = 0</c>，
    /// 防止密码进入 Windows Win+V 剪贴板历史或云剪贴板。
    /// </summary>
    internal static bool WriteClipboard(string text, bool isSecret)
    {
        if (string.IsNullOrEmpty(text)) return false;

        for (int attempt = 0; attempt < 8; attempt++)
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                Thread.Sleep(25);
                continue;
            }

            try
            {
                if (!EmptyClipboard()) return false;

                if (!SetUnicodeTextLocked(text)) return false;

                if (isSecret)
                {
                    uint fmtExclude = RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");
                    if (fmtExclude != 0) SetDwordLocked(fmtExclude, 1u);

                    uint fmtHistory = RegisterClipboardFormatW("CanIncludeInClipboardHistory");
                    if (fmtHistory != 0) SetDwordLocked(fmtHistory, 0u);

                    uint fmtCloud = RegisterClipboardFormatW("CanUploadToCloudClipboard");
                    if (fmtCloud != 0) SetDwordLocked(fmtCloud, 0u);
                }

                return true;
            }
            finally
            {
                CloseClipboard();
            }
        }

        return false;
    }

    private static bool SetUnicodeTextLocked(string text)
    {
        int byteCount = (text.Length + 1) * 2;
        IntPtr hGlobal = GlobalAlloc(GmemMoveable, (UIntPtr)byteCount);
        if (hGlobal == IntPtr.Zero) return false;

        IntPtr ptr = GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero)
        {
            GlobalFree(hGlobal);
            return false;
        }

        try
        {
            Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
            Marshal.WriteInt16(ptr, text.Length * 2, 0);
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }

        if (SetClipboardData(CfUnicodeText, hGlobal) == IntPtr.Zero)
        {
            GlobalFree(hGlobal);
            return false;
        }

        return true;
    }

    private static void SetDwordLocked(uint format, uint value)
    {
        IntPtr hGlobal = GlobalAlloc(GmemMoveable, (UIntPtr)4);
        if (hGlobal == IntPtr.Zero) return;

        IntPtr ptr = GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero)
        {
            GlobalFree(hGlobal);
            return;
        }

        try
        {
            Marshal.WriteInt32(ptr, unchecked((int)value));
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }

        if (SetClipboardData(format, hGlobal) == IntPtr.Zero)
            GlobalFree(hGlobal);
    }

    // ====================================================================
    // 单次三连会话（自带轻量 Win32 消息循环线程 + 低级键盘钩子）
    // ====================================================================

    private sealed class ActiveSession
    {
        private readonly SequentialPasteController _owner;
        public readonly TwoFactorAccount Account;
        private readonly List<PasteStep> _steps;

        private int _index;                     // 当前已装入剪贴板的步骤下标 (0-based)
        private volatile bool _alive;
        private uint _workerThreadId;
        private long _deadlineTick;
        private long _advanceAtTick;
        private bool _vHeld;
        private bool _pasteTriggered;
        private string? _endToast;

        // 必须持有委托引用，防止 GC 在钩子存活期间回收回调
        private LowLevelKeyboardProc? _hookProc;
        private IntPtr _hookHandle;

        public bool IsAlive => _alive;
        public int CurrentStepOneBased => Math.Min(_index + 1, _steps.Count);
        public int TotalSteps => _steps.Count;

        public ActiveSession(SequentialPasteController owner, TwoFactorAccount account, List<PasteStep> steps)
        {
            _owner = owner;
            Account = account;
            _steps = steps;
        }

        public bool Start()
        {
            if (!LoadStep(0)) return false;

            // 只有 1 步时不需要挂钩子（直接复制完即可）
            if (_steps.Count <= 1)
            {
                _owner.OnSessionEnded(this);
                return true;
            }

            _alive = true;
            _deadlineTick = Environment.TickCount64 + IdleTimeoutMs;

            var thread = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = "Nps2FAPro.SequentialPaste",
            };
            thread.Start();
            return true;
        }

        public void Stop(string? toastMessage)
        {
            _alive = false;
            if (!string.IsNullOrEmpty(toastMessage)) _endToast = toastMessage;

            uint tid = Volatile.Read(ref _workerThreadId);
            if (tid != 0) PostThreadMessageW(tid, WmQuit, IntPtr.Zero, IntPtr.Zero);
        }

        private bool LoadStep(int stepIndex)
        {
            _index = stepIndex;
            var step = _steps[stepIndex];
            string value;
            string previewHint;

            if (step.Kind == StepKind.Totp)
            {
                long now = Totp.NowUnixSeconds();
                value = Account.CodeAt(now);
                if (string.IsNullOrEmpty(value))
                {
                    _owner._notify("2FA 快捷登录", $"{Account.Title} 的 2FA 密钥无法解析");
                    return false;
                }
                previewHint = $"{IslandDraw.FormatCode(value, Account.Kind)} · 按 Ctrl+V 粘贴";
            }
            else if (step.Kind == StepKind.Password)
            {
                value = step.StaticValue;
                previewHint = "按 Ctrl+V 粘贴密码（已隐藏明文）";
            }
            else
            {
                value = step.StaticValue;
                previewHint = $"{value} · 按 Ctrl+V 粘贴";
            }

            if (!WriteClipboard(value, step.IsSecret))
            {
                _owner._notify("2FA 快捷登录", $"写入{step.Label}失败：剪贴板被其它程序占用");
                return false;
            }

            string tail = stepIndex + 1 < _steps.Count ? "，贴完自动切下一项" : "";
            _owner._notify(
                $"{Account.Title} [{stepIndex + 1}/{_steps.Count}] {step.Label}已就绪",
                previewHint + tail);
            return true;
        }

        private void WorkerLoop()
        {
            Volatile.Write(ref _workerThreadId, GetCurrentThreadId());

            _hookProc = HookCallback;
            _hookHandle = SetWindowsHookExW(WhKeyboardLl, _hookProc, IntPtr.Zero, 0);
            if (_hookHandle == IntPtr.Zero)
            {
                _alive = false;
                _owner.OnSessionEnded(this);
                return;
            }

            UIntPtr timerId = SetTimer(IntPtr.Zero, UIntPtr.Zero, 50, IntPtr.Zero);
            try
            {
                while (_alive && GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
                {
                    if (msg.message == WmTimer)
                    {
                        OnTimerTick();
                        continue;
                    }
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }
            }
            finally
            {
                if (timerId != UIntPtr.Zero) KillTimer(IntPtr.Zero, timerId);
                if (_hookHandle != IntPtr.Zero)
                {
                    UnhookWindowsHookEx(_hookHandle);
                    _hookHandle = IntPtr.Zero;
                }
                _hookProc = null;
                _alive = false;
                Volatile.Write(ref _workerThreadId, 0);
                _owner.OnSessionEnded(this);

                if (!string.IsNullOrEmpty(_endToast))
                    _owner._notify("2FA 快捷登录", _endToast!);
            }
        }

        private void OnTimerTick()
        {
            long now = Environment.TickCount64;

            if (_advanceAtTick > 0 && now >= _advanceAtTick)
            {
                _advanceAtTick = 0;
                _pasteTriggered = false;

                int next = _index + 1;
                if (next >= _steps.Count)
                {
                    _endToast = $"{Account.Title} 三连粘贴完成";
                    _alive = false;
                    PostQuitMessage(0);
                    return;
                }

                if (!LoadStep(next))
                {
                    _alive = false;
                    PostQuitMessage(0);
                    return;
                }

                _deadlineTick = now + IdleTimeoutMs;
                return;
            }

            if (now >= _deadlineTick)
            {
                _alive = false;
                PostQuitMessage(0);
            }
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && _alive)
            {
                int msg = wParam.ToInt32();
                int vk = Marshal.ReadInt32(lParam); // KBDLLHOOKSTRUCT.vkCode

                if (msg == WmKeyDown || msg == WmSysKeyDown)
                {
                    if (vk == VkEscape)
                    {
                        _endToast = $"{Account.Title} 已取消三连粘贴";
                        _alive = false;
                        PostQuitMessage(0);
                    }
                    else
                    {
                        bool ctrl = (GetAsyncKeyState(VkControl) & 0x8000) != 0;
                        if (ctrl)
                        {
                            if (vk == VkC || vk == VkX)
                            {
                                // 用户主动复制/剪切别的内容，静默退出队列不干扰
                                _alive = false;
                                PostQuitMessage(0);
                            }
                            else if (vk == VkV && !_vHeld && _advanceAtTick == 0)
                            {
                                _vHeld = true;
                                _pasteTriggered = true;
                                _advanceAtTick = Environment.TickCount64 + AdvanceDelayOnKeyDownMs;
                            }
                        }
                    }
                }
                else if (msg == WmKeyUp || msg == WmSysKeyUp)
                {
                    if (vk == VkV)
                    {
                        _vHeld = false;
                        if (_pasteTriggered && _advanceAtTick > 0)
                        {
                            long sooner = Environment.TickCount64 + AdvanceDelayAfterKeyUpMs;
                            if (sooner < _advanceAtTick) _advanceAtTick = sooner;
                        }
                    }
                }
            }

            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }
    }

    // ====================================================================
    // Win32 P/Invoke
    // ====================================================================

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern UIntPtr SetTimer(IntPtr hWnd, UIntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

    [DllImport("user32.dll")]
    private static extern bool KillTimer(IntPtr hWnd, UIntPtr uIDEvent);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);
}
