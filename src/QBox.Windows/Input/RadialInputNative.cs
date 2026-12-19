using System.Runtime.InteropServices;
using QBox.Core.Input;

namespace QBox.Windows.Input;

/// <summary>快捷轮盘输入协调器使用的 Win32 结构、常量与导入声明。</summary>
internal static class Win32RadialNative
{
    public const int WhKeyboardLl = 13;
    public const int WhMouseLl = 14;
    public const int WmDestroy = 0x0002;
    public const int WmInput = 0x00FF;
    public const int WmTimer = 0x0113;
    public const int WmKeyDown = 0x0100;
    public const int WmKeyUp = 0x0101;
    public const int WmSysKeyDown = 0x0104;
    public const int WmSysKeyUp = 0x0105;
    public const int WmMouseMove = 0x0200;
    public const int WmLButtonDown = 0x0201;
    public const int WmLButtonUp = 0x0202;
    public const int WmRButtonDown = 0x0204;
    public const int WmRButtonUp = 0x0205;
    public const int WmMButtonDown = 0x0207;
    public const int WmMButtonUp = 0x0208;
    public const int WmMouseWheel = 0x020A;
    public const int WmXButtonDown = 0x020B;
    public const int WmXButtonUp = 0x020C;
    public const int WmMouseHWheel = 0x020E;

    public const uint LlkhfExtended = 0x01;
    public const uint LlkhfInjected = 0x10;
    public const uint LlmhfInjected = 0x01;
    public const uint LlmhfLowerIlInjected = 0x02;

    public const int GaRoot = 2;
    public const int SmSwapButton = 23;
    public const int SmCxDrag = 68;
    public const int SmCyDrag = 69;

    public const uint InputMouse = 0;
    public const uint MouseEventRightDown = 0x0008;
    public const uint MouseEventRightUp = 0x0010;

    public const uint RimTypeMouse = 0;
    public const uint RidevInputSink = 0x00000100;
    public const uint RidevRemove = 0x00000001;
    public const uint RidInput = 0x10000003;
    public const ushort RiMouseRightButtonDown = 0x0004;
    public const ushort RiMouseRightButtonUp = 0x0008;

    public const uint EventSystemForeground = 0x0003;
    public const uint WineventOutofcontext = 0x0000;

    public const uint ProcessQueryLimitedInformation = 0x1000;
    public const uint TokenQuery = 0x0008;
    public const int TokenElevation = 20;

    public const uint WsPopup = 0x80000000;
    public const uint WsExToolWindow = 0x00000080;
    public const uint WsExNoActivate = 0x08000000;

