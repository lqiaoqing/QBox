using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace QBox.Desktop.Notes;

/// <summary>
/// 富文本编辑器降级原因分类，用于界面提示与决定是否允许重试。
/// </summary>
internal enum NoteWebEditorFailureReason
{
    None = 0,
    RuntimeMissing = 1,
    EnvironmentCreateFailed = 2,
    NavigationFailed = 3,
    ReadyTimeout = 4,
    ProcessExited = 5
}

internal readonly record struct NoteWebEditorEnvironmentResult(
    CoreWebView2Environment? Environment,
    NoteWebEditorFailureReason FailureReason,
    string? Detail = null);

/// <summary>
/// 速记 WebView2 进程级共享环境（懒加载单例）：
/// - 仅在首次打开速记工作台或按 Ctrl+3 时初始化，不影响主搜索冷启动；
/// - 用户数据目录隔离在当前状态目录下，避免写入只读安装目录或污染系统配置；
/// - 区分运行时缺失与临时创建异常，仅前者永久缓存；支持降级后手动重试。
/// </summary>
internal static class NoteWebEditorEnvironment
{
    private static readonly object Gate = new();
    private static Task<NoteWebEditorEnvironmentResult>? _envTask;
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

    public static async Task<CoreWebView2Environment?> GetOrCreateAsync(string notesStorageDirectory) =>
        (await TryGetOrCreateAsync(notesStorageDirectory)).Environment;

    public static Task<NoteWebEditorEnvironmentResult> TryGetOrCreateAsync(string notesStorageDirectory, bool forceRetry = false)
    {
        if (!IsRuntimeAvailable())
            return Task.FromResult(new NoteWebEditorEnvironmentResult(null, NoteWebEditorFailureReason.RuntimeMissing, "未检测到 WebView2 运行时"));

        lock (Gate)
        {
            if (!forceRetry && _envTask != null && !_envTask.IsFaulted && !_envTask.IsCanceled)
                return _envTask;

            var parent = Path.GetDirectoryName(Path.GetFullPath(notesStorageDirectory))
                         ?? notesStorageDirectory;
            _userDataFolder = Path.Combine(parent, "webview2-notes");
            Directory.CreateDirectory(_userDataFolder);
            _envTask = CreateSafeAsync(_userDataFolder);
            return _envTask;
        }
    }

    private static async Task<NoteWebEditorEnvironmentResult> CreateSafeAsync(string folder)
    {
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: folder,
                // 保留 Chromium GPU 合成确保窗口拉伸丝滑，仅关闭内置 PDF/Web 浮层 UI。
                options: new CoreWebView2EnvironmentOptions("--disable-features=msWebOOUI,msPdfOOUI"));
            return new(env, NoteWebEditorFailureReason.None);
        }
        catch (Exception error)
        {
            // 创建异常可能是瞬时占用或权限波动，不将运行时永久标记为不可用。
            lock (Gate) _envTask = null;
            return new(null, NoteWebEditorFailureReason.EnvironmentCreateFailed, error.Message);
        }
    }
}
