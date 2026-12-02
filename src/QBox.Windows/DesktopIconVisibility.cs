using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace QBox.Windows;

[SupportedOSPlatform("windows")]
public sealed class DesktopIconVisibility : IDisposable
{
    private readonly EventWaitHandle _release;
    private readonly Process _guard;
    public nint Target { get; }
    public bool Alive => !_guard.HasExited;

    private DesktopIconVisibility(nint target, EventWaitHandle release, Process guard)
    {
        Target = target;
        _release = release;
        _guard = guard;
    }

    public static nint FindIconList()
    {
        var shell = GetShellWindow();
        if (shell == 0) return 0;
        GetWindowThreadProcessId(shell, out var explorer);
        var seen = new HashSet<nint>();
        for (var window = GetTopWindow(0); window != 0 && seen.Add(window); window = GetWindow(window, 2))
        {
            GetWindowThreadProcessId(window, out var owner);
            if (owner != explorer) continue;
            var view = FindWindowEx(window, 0, "SHELLDLL_DefView", null);
            if (view == 0) continue;
            var list = FindWindowEx(view, 0, "SysListView32", null);
            if (list != 0) return list;
        }
        return 0;
    }

    public static bool IsNativeVisible(nint target) => target != 0 && IsWindowVisible(target);

    public static int ReadIconCount(nint target) =>
        target != 0 && SendMessageTimeout(target, 0x1004, 0, 0, 0x0002, 500, out var count) != 0 &&
        count >= 0 && count <= int.MaxValue ? (int)count : -1;

    public static DesktopIconVisibility? Start(nint target, string executable)
    {
        if (target == 0 || FindIconList() != target || !IsWindowVisible(target)) return null;
        using var owner = Process.GetCurrentProcess();
        var id = Guid.NewGuid().ToString("N");
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, Ready(id));
        var release = new EventWaitHandle(false, EventResetMode.ManualReset, Release(id));
        Process? guard = null;
        var handedOff = false;
        try
        {
            var launch = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden };
            launch.ArgumentList.Add("--desktop-icon-guard");
            launch.ArgumentList.Add(id);
            launch.ArgumentList.Add(owner.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            launch.ArgumentList.Add(owner.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
            launch.ArgumentList.Add(((long)target).ToString(System.Globalization.CultureInfo.InvariantCulture));
            guard = Process.Start(launch);
            if (guard == null || !ready.WaitOne(TimeSpan.FromSeconds(3.5)) || guard.HasExited || IsWindowVisible(target)) return null;
            handedOff = true;
            return new(target, release, guard);
        }
        finally
        {
            if (!handedOff)
            {
                release.Set();
                guard?.Dispose();
                release.Dispose();
            }
        }
    }

    public static int RunGuard(string[] args)
    {
        if (args.Length != 5 || !Guid.TryParseExact(args[1], "N", out _) ||
            !int.TryParse(args[2], out var pid) || !long.TryParse(args[3], out var started) ||
            !long.TryParse(args[4], out var value) || value == 0) return 2;
        var target = (nint)value;
        try
        {
            using var parent = Process.GetProcessById(pid);
            using var self = Process.GetCurrentProcess();
            if (parent.SessionId != self.SessionId || parent.StartTime.ToUniversalTime().Ticks != started ||
                !string.Equals(parent.MainModule?.FileName, self.MainModule?.FileName, StringComparison.OrdinalIgnoreCase)) return 2;
            using var ready = EventWaitHandle.OpenExisting(Ready(args[1]));
            using var release = EventWaitHandle.OpenExisting(Release(args[1]));
            if (release.WaitOne(0) || parent.HasExited || FindIconList() != target || !IsWindowVisible(target)) return 2;
            // 仅临时隐藏当前 Explorer 的图标列表，不改变隐藏图标设置、图标坐标或文件。
            if (!ShowWindowAsync(target, 0)) return 2;
            try
            {
                for (var attempt = 0; attempt < 25 && IsWindowVisible(target); attempt++)
                    if (release.WaitOne(30) || parent.HasExited) return 0;
                if (IsWindowVisible(target)) return 2;
                ready.Set();
                while (!parent.HasExited && !release.WaitOne(180)) { }
                return 0;
            }
            finally
            {
                if (FindIconList() == target && !IsWindowVisible(target)) ShowWindowAsync(target, 4);
            }
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or WaitHandleCannotBeOpenedException
                                       or System.ComponentModel.Win32Exception or UnauthorizedAccessException) { return 2; }
    }

    public void Dispose()
    {
        _release.Set();
        _guard.WaitForExit(850);
        _release.Dispose();
        _guard.Dispose();
    }

    private static string Ready(string id) => @"Local\QBox.DesktopIcons.Ready." + id;
    private static string Release(string id) => @"Local\QBox.DesktopIcons.Release." + id;

    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern nint GetTopWindow(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindowEx(nint parent, nint after, string className, string? name);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern nint SendMessageTimeout(nint window, uint message, nint wParam, nint lParam,
        uint flags, uint timeout, out nint result);
}
