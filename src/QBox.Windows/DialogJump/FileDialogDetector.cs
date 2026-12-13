using System.Diagnostics;
using System.Runtime.InteropServices;
using QBox.Core.DialogJump;

namespace QBox.Windows.DialogJump;

/// <summary>
/// 基于 SetWinEventHook 的事件驱动系统文件对话框探测器（零轮询、零 DLL 注入）。
/// </summary>
public sealed class FileDialogDetector : IDisposable
{
    private const uint EventSystemForeground = 0x0003;
    private const uint EventSystemMoveSizeStart = 0x000A;
    private const uint EventSystemMoveSizeEnd = 0x000B;
    private const uint EventSystemMinimizeStart = 0x0016;
    private const uint EventSystemMinimizeEnd = 0x0017;
    private const uint EventObjectDestroy = 0x8001;
    private const uint EventObjectShow = 0x8002;
    private const uint EventObjectHide = 0x8003;
    private const uint EventObjectLocationChange = 0x800B;
    private const uint WineventOutOfContext = 0x0000;
    private const int ObjidWindow = 0;
    private const int ChildidSelf = 0;

    private static readonly uint CurrentProcessId = (uint)Environment.ProcessId;
    private static readonly bool CurrentProcessElevated = QueryCurrentProcessElevated();

    private readonly Func<nint, bool>? _isCompanionWindow;
    private readonly WinEventDelegate _callback;
    private readonly List<nint> _hooks = [];
    private DialogJumpTarget? _activeTarget;
    private bool _disposed;

    public event Action<DialogJumpTarget>? DialogActivated;
    public event Action<nint, DialogJumpRect>? DialogBoundsChanged;
    public event Action<nint>? DialogDeactivated;
    public event Action<nint>? DialogClosed;

    /// <summary>
    /// 创建探测器；isCompanionWindow 用于识别 QBox 自身的吸附条或菜单句柄，防止点击吸附条时误判对话框失焦。
    /// </summary>
    public FileDialogDetector(Func<nint, bool>? isCompanionWindow = null)
    {
        _isCompanionWindow = isCompanionWindow;
        _callback = OnWinEvent;
    }

    public DialogJumpTarget? ActiveTarget => _activeTarget;

    public void Start()
    {
        if (_disposed || _hooks.Count > 0) return;
        // 仅订阅必要事件范围，避免全局高频无关消息干扰。
        AddHook(EventSystemForeground, EventSystemForeground);
        AddHook(EventSystemMoveSizeStart, EventSystemMoveSizeEnd);
        AddHook(EventSystemMinimizeStart, EventSystemMinimizeEnd);
        AddHook(EventObjectDestroy, EventObjectLocationChange);

        // 启动瞬间同步检查一次当前前台窗口，防止对话框已在启动前打开。
        var foreground = GetForegroundWindow();
        if (foreground != 0)
            EvaluateForegroundWindow(foreground);
    }

