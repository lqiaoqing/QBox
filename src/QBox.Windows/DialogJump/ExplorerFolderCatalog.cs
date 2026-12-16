using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using QBox.Core.DialogJump;

namespace QBox.Windows.DialogJump;

/// <summary>
/// 通过 Shell.Application COM 枚举当前打开的文件资源管理器窗口/标签页路径，并按窗口 Z-Order（最近操作优先）排序。
/// </summary>
[SupportedOSPlatform("windows")]
public static class ExplorerFolderCatalog
{
    private static readonly Guid SidSTopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
    private static readonly Guid IidIShellBrowser = new("000214E2-0000-0000-C000-000000000046");

    /// <summary>
    /// 异步安全枚举当前打开的资源管理器本地文件夹，带超时保护防止资源管理器卡顿时拖慢界面。
    /// </summary>
    public static Task<IReadOnlyList<string>> GetOpenFoldersAsync(int timeoutMs = 450)
    {
        var tcs = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                tcs.TrySetResult(GetOpenFoldersCore());
            }
            catch (Exception)
            {
                tcs.TrySetResult([]);
            }
        })
        {
            IsBackground = true,
            Name = "QBox.ExplorerCatalog"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        return WaitWithTimeoutAsync(tcs.Task, timeoutMs);
    }

    private static async Task<IReadOnlyList<string>> WaitWithTimeoutAsync(Task<IReadOnlyList<string>> task, int timeoutMs)
    {
        var completed = await Task.WhenAny(task, Task.Delay(timeoutMs)).ConfigureAwait(false);
        return ReferenceEquals(completed, task) ? await task.ConfigureAwait(false) : [];
    }

    private static IReadOnlyList<string> GetOpenFoldersCore()
    {
        var shellType = Type.GetTypeFromProgID("Shell.Application");
        if (shellType == null) return [];

        object? shellObj = null;
        object? windowsObj = null;
        try
        {
            shellObj = Activator.CreateInstance(shellType);
            if (shellObj == null) return [];

            dynamic shell = shellObj;
            windowsObj = shell.Windows();
            if (windowsObj == null) return [];

            dynamic windows = windowsObj;
            int count = windows.Count;
            if (count <= 0) return [];

            var zOrder = BuildExplorerZOrderMap();
            var activeTabByCabinet = new Dictionary<nint, nint>();
            foreach (var cabinet in zOrder.Keys)
            {
                // Win11 多标签资源管理器中，首个 ShellTabWindowClass 即当前可见的活动标签页。
                var activeTab = FindWindowExW(cabinet, 0, "ShellTabWindowClass", null);
                if (activeTab != 0) activeTabByCabinet[cabinet] = activeTab;
            }

            var discovered = new List<(int ZRank, bool IsActiveTab, int Order, string Path)>();
            for (var i = 0; i < count; i++)
            {
                object? itemObj = null;
                try
                {
                    itemObj = windows.Item(i);
                    if (itemObj == null) continue;
                    dynamic item = itemObj;

                    object rawHwnd = item.HWND;
                    nint hwnd = rawHwnd is int i32 ? (nint)(uint)i32 : (nint)Convert.ToInt64(rawHwnd);
                    if (!zOrder.TryGetValue(hwnd, out var rank)) continue;

                    string? url = item.LocationURL as string;
                    var localPath = TryExtractLocalPath(url);
                    if (localPath.Length == 0)
                        localPath = TryExtractDocumentPath(item);
                    if (localPath.Length == 0 || !Directory.Exists(localPath)) continue;

                    var isActiveTab = false;
                    if (activeTabByCabinet.TryGetValue(hwnd, out var expectedTab))
                        isActiveTab = TryGetTabWindowHandle(itemObj) == expectedTab;

                    discovered.Add((rank, isActiveTab, i, localPath));
                }
                catch (COMException)
                {
                }
                catch (InvalidCastException)
                {
                }
                finally
                {
                    if (itemObj != null && Marshal.IsComObject(itemObj))
                        Marshal.ReleaseComObject(itemObj);
                }
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ordered = new List<string>(discovered.Count);
            foreach (var entry in discovered
                .OrderBy(x => x.ZRank)
                .ThenByDescending(x => x.IsActiveTab)
                .ThenBy(x => x.Order))
            {
                if (seen.Add(entry.Path))
                    ordered.Add(entry.Path);
            }
            return ordered;
        }
        catch (COMException)
        {
            return [];
        }
        finally
        {
            if (windowsObj != null && Marshal.IsComObject(windowsObj))
                Marshal.ReleaseComObject(windowsObj);
            if (shellObj != null && Marshal.IsComObject(shellObj))
                Marshal.ReleaseComObject(shellObj);
        }
    }

    private static string TryExtractDocumentPath(dynamic webBrowser)
    {
        object? docObj = null;
        object? folderObj = null;
        object? selfObj = null;
        try
        {
            // 部分系统已知文件夹（如桌面/下载/OneDrive）的 LocationURL 可能为空，兜底读取 Document.Folder.Self.Path。
            docObj = webBrowser.Document;
            if (docObj == null) return "";
            dynamic doc = docObj;
            folderObj = doc.Folder;
            if (folderObj == null) return "";
            dynamic folder = folderObj;
            selfObj = folder.Self;
            if (selfObj == null) return "";
            dynamic self = selfObj;
            string? raw = self.Path as string;
            if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith("::", StringComparison.Ordinal))
                return "";
            return DialogJumpRules.NormalizeDirectoryPath(raw);
        }
        catch (COMException)
        {
            return "";
        }
        catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return "";
        }
        finally
        {
            if (selfObj != null && Marshal.IsComObject(selfObj)) Marshal.ReleaseComObject(selfObj);
            if (folderObj != null && Marshal.IsComObject(folderObj)) Marshal.ReleaseComObject(folderObj);
            if (docObj != null && Marshal.IsComObject(docObj)) Marshal.ReleaseComObject(docObj);
        }
    }

    private static string TryExtractLocalPath(string? locationUrl)
    {
        if (string.IsNullOrWhiteSpace(locationUrl) ||
            !locationUrl.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return "";
        try
        {
            var uri = new Uri(locationUrl);
            if (!uri.IsFile) return "";
            return DialogJumpRules.NormalizeDirectoryPath(uri.LocalPath);
        }
        catch (UriFormatException)
        {
            return "";
        }
    }

    private static Dictionary<nint, int> BuildExplorerZOrderMap()
    {
        var map = new Dictionary<nint, int>();
        var rank = 0;
        for (var hwnd = GetTopWindow(0); hwnd != 0; hwnd = GetWindow(hwnd, 2))
        {
            var cls = GetClassName(hwnd);
            if (string.Equals(cls, "CabinetWClass", StringComparison.Ordinal) ||
                string.Equals(cls, "ExploreWClass", StringComparison.Ordinal))
            {
                map.TryAdd(hwnd, rank++);
            }
        }
        return map;
    }

    private static nint TryGetTabWindowHandle(object webBrowserObj)
    {
        if (webBrowserObj is not IServiceProvider serviceProvider) return 0;
        var sid = SidSTopLevelBrowser;
        var iid = IidIShellBrowser;
        if (serviceProvider.QueryService(ref sid, ref iid, out var browserObj) != 0 || browserObj == null)
            return 0;
        try
        {
            if (browserObj is IOleWindow oleWindow && oleWindow.GetWindow(out var tabHwnd) == 0)
                return tabHwnd;
            return 0;
        }
        finally
        {
            if (Marshal.IsComObject(browserObj))
                Marshal.ReleaseComObject(browserObj);
        }
    }

    private static unsafe string GetClassName(nint hwnd)
    {
        char* buffer = stackalloc char[64];
        var len = GetClassNameW(hwnd, buffer, 64);
        return len > 0 ? new string(buffer, 0, len) : "";
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        [PreserveSig]
        int QueryService(ref Guid guidService, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppvObject);
    }

    [ComImport, Guid("00000114-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IOleWindow
    {
        [PreserveSig]
        int GetWindow(out nint phwnd);
        [PreserveSig]
        int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool fEnterMode);
    }

    [DllImport("user32.dll")]
    private static extern nint GetTopWindow(nint hwnd);
    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint hwnd, uint cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowExW(nint parent, nint childAfter, string? className, string? windowName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern unsafe int GetClassNameW(nint hwnd, char* buffer, int maxCount);
}
