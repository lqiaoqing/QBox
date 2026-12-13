using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace QBox.Desktop.Notes;

/// <summary>
/// 速记 WebView2 进程级共享环境（懒加载单例）：
/// - 仅在首次打开速记工作台或按 Ctrl+3 时初始化，不影响主搜索冷启动；
/// - 用户数据目录隔离在当前状态目录下，避免写入只读安装目录或污染系统配置；
/// - 若极少数精简系统缺少 WebView2 运行时，优雅返回 null 交由宿主降级为纯文本编辑框。
/// </summary>
internal static class NoteWebEditorEnvironment
{
    private static readonly object Gate = new();
    private static Task<CoreWebView2Environment?>? _envTask;
    private static string? _userDataFolder;
    private static bool? _runtimeAvailable;

    public static bool IsRuntimeAvailable()
    {
        if (_runtimeAvailable.HasValue) return _runtimeAvailable.Value;
        try
        {
            var version = CoreWebView2Environment.GetAvailableBrowserVersionString();
            _runtimeAvailable = !string.IsNullOrWhiteSpace(version);
        }
        catch
        {
            _runtimeAvailable = false;
        }
        return _runtimeAvailable.Value;
    }

    public static Task<CoreWebView2Environment?> GetOrCreateAsync(string notesStorageDirectory)
    {
        if (!IsRuntimeAvailable())
            return Task.FromResult<CoreWebView2Environment?>(null);

        lock (Gate)
        {
            if (_envTask != null && !_envTask.IsFaulted && !_envTask.IsCanceled)
                return _envTask;

            var parent = Path.GetDirectoryName(Path.GetFullPath(notesStorageDirectory))
                         ?? notesStorageDirectory;
            _userDataFolder = Path.Combine(parent, "webview2-notes");
            Directory.CreateDirectory(_userDataFolder);
            _envTask = CreateSafeAsync(_userDataFolder);
            return _envTask;
        }
    }

    private static async Task<CoreWebView2Environment?> CreateSafeAsync(string folder)
    {
        try
        {
            return await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: folder,
                // 纯文本/富文本速记无需独立 GPU 合成进程，关闭 GPU 进程可立省约 50MB 内存。
                options: new CoreWebView2EnvironmentOptions("--disable-features=msWebOOUI,msPdfOOUI --disable-gpu"));
        }
        catch
        {
            _runtimeAvailable = false;
            return null;
        }
    }
}