    public void Stop()
    {
        foreach (var hook in _hooks)
        {
            if (hook != 0) UnhookWinEvent(hook);
        }
        _hooks.Clear();
        if (_activeTarget != null)
        {
            var previous = _activeTarget.Handle;
            _activeTarget = null;
            DialogDeactivated?.Invoke(previous);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    /// <summary>
    /// 同步探测指定顶层窗口是否为标准 Windows 文件「打开 / 保存 / 选择文件夹」对话框。
    /// </summary>
    public static bool TryInspectWindow(nint hwnd, out DialogJumpTarget? target)
    {
        target = null;
        if (hwnd == 0 || !IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsIconic(hwnd))
            return false;

        _ = GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0 || pid == CurrentProcessId)
            return false;

        var className = GetWindowClassName(hwnd);
        if (!string.Equals(className, "#32770", StringComparison.Ordinal))
            return false;

        var probe = ProbeDialogChildren(hwnd);
        var isFileDialog = (probe.HasShellView && probe.HasFileNameControl) || probe.HasFolderTree;
        if (!isFileDialog)
            return false;

        var bounds = GetExtendedWindowBounds(hwnd);
        if (!bounds.IsValid)
            return false;

        var title = GetWindowTitle(hwnd);
        var kind = DialogJumpRules.ClassifyDialogKind(title, probe.ConfirmButtonText, probe.HasFolderTree && !probe.HasShellView);
        var (processName, isElevated) = QueryProcessInfo(pid);

        target = new DialogJumpTarget(hwnd, kind, title, processName, isElevated, bounds);
        return true;
    }

    /// <summary>
    /// 读取当前前台窗口是否属于可跳转的系统文件对话框。
    /// </summary>
    public static bool TryInspectForeground(out DialogJumpTarget? target)
    {
        var foreground = GetForegroundWindow();
        return TryInspectWindow(foreground, out target);
    }

    /// <summary>
    /// 优先使用 DWM 实际可见边框矩形（去除 Win10/11 不可见阴影留白），确保吸附条与对话框边缘严丝合缝。
    /// </summary>
    public static DialogJumpRect GetExtendedWindowBounds(nint hwnd)
    {
        const int DwmwaExtendedFrameBounds = 9;
        if (DwmGetWindowAttribute(hwnd, DwmwaExtendedFrameBounds, out NativeRect dwmRect, Marshal.SizeOf<NativeRect>()) == 0)
        {
            var extended = new DialogJumpRect(dwmRect.Left, dwmRect.Top, dwmRect.Right, dwmRect.Bottom);
            if (extended.IsValid) return extended;
        }
        return GetWindowRect(hwnd, out var rect)
            ? new DialogJumpRect(rect.Left, rect.Top, rect.Right, rect.Bottom)
            : default;
    }

    private void AddHook(uint eventMin, uint eventMax)
    {
        // 不跳过自身进程：当用户从文件对话框切回 QBox 主窗口/速记/翻译/剪贴板时需立刻收起吸附条，
        // 仅由 _isCompanionWindow 白名单放行吸附条本身及其下拉浮层。
        var hook = SetWinEventHook(eventMin, eventMax, 0, _callback, 0, 0, WineventOutOfContext);
        if (hook != 0) _hooks.Add(hook);
    }

    private void OnWinEvent(nint hook, uint eventType, nint hwnd, int idObject, int idChild, uint threadId, uint eventTime)
    {
        if (_disposed || hwnd == 0) return;

        switch (eventType)
        {
            case EventSystemForeground:
                EvaluateForegroundWindow(hwnd);
                break;

            case EventObjectShow:
                if (idObject == ObjidWindow && idChild == ChildidSelf && hwnd == GetForegroundWindow())
                    EvaluateForegroundWindow(hwnd);
                break;

            case EventObjectLocationChange:
            case EventSystemMoveSizeEnd:
                if (_activeTarget != null && hwnd == _activeTarget.Handle && idObject == ObjidWindow && idChild == ChildidSelf)
                {
                    var bounds = GetExtendedWindowBounds(hwnd);
                    if (bounds.IsValid && bounds != _activeTarget.Bounds)
                    {
                        _activeTarget = _activeTarget with { Bounds = bounds };
                        DialogBoundsChanged?.Invoke(hwnd, bounds);
                    }
                }
                break;

            case EventSystemMinimizeStart:
            case EventObjectHide:
                if (_activeTarget != null && hwnd == _activeTarget.Handle && idObject == ObjidWindow && idChild == ChildidSelf)
                {
                    var previous = _activeTarget.Handle;
                    _activeTarget = null;
                    DialogDeactivated?.Invoke(previous);
                }
                break;

            case EventSystemMinimizeEnd:
                if (hwnd == GetForegroundWindow())
                    EvaluateForegroundWindow(hwnd);
                break;

            case EventObjectDestroy:
                if (_activeTarget != null && hwnd == _activeTarget.Handle && idObject == ObjidWindow && idChild == ChildidSelf)
                {
                    var closed = _activeTarget.Handle;
                    _activeTarget = null;
                    DialogClosed?.Invoke(closed);
                }
                break;
        }
    }

    private void EvaluateForegroundWindow(nint hwnd)
    {
        // 点击吸附轻条或其弹出菜单时保持当前对话框会话活跃，不触发失焦收起。
        if (_isCompanionWindow?.Invoke(hwnd) == true)
            return;

        if (TryInspectWindow(hwnd, out var target) && target != null)
        {
            _activeTarget = target;
            DialogActivated?.Invoke(target);
            return;
        }

        if (_activeTarget != null)
        {
            var previous = _activeTarget.Handle;
            var stillAlive = IsWindow(previous) && IsWindowVisible(previous);
            _activeTarget = null;
            if (stillAlive) DialogDeactivated?.Invoke(previous);
            else DialogClosed?.Invoke(previous);
        }
    }

    private sealed class ChildProbeState
    {
        public bool HasShellView;
        public bool HasFileNameControl;
        public bool HasFolderTree;
        public string ConfirmButtonText = "";
    }

    private static ChildProbeState ProbeDialogChildren(nint dialogHwnd)
    {
        var state = new ChildProbeState();
        var handle = GCHandle.Alloc(state);
        try
        {
            EnumChildWindows(dialogHwnd, EnumChildCallback, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }
        return state;
    }

    private static bool EnumChildCallback(nint child, nint lParam)
    {
        if (GCHandle.FromIntPtr(lParam).Target is not ChildProbeState state)
            return false;

        var cls = GetWindowClassName(child);
        var ctrlId = GetDlgCtrlID(child);

        if (string.Equals(cls, "DUIViewWndClassName", StringComparison.Ordinal) ||
            string.Equals(cls, "SHELLDLL_DefView", StringComparison.Ordinal))
        {
            state.HasShellView = true;
        }
        else if (string.Equals(cls, "SHBrowseForFolder ShellNameSpace Control", StringComparison.Ordinal))
        {
            state.HasFolderTree = true;
        }
        else if (ctrlId is 1148 or 1152 &&
                 (string.Equals(cls, "Edit", StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(cls, "ComboBoxEx32", StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(cls, "ComboBox", StringComparison.OrdinalIgnoreCase)))
        {
            state.HasFileNameControl = true;
        }
        else if (ctrlId == 1001 && string.Equals(cls, "Edit", StringComparison.OrdinalIgnoreCase) && IsInsideFloatNotifySink(child))
        {
            // Win10/11 现代「另存为」对话框（IFileSaveDialog）的文件名框位于 FloatNotifySink -> ComboBox -> Edit(1001)。
            state.HasFileNameControl = true;
        }
        else if (ctrlId == 14148 && string.Equals(cls, "Edit", StringComparison.OrdinalIgnoreCase))
        {
            state.HasFolderTree = true;
        }
        else if (ctrlId == 1 && string.Equals(cls, "Button", StringComparison.OrdinalIgnoreCase) && state.ConfirmButtonText.Length == 0)
        {
            state.ConfirmButtonText = GetWindowTitle(child);
        }

        return true;
    }

    private static bool IsInsideFloatNotifySink(nint hwnd)
    {
        var current = GetParent(hwnd);
        for (var depth = 0; depth < 3 && current != 0; depth++)
        {
            var cls = GetWindowClassName(current);
            if (string.Equals(cls, "FloatNotifySink", StringComparison.Ordinal))
                return true;
            if (string.Equals(cls, "Address Band Root", StringComparison.Ordinal) ||
                string.Equals(cls, "SearchEditBoxWrapperClass", StringComparison.Ordinal))
                return false;
            current = GetParent(current);
        }
        return false;
    }

    private static unsafe string GetWindowClassName(nint hwnd)
    {
        char* buffer = stackalloc char[128];
        var len = GetClassNameW(hwnd, buffer, 128);
        return len > 0 ? new string(buffer, 0, len) : "";
    }

    private static unsafe string GetWindowTitle(nint hwnd)
    {
        char* buffer = stackalloc char[256];
        var len = GetWindowTextW(hwnd, buffer, 256);
        return len > 0 ? new string(buffer, 0, len) : "";
    }

    private static (string Name, bool IsElevated) QueryProcessInfo(uint pid)
    {
        const uint ProcessQueryLimitedInformation = 0x1000;
        var processHandle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (processHandle == 0)
        {
            // 无法以受限权限打开目标进程时，通常受 UIPI/管理员提权隔离保护。
            var error = Marshal.GetLastPInvokeError();
            return ("", error == 5 && !CurrentProcessElevated);
        }

        try
        {
            var name = "";
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                name = proc.ProcessName;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }

            var targetElevated = QueryProcessHandleElevated(processHandle);
            return (name, targetElevated && !CurrentProcessElevated);
        }
        finally
        {
            CloseHandle(processHandle);
        }
    }

    private static bool QueryCurrentProcessElevated()
    {
        const uint TokenQuery = 0x0008;
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token)) return false;
        try { return QueryTokenElevated(token); }
        finally { CloseHandle(token); }
    }

    private static bool QueryProcessHandleElevated(nint processHandle)
    {
        const uint TokenQuery = 0x0008;
        if (!OpenProcessToken(processHandle, TokenQuery, out var token)) return !CurrentProcessElevated;
        try { return QueryTokenElevated(token); }
        finally { CloseHandle(token); }
    }

    private static bool QueryTokenElevated(nint token)
    {
        const int TokenElevationClass = 20;
        int elevation = 0;
        return GetTokenInformation(token, TokenElevationClass, ref elevation, sizeof(int), out _) && elevation != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    private delegate void WinEventDelegate(nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);
    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(uint eventMin, uint eventMax, nint hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(nint hWinEventHook);
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(nint parent, EnumWindowsProc callback, nint lParam);
    [DllImport("user32.dll")]
    private static extern int GetDlgCtrlID(nint hwnd);
    [DllImport("user32.dll")]
    private static extern nint GetParent(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern unsafe int GetClassNameW(nint hwnd, char* buffer, int maxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern unsafe int GetWindowTextW(nint hwnd, char* buffer, int maxCount);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out NativeRect value, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);
    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(nint tokenHandle, int tokenInformationClass, ref int tokenInformation, int length, out int returnLength);
}
