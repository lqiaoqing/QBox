using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace QBox.Windows;

[SupportedOSPlatform("windows")]
public sealed class NativeDesktopGuard : IDisposable
{
    private const int SwHide = 0;
    private const int SwShow = 5;
    private const string OwnerProperty = "QBox.DesktopHost.Owner";
    private readonly EventWaitHandle _release;
    private readonly Process _guard;
    public nint Target { get; }
    public bool Alive => !_guard.HasExited;

    private NativeDesktopGuard(nint target, EventWaitHandle release, Process guard) =>
        (Target, _release, _guard) = (target, release, guard);

    public static NativeDesktopGuard Start(nint target)
    {
        if (target == 0 || FindIconList() != target || !IsWindowVisible(target))
            throw new IOException("Explorer 已更换图标窗口，或 Windows 桌面图标原本就处于隐藏状态。");
        var id = Guid.NewGuid().ToString("N");
        using var parent = Process.GetCurrentProcess();
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(id, "Ready"));
        var release = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(id, "Release"));
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "QBox.DesktopGuard.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        start.ArgumentList.Add("--desktop-icon-guard");
        start.ArgumentList.Add(id);
        start.ArgumentList.Add(parent.Id.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(parent.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(((long)target).ToString(CultureInfo.InvariantCulture));
        Process? child = null;
        var attached = false;
        try
        {
            child = Process.Start(start);
            if (child == null) throw new IOException("无法启动桌面图标守护进程。");
            using var exited = new ProcessWait(child);
            var signaled = WaitHandle.WaitAny([ready, exited], TimeSpan.FromSeconds(6));
            if (signaled != 0 || child.HasExited || IsWindowVisible(target) || GetPropW(target, OwnerProperty) != child.Id)
                throw new IOException(child.HasExited ? $"桌面图标守护进程未能接管（退出码 {child.ExitCode}）。" :
                    "桌面图标守护进程未确认接管。");
            attached = true;
            return new(target, release, child);
        }
        finally
        {
            if (!attached)
            {
                release.Set();
                child?.Dispose();
                release.Dispose();
            }
        }
    }

    public static int Run(string[] args)
    {
        if (args.Length != 5 || args[0] != "--desktop-icon-guard" || !Guid.TryParseExact(args[1], "N", out _) ||
            !int.TryParse(args[2], out var pid) || !long.TryParse(args[3], out var started) ||
            !long.TryParse(args[4], out var window) || window == 0) return 2;
        var target = (nint)window;
        try
        {
            using var parent = Process.GetProcessById(pid);
            using var self = Process.GetCurrentProcess();
            if (parent.SessionId != self.SessionId || parent.StartTime.ToUniversalTime().Ticks != started ||
                !string.Equals(Path.GetDirectoryName(parent.MainModule?.FileName), AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase)) return 3;
            using var ready = EventWaitHandle.OpenExisting(EventName(args[1], "Ready"));
            using var release = EventWaitHandle.OpenExisting(EventName(args[1], "Release"));
            GetWindowThreadProcessId(target, out var explorerId);
            if (explorerId == 0 || FindIconList() != target) return 4;
            using var explorer = Process.GetProcessById((int)explorerId);
            using var parentExited = new ProcessWait(parent);
            using var explorerExited = new ProcessWait(explorer);
            using var lease = new Mutex(false, @"Local\QBox.DesktopHost.Lease");
            try { if (!lease.WaitOne(0)) return 5; }
            catch (AbandonedMutexException) { }
            try
            {
                if (release.WaitOne(0) || parentExited.WaitOne(0) || explorerExited.WaitOne(0) ||
                    FindIconList() != target || !IsWindowVisible(target) || GetPropW(target, OwnerProperty) != 0 ||
                    !SetPropW(target, OwnerProperty, self.Id)) return 6;
                try
                {
                    ShowWindow(target, SwHide);
                    if (IsWindowVisible(target)) return 7;
                    ready.Set();
                    // 原生进程句柄在强杀时也会被置为有信号，恢复路径无需轮询。
                    WaitHandle.WaitAny([release, parentExited, explorerExited]);
                    return 0;
                }
                finally
                {
                    // 只撤销本次实际接管的图标窗口，Explorer 重启后的新窗口保留自己的显示状态。
                    if (!explorerExited.WaitOne(0) && GetPropW(target, OwnerProperty) == self.Id)
                    {
                        ShowWindow(target, SwShow);
                        RemovePropW(target, OwnerProperty);
                    }
                }
            }
            finally { lease.ReleaseMutex(); }
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or
            System.ComponentModel.Win32Exception or UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        { return 8; }
    }

    public void Dispose()
    {
        _release.Set();
        _guard.WaitForExit(1000);
        _guard.Dispose();
        _release.Dispose();
    }

    public static nint FindDefView()
    {
        var host = FindShellHost();
        return host != 0 ? FindWindowEx(host, 0, "SHELLDLL_DefView", null) : 0;
    }

    public static bool IsIconListVisible(nint target) => target != 0 && IsWindowVisible(target);

    public static nint FindIconList()
    {
        var view = FindDefView();
        return view != 0 ? FindWindowEx(view, 0, "SysListView32", null) : 0;
    }

    internal static nint FindShellHost()
    {
        var shell = GetShellWindow();
        if (shell == 0) return 0;
        GetWindowThreadProcessId(shell, out var explorer);
        var seen = new HashSet<nint>();
        for (var window = GetTopWindow(0); window != 0 && seen.Add(window); window = GetWindow(window, 2))
        {
            GetWindowThreadProcessId(window, out var owner);
            if (owner == explorer && FindWindowEx(window, 0, "SHELLDLL_DefView", null) != 0) return window;
        }
        return 0;
    }

    public static int ReadIconCount(nint target) =>
        target != 0 && SendMessageTimeoutW(target, 0x1004, 0, 0, 0x0002, 500, out var count) != 0 &&
        count >= 0 && count <= int.MaxValue ? (int)count : -1;

    private static string EventName(string id, string purpose) => $@"Local\QBox.DesktopHost.{purpose}.{id}";

    private sealed class ProcessWait : WaitHandle
    {
        // Process 拥有句柄，等待对象只借用它；调用方释放顺序与构造顺序相反。
        public ProcessWait(Process process) => SafeWaitHandle = new SafeWaitHandle(process.Handle, ownsHandle: false);
    }

    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern nint GetTopWindow(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindowEx(nint parent, nint after, string className, string? name);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint GetPropW(nint window, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool SetPropW(nint window, string name, nint value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint RemovePropW(nint window, string name);
    [DllImport("user32.dll")] private static extern nint SendMessageTimeoutW(nint window, uint message, nint wp, nint lp,
        uint flags, uint timeout, out nint result);
}
