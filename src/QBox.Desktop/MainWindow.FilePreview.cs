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
    private bool FilePreviewEnabled => FilePreviewSwitch.IsChecked == true;
    private ResultRow? _previewRow;
    private readonly record struct PreviewStamp(FileAttributes Attributes, long Length, DateTime ModifiedUtc);
    private PreviewStamp? _previewStamp;

    private void OnResultsPaneResized(object sender, SizeChangedEventArgs e) =>
        FilePreview.Width = Math.Clamp(e.NewSize.Width * 0.4, 170, 320);

    // 无结果时面板会隐藏，开关仍表示下一次选中结果时是否预览。
    private void ToggleFilePreview()
    {
        FilePreviewSwitch.IsChecked = !FilePreviewEnabled;
        ApplyFilePreview();
    }

    private void OnFilePreviewSwitch(object sender, RoutedEventArgs e) => ApplyFilePreview();
    private void ApplyFilePreview()
    {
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
            if (IsUnifiedCandidate(row.Hit.Candidate)) CopyUnifiedCandidate(row.Hit.Candidate);
            else CopyTextNotice(row.Hit.Candidate.Target, row.Hit.Candidate.AppUserModelId == null ? "已复制路径" : "已复制应用入口");
    }

    private async void RefreshFilePreview()
    {
        if (_quitting) return;
        var row = FilePreviewEnabled && IsVisible && ResultsPane.IsVisible
            && Results.IsEnabled && _resultQuery == QueryBox.Text ? Results.SelectedItem as ResultRow : null;
        if (ReferenceEquals(row, _previewRow)) return;
        var sameTarget = row != null && _previewRow != null && row.Target == _previewRow.Target &&
            row.Hit.Candidate.Id == _previewRow.Hit.Candidate.Id &&
            row.Hit.Candidate.AppUserModelId == _previewRow.Hit.Candidate.AppUserModelId;
        _previewRow = row;
        using var request = _filePreviews.Begin();
        if (!sameTarget)
        {
            _previewStamp = null;
            FilePreview.Visibility = row == null ? Visibility.Collapsed : Visibility.Visible;
            PreviewImage.Source = null;
            PreviewScroll.ScrollToTop();
            PreviewName.Text = PreviewPath.Text = PreviewInfo.Text = PreviewExcerpt.Text = "";
        }
        if (row == null) return;
        if (IsUnifiedCandidate(row.Hit.Candidate))
        {
            PreviewName.Text = row.Name;
            PreviewLocate.IsEnabled = false;
            PreviewCopy.Content = "复制内容";
            if (row.Hit.Candidate.Id.StartsWith("clip:", StringComparison.Ordinal))
            {
                var entry = _clipboard?.Store.FindById(row.Hit.Candidate.Target);
                PreviewPath.Text = "剪贴板历史";
                PreviewInfo.Text = entry == null ? "记录已删除" : $"{entry.Kind} · {entry.UpdatedAt.ToLocalTime():yyyy-MM-dd HH:mm}";
                PreviewExcerpt.Text = entry == null ? "" : (entry.Kind == QBox.Core.Clipboard.ClipboardEntryKind.Image ? "（图片条目，按 Enter 复制原图）" : (_clipboard?.Store.ReadText(entry) ?? entry.Summary));
            }
            else if (row.Hit.Candidate.Id.StartsWith("note:", StringComparison.Ordinal))
            {
                var (storageDir, cardId) = SplitNoteTarget(row.Hit.Candidate.Target);
                var card = _notes != null && _notes.StorageDirectory == storageDir
                    ? _notes.Query(new QBox.Core.Notes.NoteQuery()).FirstOrDefault(c => c.Id == cardId)
                    : null;
                PreviewPath.Text = "速记卡片";
                PreviewInfo.Text = card == null ? "卡片已删除或已切库" : $"更新于 {card.UpdatedAt.ToLocalTime():yyyy-MM-dd HH:mm}";
                PreviewExcerpt.Text = card?.Content ?? "";
            }
            else
            {
                PreviewPath.Text = "工具命令";
                PreviewInfo.Text = "按 Enter 执行命令";
                PreviewExcerpt.Text = row.Name;
            }
            return;
        }
        var app = row.Hit.Candidate.AppUserModelId != null;
        PreviewName.Text = row.Name;
        PreviewPath.Text = row.Target;
        PreviewLocate.IsEnabled = !app;
        PreviewCopy.Content = app ? "复制入口" : "复制路径";
        if (app) return;

        try
        {
            // 连续移动时只读停留的结果，慢速缩略图处理器也只允许一个请求在途。
            if (!sameTarget) await Task.Delay(120, request.Token);
            await _previewReader.WaitAsync(request.Token);
            try
            {
                // 同一文件仅在后台核对属性，内容变化时原位替换，保留阅读位置。
                var previous = _previewStamp;
                var result = await Task.Run(() => ReadPreview(row.Target, previous, request.Token), request.Token);
                if (!_filePreviews.IsCurrent(request) || result is not { } updated) return;
                _previewStamp = updated.Stamp;
                PreviewInfo.Text = updated.Info;
                PreviewImage.Source = updated.Image;
                PreviewExcerpt.Text = updated.Text;
            }
            finally { _previewReader.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ExternalException
            or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            if (!_filePreviews.IsCurrent(request)) return;
            _previewStamp = null;
            PreviewImage.Source = null;
            PreviewExcerpt.Text = "";
            PreviewInfo.Text = "暂时无法读取预览";
        }
    }

    private static (PreviewStamp Stamp, string Info, BitmapSource? Image, string Text)? ReadPreview(
        string path, PreviewStamp? previous, CancellationToken token)
    {
        var attributes = File.GetAttributes(path);
        var directory = attributes.HasFlag(FileAttributes.Directory);
        FileSystemInfo info = directory ? new DirectoryInfo(path) : new FileInfo(path);
        var stamp = new PreviewStamp(attributes, info is FileInfo file ? file.Length : 0, info.LastWriteTimeUtc);
        if (stamp == previous) return null;
        var size = directory ? "文件夹" : $"{stamp.Length:N0} 字节";
        var meta = $"{size} · {stamp.ModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
        // 浏览搜索结果时避免为预览下载脱机文件或沿重解析点跳转。
        if ((attributes & (FileAttributes.Offline | FileAttributes.ReparsePoint)) != 0)
            return (stamp, meta, null, "");
        token.ThrowIfCancellationRequested();
        if (directory)
            return (stamp, meta, null, string.Join(Environment.NewLine,
                Directory.EnumerateFileSystemEntries(path).Take(12).Select(Path.GetFileName)));
        if (SearchCategories.IsPreviewableTextFile(path))
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var (text, truncated, encodingName) = TextPreviewReader.ReadBoundedTextPreview(stream, maxBytes: 16384, maxChars: 2048);
            var previewMeta = truncated ? $"{meta} · {encodingName} · 已截断" : meta;
            return (stamp, previewMeta, null, text);
        }
        switch (info.Extension.ToLowerInvariant())
        {
            case ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp" or ".tif" or ".tiff"
                or ".pdf" or ".docx" or ".pptx" or ".xlsx":
                var thumbnail = ShellIconLoader.PreviewThumbnail(path);
                return (stamp, meta, thumbnail, thumbnail == null ? "系统未提供缩略图" : "");
            default:
                return (stamp, meta, null, "");
        }
    }
}
