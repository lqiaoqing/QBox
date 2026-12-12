using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using QBox.Core.Search;

namespace QBox.Desktop;

public partial class MainWindow
{
    private readonly LatestQueryGate _filePreviews = new();
    private readonly SemaphoreSlim _previewReader = new(1, 1);
    private bool _previewEnabled;
    private ResultRow? _previewRow;

    private void OnResultsPaneResized(object sender, SizeChangedEventArgs e) =>
        FilePreview.Width = Math.Clamp(e.NewSize.Width * 0.4, 170, 320);

    // 无结果时面板会隐藏，开关仍表示下一次选中结果时是否预览。
    private void OnFilePreviewSwitch(object sender, RoutedEventArgs e) => SetFilePreview(FilePreviewSwitch.IsChecked == true);
    private void ToggleFilePreview() => SetFilePreview(FilePreviewSwitch.IsChecked != true);

    private void SetFilePreview(bool enabled)
    {
        _previewEnabled = enabled;
        if (enabled && _chrome.Kind != SearchChromeKind.Full) ExpandToFull();
        RefreshFilePreview();
        FocusQueryBox();
    }

    private void OnCloseFilePreview(object sender, RoutedEventArgs e) => ToggleFilePreview();
    private void OnPreviewSelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshFilePreview();
    private async void OnPreviewOpen(object sender, RoutedEventArgs e) => await OpenAsync(Results.SelectedIndex);
    private void OnPreviewLocate(object sender, RoutedEventArgs e)
    {
        if (CurrentResults && _previewRow != null) RevealResultInExplorer(_previewRow.Target);
    }
    private void OnPreviewCopy(object sender, RoutedEventArgs e)
    {
        if (CurrentResults && _previewRow is { } row)
            CopyTextNotice(row.Hit.Candidate.Target, row.Hit.Candidate.AppUserModelId == null ? "已复制路径" : "已复制应用入口");
    }

    private async void RefreshFilePreview()
    {
        if (_quitting) return;
        FilePreviewSwitch.IsChecked = _previewEnabled && _chrome.Kind == SearchChromeKind.Full;
        var row = _previewEnabled && IsVisible && _chrome.Kind == SearchChromeKind.Full && _page == "Search"
            && Results.IsEnabled && _resultQuery == QueryBox.Text ? Results.SelectedItem as ResultRow : null;
        if (ReferenceEquals(row, _previewRow)) return;
        _previewRow = row;
        using var request = _filePreviews.Begin();
        FilePreview.Visibility = row == null ? Visibility.Collapsed : Visibility.Visible;
        PreviewImage.Source = null;
        PreviewScroll.ScrollToTop();
        PreviewName.Text = PreviewPath.Text = PreviewInfo.Text = PreviewExcerpt.Text = "";
        if (row == null) return;
        var app = row.Hit.Candidate.AppUserModelId != null;
        PreviewName.Text = row.Name;
        PreviewPath.Text = row.Target;
        PreviewLocate.IsEnabled = !app;
        PreviewCopy.Content = app ? "复制入口" : "复制路径";
        if (app) return;

        try
        {
            // 连续移动时只读停留的结果，慢速缩略图处理器也只允许一个请求在途。
            await Task.Delay(120, request.Token);
            await _previewReader.WaitAsync(request.Token);
            try
            {
                var result = await Task.Run(() => ReadPreview(row.Target, request.Token), request.Token);
                if (!_filePreviews.IsCurrent(request)) return;
                PreviewInfo.Text = result.Info;
                PreviewImage.Source = result.Image;
                PreviewExcerpt.Text = result.Text;
            }
            finally { _previewReader.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ExternalException
            or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            if (_filePreviews.IsCurrent(request)) PreviewInfo.Text = "暂时无法读取预览";
        }
    }

    private static (string Info, BitmapSource? Image, string Text) ReadPreview(string path, CancellationToken token)
    {
        var attributes = File.GetAttributes(path);
        var directory = attributes.HasFlag(FileAttributes.Directory);
        FileSystemInfo info = directory ? new DirectoryInfo(path) : new FileInfo(path);
        var size = info is FileInfo file ? $"{file.Length:N0} 字节" : "文件夹";
        var meta = $"{size} · {info.LastWriteTime:yyyy-MM-dd HH:mm}";
        // 浏览搜索结果时避免为预览下载脱机文件或沿重解析点跳转。
        if ((attributes & (FileAttributes.Offline | FileAttributes.ReparsePoint)) != 0)
            return (meta, null, "");
        token.ThrowIfCancellationRequested();
        if (directory)
            return (meta, null, string.Join(Environment.NewLine,
                Directory.EnumerateFileSystemEntries(path).Take(12).Select(Path.GetFileName)));
        switch (info.Extension.ToLowerInvariant())
        {
            case ".txt" or ".log" or ".md" or ".csv" or ".json" or ".xml" or ".ini" or ".yaml" or ".yml"
                or ".cs" or ".py" or ".js" or ".ts" or ".css" or ".html" or ".sql" or ".ps1":
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                {
                    var chars = new char[2048];
                    var text = new string(chars, 0, reader.ReadBlock(chars, 0, chars.Length));
                    return (meta, null, text.Contains('\0') ? "" : text);
                }
            case ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp" or ".tif" or ".tiff"
                or ".pdf" or ".docx" or ".pptx" or ".xlsx":
                var thumbnail = ShellIconLoader.PreviewThumbnail(path);
                return (meta, thumbnail, thumbnail == null ? "系统未提供缩略图" : "");
            default:
                return (meta, null, "");
        }
    }
}
