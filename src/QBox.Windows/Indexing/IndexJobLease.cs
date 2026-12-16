using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace QBox.Windows.Indexing;

// GUI 在整个任务期间持有租约，进程退出时由 Windows 释放。休眠、调度延迟和时钟回拨均不会释放句柄。
public static class IndexJobLease
{
    public static FileStream Acquire(string directory) =>
        new(Path.Combine(directory, "lease"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);

    public static bool IsHeld(string directory)
    {
        // 正常情况下写句柄始终存在，直接检查共享冲突，避免后台每秒抛出一次托管异常。
        using var probe = CreateFileW(Path.Combine(directory, "lease"), 0x80000000, FileShare.Read, 0, FileMode.Open, 0, 0);
        if (!probe.IsInvalid) return false;
        var error = Marshal.GetLastPInvokeError();
        return error switch
        {
            32 => true,
            2 or 3 => false,
            _ => throw new IOException($"无法检查索引任务租约，Windows 错误 {error}")
        };
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
        FileMode creation, uint flags, nint template);
}
