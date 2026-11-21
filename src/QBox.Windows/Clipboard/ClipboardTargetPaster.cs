using System.Runtime.InteropServices;

namespace QBox.Windows.Clipboard;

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

    public static void RestoreFocus(nint targetWindow)
    {
        if (targetWindow == 0 || !IsWindow(targetWindow)) return;
        var currentThread = GetCurrentThreadId();
        var targetThread = GetWindowThreadProcessId(targetWindow, out _);
        if (targetThread != 0 && targetThread != currentThread && AttachThreadInput(currentThread, targetThread, true))
        {
            try
            {
                BringWindowToTop(targetWindow);
                SetForegroundWindow(targetWindow);
            }
            finally { AttachThreadInput(currentThread, targetThread, false); }
        }
        else
        {
            BringWindowToTop(targetWindow);
            SetForegroundWindow(targetWindow);
        }
    }

    public static void PasteToWindow(nint targetWindow)
    {
        RestoreFocus(targetWindow);
        WaitModifiersReleased();
        SendCtrlV();
    }

    private static void WaitModifiersReleased()
    {
        // Shift+Enter 等操作后若物理修饰键尚未抬起，直接发送 Ctrl+V 会被目标窗口识别成 Ctrl+Shift+V。
        for (var i = 0; i < 15; i++)
        {
            if (!IsDown(0x10) && !IsDown(0x12) && !IsDown(0x5b) && !IsDown(0x5c) && !IsDown(0x11))
                break;
            Thread.Sleep(10);
        }
        Thread.Sleep(25);
    }

    private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static void SendCtrlV()
    {
        const ushort vkControl = 0x11;
        const ushort vkV = 0x56;
        const uint keyUp = 0x0002;
        var inputs = new[]
        {
            KeyInput(vkControl, 0),
            KeyInput(vkV, 0),
            KeyInput(vkV, keyUp),
            KeyInput(vkControl, keyUp)
        };
        _ = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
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
