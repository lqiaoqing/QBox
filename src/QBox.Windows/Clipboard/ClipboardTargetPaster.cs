using System.Runtime.InteropServices;

namespace QBox.Windows.Clipboard;

/// <summary>
/// 快捷粘贴注入结果，便于上层区分目标失效、剪贴板变更与取消。
/// </summary>
public enum ClipboardPasteStatus
{
    Injected = 0,
    TargetUnavailable = 1,
    ClipboardChanged = 2,
    Cancelled = 3,
    FocusFailed = 4,
    ModifiersHeld = 5,
    InputFailed = 6
}

/// <summary>
/// 记录唤起剪贴板面板前的前台窗口与输入光标坐标，并在选择条目后归还焦点与注入粘贴快捷键。
/// </summary>
public static class ClipboardTargetPaster
{
    public readonly record struct TargetAnchor(nint WindowHandle, int ScreenX, int ScreenY, bool HasCaret);

    public static TargetAnchor CaptureTarget()
    {
        var foreground = GetForegroundWindow();
        if (foreground != 0)
        {
            var thread = GetWindowThreadProcessId(foreground, out _);
            var gui = new GuiThreadInfo { cbSize = Marshal.SizeOf<GuiThreadInfo>() };
            if (thread != 0 && GetGUIThreadInfo(thread, ref gui) && gui.hwndCaret != 0)
            {
                var pt = new Point { X = gui.rcCaret.Left, Y = gui.rcCaret.Bottom };
                if (ClientToScreen(gui.hwndCaret, ref pt))
                    return new(foreground, pt.X, pt.Y, true);
            }
        }
        GetCursorPos(out var cursor);
        return new(foreground, cursor.X, cursor.Y, false);
    }

    public static bool RestoreFocus(nint targetWindow)
    {
        if (targetWindow == 0 || !IsWindow(targetWindow) || !IsWindowVisible(targetWindow) || IsIconic(targetWindow))
            return false;
        if (GetForegroundWindow() == targetWindow) return true;
        bool requested;
        var currentThread = GetCurrentThreadId();
        var targetThread = GetWindowThreadProcessId(targetWindow, out _);
        if (targetThread != 0 && targetThread != currentThread && AttachThreadInput(currentThread, targetThread, true))
        {
            try
            {
                BringWindowToTop(targetWindow);
                requested = SetForegroundWindow(targetWindow);
            }
            finally { AttachThreadInput(currentThread, targetThread, false); }
        }
        else
        {
            BringWindowToTop(targetWindow);
            requested = SetForegroundWindow(targetWindow);
        }
        // 前台切换可能在目标线程处理消息后才完成。
        if (!requested) return GetForegroundWindow() == targetWindow;
        for (var attempt = 0; attempt < 12 && GetForegroundWindow() != targetWindow; attempt++)
            Thread.Sleep(10);
        return GetForegroundWindow() == targetWindow;
    }

    public static bool PasteToWindow(nint targetWindow) =>
        PasteToWindow(targetWindow, expectedClipboardSequence: 0, shouldContinue: null) == ClipboardPasteStatus.Injected;

    /// <summary>
    /// 恢复目标窗口焦点并等待修饰键释放后，在注入 Ctrl+V 前再次核对目标窗口、剪贴板序列号与取消标记。
    /// </summary>
    public static ClipboardPasteStatus PasteToWindow(
        nint targetWindow,
        uint expectedClipboardSequence,
        Func<bool>? shouldContinue = null)
    {
        if (shouldContinue?.Invoke() == false) return ClipboardPasteStatus.Cancelled;
        if (targetWindow == 0 || !IsWindow(targetWindow) || !IsWindowVisible(targetWindow) || IsIconic(targetWindow))
            return ClipboardPasteStatus.TargetUnavailable;
        if (!RestoreFocus(targetWindow)) return ClipboardPasteStatus.FocusFailed;
        if (!WaitModifiersReleased()) return ClipboardPasteStatus.ModifiersHeld;
        if (shouldContinue?.Invoke() == false) return ClipboardPasteStatus.Cancelled;
        if (!IsWindow(targetWindow) || GetForegroundWindow() != targetWindow)
            return ClipboardPasteStatus.TargetUnavailable;
        if (expectedClipboardSequence != 0 && NativeClipboard.GetSequenceNumber() != expectedClipboardSequence)
            return ClipboardPasteStatus.ClipboardChanged;
        return SendControlKey(0x56) ? ClipboardPasteStatus.Injected : ClipboardPasteStatus.InputFailed;
    }

    internal static bool IsForeground(nint window) => GetForegroundWindow() == window;

    internal static bool NonControlShortcutKeyIsDown(ushort shortcutKey) =>
        IsDown(0x10) || IsDown(0x12) || IsDown(0x5b) || IsDown(0x5c)
        || (shortcutKey != 0 && IsDown(shortcutKey));

    internal static bool TryCopyToClipboard(nint window, ushort shortcutKey)
    {
        if (!IsForeground(window) || NonControlShortcutKeyIsDown(shortcutKey)) return false;
        // 用户按 Ctrl+2 时手指可能仍按着 Ctrl，此时直接补发 C 键即可触发 Ctrl+C，避免等待 Ctrl 抬起导致超时。
        return IsDown(0x11) ? SendKey(0x43) : SendControlKey(0x43);
    }

    private static bool WaitModifiersReleased()
    {
        // Shift+Enter 等操作后若物理修饰键尚未抬起，直接发送 Ctrl+V 会被目标窗口识别成 Ctrl+Shift+V。
        for (var i = 0; i < 15; i++)
        {
            if (!NonControlShortcutKeyIsDown(0) && !IsDown(0x11))
                return true;
            Thread.Sleep(10);
        }
        return false;
    }

    private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static bool SendKey(ushort key)
    {
        const uint keyUp = 0x0002;
        var inputs = new[]
        {
            KeyInput(key, 0),
            KeyInput(key, keyUp)
        };
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) == inputs.Length;
    }

    private static bool SendControlKey(ushort key)
    {
        const ushort vkControl = 0x11;
        const uint keyUp = 0x0002;
        var inputs = new[]
        {
            KeyInput(vkControl, 0),
            KeyInput(key, 0),
            KeyInput(key, keyUp),
            KeyInput(vkControl, keyUp)
        };
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) == inputs.Length;
    }

    private static Input KeyInput(ushort vk, uint flags) => new()
    {
        Type = 1,
        Union = new InputUnion { Keyboard = new KeyboardInput { VirtualKey = vk, Flags = flags } }
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int cbSize;
        public uint flags;
        public nint hwndActive;
        public nint hwndFocus;
        public nint hwndCapture;
        public nint hwndMenuOwner;
        public nint hwndMoveSize;
        public nint hwndCaret;
        public Rect rcCaret;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input { public uint Type; public InputUnion Union; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public HardwareInput Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput { public int X; public int Y; public uint Data; public uint Flags; public uint Time; public nint ExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput { public ushort VirtualKey; public ushort ScanCode; public uint Flags; public uint Time; public nint ExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct HardwareInput { public uint Msg; public ushort ParamL; public ushort ParamH; }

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
    private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(nint hwnd, ref Point point);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [System.Runtime.InteropServices.MarshalAs(UnmanagedType.Bool)] bool attach);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(nint hwnd);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