    public delegate nint HookProc(int nCode, nint wParam, nint lParam);
    public delegate nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam);
    public delegate void WinEventProc(nint hook, uint eventType, nint hwnd, int idObject, int idChild, uint thread, uint time);

    [StructLayout(LayoutKind.Sequential)]
    public struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MsllHookStruct
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KbdllHookStruct
    {
        public uint VirtualKey;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Input
    {
        public uint Type;
        public InputUnion Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RawInputDevice
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public nint Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RawInputHeader
    {
        public uint Type;
        public uint Size;
        public nint Device;
        public nint WParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct GuiThreadInfo
    {
        public int CbSize;
        public uint Flags;
        public nint HwndActive;
        public nint HwndFocus;
        public nint HwndCapture;
        public nint HwndMenuOwner;
        public nint HwndMoveSize;
        public nint HwndCaret;
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WndClassEx
    {
        public uint CbSize;
        public uint Style;
        public nint WndProc;
        public int ClsExtra;
        public int WndExtra;
        public nint Instance;
        public nint Icon;
        public nint Cursor;
        public nint Background;
        public string? MenuName;
        public string? ClassName;
        public nint IconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Msg
    {
        public nint Hwnd;
        public uint Message;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    public static extern nint SetWindowsHookExW(int idHook, HookProc callback, nint module, uint threadId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    public static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    public static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern nint WindowFromPoint(Point point);

    [DllImport("user32.dll")]
    public static extern nint GetAncestor(nint hwnd, int flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsWindow(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool OpenProcessToken(nint process, uint access, out nint token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetTokenInformation(nint token, int infoClass, byte[] buffer, int length, out int returned);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(nint handle);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint SendInput(uint count, Input[] inputs, int size);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool RegisterRawInputDevices(ref RawInputDevice device, uint count, uint size);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint GetRegisteredRawInputDevices([Out] RawInputDevice[] devices, ref uint count, uint size);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint GetRawInputData(nint rawInput, uint command, nint data, ref uint size, uint headerSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern nint GetModuleHandleW(string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern ushort RegisterClassExW(ref WndClassEx windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern nint CreateWindowExW(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DestroyWindow(nint hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern nint DefWindowProcW(nint hwnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PostMessageW(nint hwnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetMessageW(out Msg msg, nint hwnd, uint min, uint max);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool TranslateMessage(ref Msg msg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern nint DispatchMessageW(ref Msg msg);

    [DllImport("user32.dll")]
    public static extern void PostQuitMessage(int exitCode);

    [DllImport("user32.dll")]
    public static extern nuint SetTimer(nint hwnd, nuint id, uint elapse, nint timerProc);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool KillTimer(nint hwnd, nuint id);

    [DllImport("user32.dll")]
    public static extern nint SetWinEventHook(uint eventMin, uint eventMax, nint module, WinEventProc callback,
        uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnhookWinEvent(nint hook);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryFullProcessImageNameW(nint process, uint flags, [Out] char[] buffer, ref uint size);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int GetClassNameW(nint hwnd, [Out] char[] buffer, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetPropW(nint hwnd, string name, nint data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern nint GetPropW(nint hwnd, string name);
}

/// <summary>
/// QBox 桌面整理画布与格子窗口标记：由界面层在窗口创建后设置，输入线程快照读取标记，
/// 命中这些窗口时沿用 1.3.53 原有移动容差以保护桌面整理拖动。
/// </summary>
public static class DesktopOrganizationWindowMarker
{
    private const string PropertyName = "QBox.DesktopOrganization";

    public static void Mark(nint hwnd)
    {
        if (hwnd != 0) Win32RadialNative.SetPropW(hwnd, PropertyName, 1);
    }

    public static bool IsMarked(nint hwnd) => hwnd != 0 && Win32RadialNative.GetPropW(hwnd, PropertyName) != 0;
}

/// <summary>
/// Win32 目标探针：在输入线程消息循环中准备前台与命中窗口的权限快照，
/// 钩子回调只读取快照与轻量异步按键状态，缺失或过期一律不放行接管。
/// </summary>
internal sealed class Win32RadialTargetProbe : IRadialTargetProbe
{
    private readonly record struct Snapshot(bool Eligible, RadialTargetCategory Category, long AtMs);

    /// <summary>快照最长有效期；超过视为过期，候选直接放行原生输入。</summary>
    public const long SnapshotMaxAgeMs = 1500;
    private const long SnapshotReuseMs = 400;

    // 浏览器优先保留鼠标手势，命中这些进程时沿用原有容差。
    private static readonly HashSet<string> BrowserProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedge.exe", "chrome.exe", "firefox.exe", "brave.exe", "opera.exe", "vivaldi.exe",
        "chromium.exe", "iexplore.exe", "360se.exe", "360chrome.exe", "qqbrowser.exe",
        "sogouexplorer.exe", "maxthon.exe", "ucbrowser.exe"
    };

    private readonly Dictionary<nint, Snapshot> _snapshots = new();
    private readonly int _selfProcessId = Environment.ProcessId;
    private readonly bool _selfElevated;
    private volatile Func<int, int, bool>? _panelHitTest;

    public Win32RadialTargetProbe()
    {
        _selfElevated = TryGetProcessInfo(_selfProcessId, out var elevated, out _) && elevated;
    }

    /// <summary>由界面层注入轮盘窗口命中判断，输入线程只读调用。</summary>
    public Func<int, int, bool>? PanelHitTest
    {
        get => _panelHitTest;
        set => _panelHitTest = value;
    }

    /// <summary>刷新当前前台窗口与鼠标命中窗口的权限快照；仅在输入线程消息循环调用。</summary>
    public void Refresh(long nowMs)
    {
        var foreground = Win32RadialNative.GetForegroundWindow();
        RefreshOne(foreground, nowMs);
        if (Win32RadialNative.GetCursorPos(out var cursor))
            RefreshOne(Win32RadialWindowHelpers.HitTestRoot(cursor.X, cursor.Y), nowMs);
        if (_snapshots.Count > 64)
        {
            List<nint>? expired = null;
            foreach (var pair in _snapshots)
            {
                if (nowMs - pair.Value.AtMs <= SnapshotMaxAgeMs) continue;
                (expired ??= []).Add(pair.Key);
            }
            if (expired != null)
                foreach (var key in expired) _snapshots.Remove(key);
        }
    }

    private void RefreshOne(nint hwnd, long nowMs)
    {
        if (hwnd == 0) return;
        var root = Win32RadialNative.GetAncestor(hwnd, Win32RadialNative.GaRoot);
        if (root == 0) return;
        if (_snapshots.TryGetValue(root, out var existing) && nowMs - existing.AtMs < SnapshotReuseMs) return;
        _snapshots[root] = new Snapshot(Classify(root, out var category), category, nowMs);
    }

    private bool Classify(nint root, out RadialTargetCategory category)
    {
        category = RadialTargetCategory.Normal;
        if (!Win32RadialNative.IsWindow(root) || !Win32RadialNative.IsWindowVisible(root)) return false;
        Win32RadialNative.GetWindowThreadProcessId(root, out var processId);
        if (processId == 0) return false;
        if (processId == _selfProcessId)
        {
            // QBox 桌面整理画布和格子优先保护原有拖动；其他自身窗口按普通应用处理。
            if (DesktopOrganizationWindowMarker.IsMarked(root)) category = RadialTargetCategory.QBoxDesktopOrganization;
            return true;
        }
        if (!TryGetProcessInfo((int)processId, out var elevated, out var processName)) return false;
        // 权限未知或目标更高且当前进程未提升时不能可靠回放，按不允许接管处理。
        if (elevated && !_selfElevated) return false;
        if (string.Equals(processName, "explorer.exe", StringComparison.OrdinalIgnoreCase))
        {
            var className = GetWindowClassName(root);
            category = className is "Progman" or "WorkerW" ? RadialTargetCategory.Desktop : RadialTargetCategory.Explorer;
            return true;
        }
        if (BrowserProcessNames.Contains(processName)) category = RadialTargetCategory.Browser;
        return true;
    }

    private static string GetWindowClassName(nint hwnd)
    {
        var buffer = new char[128];
        var length = Win32RadialNative.GetClassNameW(hwnd, buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, length) : "";
    }

    private static bool TryGetProcessInfo(int processId, out bool elevated, out string processName)
    {
        elevated = false;
        processName = "";
        if (processId <= 0) return false;
        var process = Win32RadialNative.OpenProcess(Win32RadialNative.ProcessQueryLimitedInformation, false, (uint)processId);
        if (process == 0) return false;
        try
        {
            if (!Win32RadialNative.OpenProcessToken(process, Win32RadialNative.TokenQuery, out var token)) return false;
            try
            {
                var buffer = new byte[4];
                if (!Win32RadialNative.GetTokenInformation(token, Win32RadialNative.TokenElevation, buffer, buffer.Length, out _))
                    return false;
                elevated = BitConverter.ToInt32(buffer, 0) != 0;
            }
            finally { Win32RadialNative.CloseHandle(token); }
            var nameBuffer = new char[260];
            var size = (uint)nameBuffer.Length;
            if (!Win32RadialNative.QueryFullProcessImageNameW(process, 0, nameBuffer, ref size)) return false;
            processName = Path.GetFileName(new string(nameBuffer, 0, (int)size));
            return true;
        }
        finally { Win32RadialNative.CloseHandle(process); }
    }

    public nint GetForegroundWindow() => Win32RadialNative.GetForegroundWindow();

    public nint HitTestWindow(int x, int y) => Win32RadialWindowHelpers.HitTestRoot(x, y);

    public bool IsWindow(nint hwnd) => hwnd != 0 && Win32RadialNative.IsWindow(hwnd);

    public bool IsTargetEligible(nint hwnd)
    {
        if (hwnd == 0) return false;
        var root = Win32RadialNative.GetAncestor(hwnd, Win32RadialNative.GaRoot);
        if (root == 0) return false;
        if (!_snapshots.TryGetValue(root, out var snapshot)) return false;
        return RadialClock.MonotonicNowMs - snapshot.AtMs <= SnapshotMaxAgeMs && snapshot.Eligible;
    }

    public bool IsRightButtonSwapped() => Win32RadialNative.GetSystemMetrics(Win32RadialNative.SmSwapButton) != 0;

    public bool IsAnyModifierDown() =>
        Down(0x10) || Down(0x11) || Down(0x12) || Down(0xa0) || Down(0xa1) || Down(0xa2) || Down(0xa3) ||
        Down(0xa4) || Down(0xa5) || Down(0x5b) || Down(0x5c);

    public bool IsAnyOtherMouseButtonDown() =>
        Down(0x01) || Down(0x04) || Down(0x05) || Down(0x06);

    public bool IsAnyMouseButtonDown() =>
        Down(0x01) || Down(0x02) || Down(0x04) || Down(0x05) || Down(0x06);

    public bool IsShiftAltWinDown() =>
        Down(0x10) || Down(0x12) || Down(0xa0) || Down(0xa1) || Down(0xa4) || Down(0xa5) || Down(0x5b) || Down(0x5c);

    public int GetPressedControlSides()
    {
        // 仅用左右 Ctrl 键码区分侧别；通用 0x11 不能推断另一侧。
        var sides = 0;
        if (Down(0xa2)) sides |= ControlHoldDetector.LeftControl;
        if (Down(0xa3)) sides |= ControlHoldDetector.RightControl;
        return sides;
    }

    public bool HasMouseCapture()
    {
        var foreground = Win32RadialNative.GetForegroundWindow();
        if (foreground == 0) return false;
        var threadId = Win32RadialNative.GetWindowThreadProcessId(foreground, out _);
        if (threadId == 0) return true;
        var info = new Win32RadialNative.GuiThreadInfo { CbSize = Marshal.SizeOf<Win32RadialNative.GuiThreadInfo>() };
        if (!Win32RadialNative.GetGUIThreadInfo(threadId, ref info)) return true;
        return info.HwndCapture != 0;
    }

    public bool IsPointInsideRadialPanel(int x, int y) => _panelHitTest?.Invoke(x, y) ?? false;

    public RadialTargetCategory GetTargetCategory(nint hwnd)
    {
        if (hwnd == 0) return RadialTargetCategory.Normal;
        var root = Win32RadialNative.GetAncestor(hwnd, Win32RadialNative.GaRoot);
        if (root == 0) return RadialTargetCategory.Normal;
        return _snapshots.TryGetValue(root, out var snapshot) ? snapshot.Category : RadialTargetCategory.Normal;
    }

    public (int X, int Y) GetCursorPosition() =>
        Win32RadialNative.GetCursorPos(out var point) ? (point.X, point.Y) : (0, 0);

    private static bool Down(int virtualKey) => (Win32RadialNative.GetAsyncKeyState(virtualKey) & 0x8000) != 0;
}

/// <summary>SendInput 右键回放：使用自有 dwExtraInfo 标记，返回实际成功插入数量。</summary>
internal static class Win32RightButtonReplayer
{
    /// <summary>自有回放标记，便于调试追踪与识别注入事件。</summary>
    public const nuint ExtraInfoMarker = 0x5142_5244;

    public static int Send(RadialReplayKind kind)
    {
        var count = kind switch
        {
            RadialReplayKind.RightDownUp => 2,
            RadialReplayKind.RightDownOnly or RadialReplayKind.RightUpOnly => 1,
            _ => 0
        };
        if (count == 0) return 0;
        var inputs = new Win32RadialNative.Input[2];
        var index = 0;
        if (kind is RadialReplayKind.RightDownUp or RadialReplayKind.RightDownOnly)
            inputs[index++] = MakeMouse(Win32RadialNative.MouseEventRightDown);
        if (kind is RadialReplayKind.RightDownUp or RadialReplayKind.RightUpOnly)
            inputs[index++] = MakeMouse(Win32RadialNative.MouseEventRightUp);
        var inserted = Win32RadialNative.SendInput((uint)index, inputs, Marshal.SizeOf<Win32RadialNative.Input>());
        return inserted > (uint)index ? index : (int)inserted;
    }

    private static Win32RadialNative.Input MakeMouse(uint flags) => new()
    {
        Type = Win32RadialNative.InputMouse,
        Data = new Win32RadialNative.InputUnion
        {
            Mouse = new Win32RadialNative.MouseInput { Flags = flags, ExtraInfo = ExtraInfoMarker }
        }
    };
}

internal static class Win32RadialWindowHelpers
{
    public static nint HitTestRoot(int x, int y)
    {
        var child = Win32RadialNative.WindowFromPoint(new Win32RadialNative.Point { X = x, Y = y });
        if (child == 0) return 0;
        var root = Win32RadialNative.GetAncestor(child, Win32RadialNative.GaRoot);
        return root != 0 ? root : child;
    }
}
