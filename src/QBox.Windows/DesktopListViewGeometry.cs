using Microsoft.Win32.SafeHandles;
using QBox.Core.Organization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace QBox.Windows;

[SupportedOSPlatform("windows")]
internal sealed class DesktopListViewGeometry : IDisposable
{
    private readonly nint _window;
    private readonly SafeProcessHandle _process;
    private readonly nint _buffer;
    private readonly int _left;
    private readonly int _top;
    private bool _timedOut;
    private static readonly nuint RectSize = (nuint)Marshal.SizeOf<NativeRect>();

    private DesktopListViewGeometry(nint window, SafeProcessHandle process, nint buffer, int left, int top) =>
        (_window, _process, _buffer, _left, _top) = (window, process, buffer, left, top);

    internal static DesktopListViewGeometry? Open(nint window, int clientLeft, int clientTop)
    {
        if (GetWindowThreadProcessId(window, out var pid) == 0) return null;
        // LVM_GETITEMRECT 的参数在 Explorer 地址空间内。只分配一块 RECT 缓冲区供本次读取使用。
        var process = OpenProcess(0x0038, false, pid);
        if (!process.IsInvalid)
        {
            var buffer = VirtualAllocEx(process, 0, RectSize, 0x3000, 4);
            if (buffer != 0) return new(window, process, buffer, clientLeft, clientTop);
        }
        process.Dispose();
        return null;
    }

    internal DesktopNativeBounds? Read(int index, int anchorX, int anchorY, int iconSize)
    {
        if (!ReadRect(index, 1, out var glyph) || !ReadRect(index, 2, out var label)) return null;
        // 核对 ListView 行与 COM 图标坐标，避免 Explorer 正在排序时裁到其他项目。
        var x = anchorX + iconSize / 2 - _left;
        var y = anchorY + iconSize / 2 - _top;
        if (x < glyph.Left || x >= glyph.Right || y < glyph.Top || y >= glyph.Bottom) return null;
        FenceBounds ToScreen(NativeRect rect) => new(rect.Left + _left, rect.Top + _top, rect.Right + _left, rect.Bottom + _top);
        return new(ToScreen(glyph), ToScreen(label));
    }

    private bool ReadRect(int index, int kind, out NativeRect rect)
    {
        rect = default;
        var query = new NativeRect { Left = kind };
        if (_timedOut || !WriteProcessMemory(_process, _buffer, in query, RectSize, out var written) || written != RectSize) return false;
        if (SendMessageTimeout(_window, 0x100e, index, _buffer, 0x0003, 350, out var result) == 0)
        {
            _timedOut = true;
            return false;
        }
        return result != 0 && ReadProcessMemory(_process, _buffer, out rect, RectSize, out var read) && read == RectSize;
    }

    public void Dispose()
    {
        // 超时不能证明 Explorer 不会继续处理消息，此时由进程退出时回收缓冲区。
        if (!_timedOut) VirtualFreeEx(_process, _buffer, 0, 0x8000);
        _process.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint process);
    [DllImport("kernel32.dll")] private static extern nint VirtualAllocEx(SafeProcessHandle process, nint address, nuint size, uint allocation, uint protection);
    [DllImport("kernel32.dll")] private static extern bool VirtualFreeEx(SafeProcessHandle process, nint address, nuint size, uint freeType);
    [DllImport("kernel32.dll")] private static extern bool WriteProcessMemory(SafeProcessHandle process, nint address, in NativeRect value, nuint size, out nuint written);
    [DllImport("kernel32.dll")] private static extern bool ReadProcessMemory(SafeProcessHandle process, nint address, out NativeRect value, nuint size, out nuint read);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern nint SendMessageTimeout(nint window, uint message, nint wParam, nint lParam, uint flags, uint timeout, out nint result);
}
