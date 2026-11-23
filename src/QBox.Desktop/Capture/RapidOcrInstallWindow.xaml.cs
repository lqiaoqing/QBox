using System.ComponentModel;
using System.Net.Http;
using System.Windows;

namespace QBox.Desktop.Capture;

public partial class RapidOcrInstallWindow : Window
{
    private CancellationTokenSource? _installation;
    private readonly bool _requireAllLanguages;

    internal RapidOcrInstallWindow(Window owner, bool startDownload = false, bool requireAllLanguages = false)
    {
        InitializeComponent();
        Owner = owner;
        _requireAllLanguages = requireAllLanguages;
        PackageText.Text = $"优先从 Gitee 下载约 {RapidOcrInstaller.PackageSize / 1_000_000.0:F1} MB，安装六种语言的离线识别模型。";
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
