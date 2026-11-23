using System.ComponentModel;
using System.Net.Http;
using System.Windows;

namespace QBox.Desktop.Capture;

public partial class RapidOcrInstallWindow : Window
{
    private static RapidOcrInstallWindow? _openDialog;
    private readonly TaskCompletionSource<bool> _dialogCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _installation;
    private bool _requireAllLanguages;

    internal static Task<bool> ShowSharedAsync(Window owner, bool startDownload = false, bool requireAllLanguages = false)
    {
        if (_openDialog is { } current)
        {
            current._requireAllLanguages |= requireAllLanguages;
            if (current.IsVisible)
            {
                if (current.WindowState == WindowState.Minimized) current.WindowState = WindowState.Normal;
                current.Activate();
            }
            return current._dialogCompletion.Task;
        }

        var dialog = new RapidOcrInstallWindow(owner, startDownload, requireAllLanguages);
        // ShowDialog 会继续派发界面消息，必须先登记窗口，以便其他入口复用同一安装结果。
        _openDialog = dialog;
        try { dialog._dialogCompletion.SetResult(dialog.ShowDialog() == true); }
        finally
        {
            _openDialog = null;
            dialog._dialogCompletion.TrySetResult(false);
        }
        return dialog._dialogCompletion.Task;
    }

    private RapidOcrInstallWindow(Window owner, bool startDownload, bool requireAllLanguages)
    {
        InitializeComponent();
        Owner = owner;
        _requireAllLanguages = requireAllLanguages;
        var downloadSize = RapidOcrInstaller.PackageSize / 1_000_000.0;
        var hasCache = File.Exists(RapidOcrInstaller.GetCachedPackagePath(RapidOcrBridge.ModelsDirectory));
        PackageText.Text = hasCache
            ? $"优先校验并使用本地安装包。必要时从 Gitee 下载约 {downloadSize:F1} MB。"
            : $"优先从 Gitee 下载约 {downloadSize:F1} MB，安装六种离线识别语言并保留安装包。";
        if (hasCache) DownloadButton.Content = "安装语言包";
        if (startDownload) Loaded += async (_, _) => await InstallAsync(null);
    }

    private async void OnDownloadClick(object sender, RoutedEventArgs e) => await InstallAsync(null);

    private async void OnImportClick(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 RapidOCR v4 模型 ZIP",
            Filter = "ZIP 压缩包 (*.zip)|*.zip"
        };
        if (picker.ShowDialog(this) == true) await InstallAsync(picker.FileName);
    }

    private async Task InstallAsync(string? localZip)
    {
        if (_installation != null) return;
        using var operation = new CancellationTokenSource();
        _installation = operation;
        DownloadButton.IsEnabled = ImportButton.IsEnabled = false;
        CancelButton.Content = "取消安装";
        InstallProgress.Value = 0;
        InstallProgress.IsIndeterminate = true;
        StatusText.Text = "正在准备安装…";

        var progress = new Progress<RapidOcrInstallProgress>(value =>
        {
            if (_installation != operation || operation.IsCancellationRequested) return;
            InstallProgress.IsIndeterminate = !value.Percent.HasValue;
            InstallProgress.Value = value.Percent ?? 0;
            StatusText.Text = value.Message;
        });

        try
        {
            await RapidOcrInstaller.InstallAsync(RapidOcrBridge.ModelsDirectory, localZip, progress, operation.Token, _requireAllLanguages);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            StatusText.Text = "安装已取消，可以重新安装。";
            return;
        }
        catch (HttpRequestException error)
        {
            StatusText.Text = "无法下载安装包，可检查网络后重试或导入本地 ZIP。\n" + error.Message;
            return;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or TimeoutException or Win32Exception)
        {
            StatusText.Text = "安装失败。" + error.Message;
            return;
        }
        finally
        {
            _installation = null;
            DownloadButton.IsEnabled = ImportButton.IsEnabled = true;
            CancelButton.Content = "关闭";
            CancelButton.IsEnabled = true;
            InstallProgress.IsIndeterminate = false;
            InstallProgress.Value = 0;
        }

        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (_installation == null) Close();
        else CancelInstallation();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_installation == null) return;
        e.Cancel = true;
        CancelInstallation();
    }

    private void CancelInstallation()
    {
        StatusText.Text = "正在取消安装…";
        CancelButton.IsEnabled = false;
        _installation?.Cancel();
    }
}
