using System.Windows;
using QBox.Core.DialogJump;
using QBox.Core.Search;
using QBox.Desktop.DialogJump;

namespace QBox.Desktop;

public partial class MainWindow
{
    private DialogJumpCoordinator? _dialogJump;
    private DialogJumpTarget? _dialogJumpSessionTarget;

    private void InitializeDialogJump()
    {
        _dialogJump = new DialogJumpCoordinator(
            this,
            _options.StateDirectory,
            SearchLocalPathsForDialogJumpAsync,
            () => !_loading && _liveIndexes.Length > 0,
            _store.Log);
        ApplyDialogJumpSettings();
    }

    private void ShutdownDialogJump()
    {
        _dialogJump?.Dispose();
        _dialogJump = null;
        _dialogJumpSessionTarget = null;
    }

    private void ApplyDialogJumpSettings()
    {
        _dialogJump?.Configure(
            _settings.DialogJumpEnabled,
            _settings.DialogJumpShowBar,
            _settings.DialogJumpHotkey,
            _settings.DialogJumpFileAction);
    }

    /// <summary>
    /// 在双击 Ctrl 唤起快捷搜索前检测前台文件对话框，若命中则挂载跳转会话与顶部暖色提示条。
    /// </summary>
    private void TryEnterDialogJumpSession()
    {
        var target = _dialogJump?.TryCaptureActiveDialogForMainSearch();
        SetDialogJumpSession(target);
    }

    private void SetDialogJumpSession(DialogJumpTarget? target)
    {
        _dialogJumpSessionTarget = target;
        if (target == null)
        {
            if (DialogJumpBanner.Visibility != Visibility.Collapsed)
            {
                DialogJumpBanner.Visibility = Visibility.Collapsed;
                if (IsVisible && _chrome.Kind != SearchChromeKind.Full) ApplyChrome();
            }
            return;
        }

        var hostPrefix = string.IsNullOrWhiteSpace(target.ProcessName) ? "" : $"{target.ProcessName} · ";
        DialogJumpBannerText.Text = $"跳转至「{hostPrefix}{target.KindLabel}」对话框";
        DialogJumpBannerHint.Text = target.Kind == FileDialogKind.SaveFile
            ? "Enter 跳转目录（保留文件名）· Esc 取消"
            : "Enter 跳转 · Esc 取消";
        DialogJumpBanner.Visibility = Visibility.Visible;
        if (IsVisible && _chrome.Kind != SearchChromeKind.Full) ApplyChrome();
    }

    private void OnCancelDialogJumpMode(object sender, RoutedEventArgs e)
    {
        SetDialogJumpSession(null);
        FocusQueryBox();
    }

    /// <summary>
    /// 复用 QBox 现有本地 NTFS 实时索引，为对话框底部轻条提供毫秒级中文/拼音目录与文件搜索。
    /// </summary>
    private Task<IReadOnlyList<SearchHit>> SearchLocalPathsForDialogJumpAsync(
        string query,
        FileDialogKind dialogKind,
        int limit,
        CancellationToken token)
    {
        var indexes = _liveIndexes;
        if (indexes.Length == 0 || string.IsNullOrWhiteSpace(query))
            return Task.FromResult<IReadOnlyList<SearchHit>>([]);

        var category = dialogKind == FileDialogKind.SelectFolder ? SearchCategory.Folder : SearchCategory.All;
        var history = _history.ForQuery(query);
        var fetchLimit = dialogKind == FileDialogKind.SaveFile ? Math.Max(limit * 3, 24) : Math.Max(limit * 2, 16);

        return Task.Run<IReadOnlyList<SearchHit>>(() =>
        {
            var collector = new SearchCollector(query, fetchLimit, token, new SearchCategories(category));
            foreach (var index in indexes)
                index.View.SearchInto(collector, history, token);
            var response = collector.Finish();

            IEnumerable<SearchHit> filtered = response.Items
                .Where(hit => hit.Candidate.AppUserModelId == null &&
                              hit.Candidate.Kind is SearchItemKind.Directory or SearchItemKind.File);

            // 「另存为」场景下将匹配的文件夹排在最前，方便一键切换保存目录。
            if (dialogKind == FileDialogKind.SaveFile)
                filtered = filtered.OrderByDescending(hit => hit.Candidate.Kind == SearchItemKind.Directory);

            return filtered.Take(limit).ToArray();
        }, token);
    }

    /// <summary>
    /// 在对话框跳转模式下解析候选条目的真实本地路径：若为指向文件夹的 .lnk 快捷方式则自动解包目标目录。
    /// </summary>
    private static string? ResolveDialogJumpCandidatePath(SearchCandidate candidate)
    {
        if (candidate.AppUserModelId != null || string.IsNullOrWhiteSpace(candidate.Target))
            return null;

        if (Directory.Exists(candidate.Target))
            return candidate.Target;

        if (File.Exists(candidate.Target))
        {
            if (candidate.Target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                var resolved = TryResolveShortcutTarget(candidate.Target);
                if (!string.IsNullOrEmpty(resolved) && (Directory.Exists(resolved) || File.Exists(resolved)))
                    return resolved;
            }
            return candidate.Target;
        }
        return null;
    }

    private static string? TryResolveShortcutTarget(string lnkPath)
    {
        object? shellObj = null;
        object? shortcutObj = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return null;
            shellObj = Activator.CreateInstance(shellType);
            if (shellObj == null) return null;
            dynamic shell = shellObj;
            shortcutObj = shell.CreateShortcut(lnkPath);
            if (shortcutObj == null) return null;
            dynamic shortcut = shortcutObj;
            return shortcut.TargetPath as string;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (shortcutObj != null && System.Runtime.InteropServices.Marshal.IsComObject(shortcutObj))
                System.Runtime.InteropServices.Marshal.ReleaseComObject(shortcutObj);
            if (shellObj != null && System.Runtime.InteropServices.Marshal.IsComObject(shellObj))
                System.Runtime.InteropServices.Marshal.ReleaseComObject(shellObj);
        }
    }

    /// <summary>
    /// 在设置页验证并保存文件对话框快切热键（无需常驻全局占键，仅检查格式与 QBox 内部冲突）。
    /// </summary>
    private bool SetDialogJumpHotkey(string setting)
    {
        setting ??= "";
        if (!string.IsNullOrWhiteSpace(setting))
        {
            if (!HotkeyRegistration.TryParseHotkeySetting(setting, out _, out _, out _))
            {
                _notice = "快捷键格式不受支持。";
                RefreshStatus();
                return false;
            }
            if (_hotkey?.HasGlobalConflict(setting) == true)
            {
                _notice = "与 QBox 已有快捷键冲突，请换一个组合键。";
                RefreshStatus();
                return false;
            }
        }

        _settings = _settings with { DialogJumpHotkey = setting };
        SaveSettings();
        ApplyDialogJumpSettings();
        _notice = string.IsNullOrWhiteSpace(setting)
            ? "已禁用文件对话框快切快捷键"
            : $"文件对话框快切键已更新为 {HotkeyRegistration.FormatClipboardDisplay(setting)}（仅对话框前台生效）";
        RefreshStatus();
        return true;
    }
}
