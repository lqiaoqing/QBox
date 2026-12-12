using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QBox.Core.Notes;
using QBox.Windows.Clipboard;

namespace QBox.Desktop.Notes;

/// <summary>
/// 速记桌面服务：协调 NotesStore 持久化、UI 变更通知、图片编码保存、文本回贴与草稿同步。
/// </summary>
internal sealed class NotesService
{
    private readonly Dispatcher _dispatcher;
    private readonly Action<Exception> _log;
    private readonly Func<string> _getDraft;
    private readonly Action<string> _saveDraft;
    private readonly Action<NoteCard> _pinCardToScreen;
    private readonly Func<nint, Task<string?>> _grabSelectionAsync;
    private NotesStore _store;
    private string? _loadWarning;

    public NotesService(
        string storageDirectory,
        Dispatcher dispatcher,
        Action<Exception> log,
        Func<string> getDraft,
        Action<string> saveDraft,
        Action<NoteCard> pinCardToScreen,
        Func<nint, Task<string?>> grabSelectionAsync)
    {
        _dispatcher = dispatcher;
        _log = log;
        _getDraft = getDraft;
        _saveDraft = saveDraft;
        _pinCardToScreen = pinCardToScreen;
        _grabSelectionAsync = grabSelectionAsync;
        _store = new NotesStore(storageDirectory);
        LoadStore();
    }

    public event Action? Changed;

    public string StorageDirectory => _store.DirectoryPath;
    public string? LoadWarning => _loadWarning;
    public string Draft => _getDraft();

    public void UpdateDraft(string draft)
    {
        try { _saveDraft(draft ?? ""); }
        catch (Exception error) { _log(error); }
    }

    public void SwitchStorageDirectory(string nextDirectory)
    {
        var full = Path.GetFullPath(nextDirectory);
        if (string.Equals(full, _store.DirectoryPath, StringComparison.OrdinalIgnoreCase)) return;
        _store = new NotesStore(full);
        LoadStore();
        NotifyChanged();
    }

    public NoteCard[] Query(NoteQuery? query = null) => _store.Query(query);
    public NoteStats GetStats() => _store.GetStats();
    public NoteTagCount[] GetTagCounts() => _store.GetTagCounts();
    public NoteCard? GetById(string id) => _store.GetById(id);
    public string ResolveAttachmentPath(string relativePath) => _store.ResolveAttachmentPath(relativePath);

    public NoteCard Create(string content, string? sourceTitle = null, IReadOnlyList<string>? attachments = null, bool isPinned = false)
    {
        var card = _store.Create(content, sourceTitle, attachments, isPinned);
        NotifyChanged();
        return card;
    }

    public NoteCard? Update(string id, string content, IReadOnlyList<string>? attachments = null)
    {
        var card = _store.Update(id, content, attachments);
        if (card != null) NotifyChanged();
        return card;
    }

    public NoteCard? ToggleTodo(string id, int lineIndex)
    {
        var card = _store.ToggleTodo(id, lineIndex);
        if (card != null) NotifyChanged();
        return card;
    }

    public NoteCard? TogglePin(string id)
    {
        var card = _store.TogglePin(id);
        if (card != null) NotifyChanged();
        return card;
    }

    public NoteCard? ToggleArchive(string id)
    {
        var card = _store.ToggleArchive(id);
        if (card != null) NotifyChanged();
        return card;
    }

    public NoteCard? MoveToTrash(string id)
    {
        var card = _store.MoveToTrash(id);
        if (card != null) NotifyChanged();
        return card;
    }

    public int MoveManyToTrash(IReadOnlyList<string> cardIds)
    {
        var moved = _store.MoveManyToTrash(cardIds);
        if (moved > 0) NotifyChanged();
        return moved;
    }

    public NoteCard? RestoreFromTrash(string id)
    {
        var card = _store.RestoreFromTrash(id);
        if (card != null) NotifyChanged();
        return card;
    }

    public bool DeletePermanently(string id)
    {
        var ok = _store.DeletePermanently(id);
        if (ok) NotifyChanged();
        return ok;
    }

    public int EmptyTrash()
    {
        var count = _store.EmptyTrash();
        if (count > 0) NotifyChanged();
        return count;
    }

    public bool TogglePinTag(string tag)
    {
        var pinned = _store.TogglePinTag(tag);
        NotifyChanged();
        return pinned;
    }

    public TagRenameResult RenameTag(string oldTag, string newTag)
    {
        var result = _store.RenameTag(oldTag, newTag);
        if (result.Status == TagRenameStatus.Success) NotifyChanged();
        return result;
    }

    public int DeleteTag(string tag, bool moveCardsToTrash)
    {
        var affected = _store.DeleteTag(tag, moveCardsToTrash);
        NotifyChanged();
        return affected;
    }

    public bool Delete(string id) => MoveToTrash(id) != null;

    public NoteCard MergeCards(IReadOnlyList<string> cardIds, bool archiveOriginals = true)
    {
        var merged = _store.MergeCards(cardIds, archiveOriginals);
        NotifyChanged();
        return merged;
    }

    /// <summary>
    /// 供剪贴板、截图、翻译等其他模块一键调用，将内容或图片直接存为一张速记卡片。
    /// </summary>
    public NoteCard? SaveFromExternal(string? content, string sourceTitle, byte[]? imageBytes = null)
    {
        try
        {
            string[] attachments = [];
            if (imageBytes is { Length: > 0 })
                attachments = [_store.SaveAttachment(imageBytes, ".png")];
            if (string.IsNullOrWhiteSpace(content) && attachments.Length == 0) return null;
            return Create(content ?? "", sourceTitle, attachments);
        }
        catch (Exception error)
        {
            _log(error);
            return null;
        }
    }

    /// <summary>
    /// 从当前 WPF 剪贴板读取图片并去重保存到本地 assets/ 目录。
    /// </summary>
    public string? TrySaveClipboardImage()
    {
        try
        {
            if (!System.Windows.Clipboard.ContainsImage()) return null;
            var image = System.Windows.Clipboard.GetImage();
            if (image == null) return null;
            return SaveBitmapAttachment(image);
        }
        catch (Exception error)
        {
            _log(error);
            return null;
        }
    }

    public string SaveBitmapAttachment(BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return _store.SaveAttachment(stream.ToArray(), ".png");
    }

    public BitmapImage? LoadThumbnail(string relativePath, int decodePixelWidth = 320)
    {
        try
        {
            var fullPath = _store.ResolveAttachmentPath(relativePath);
            if (!File.Exists(fullPath)) return null;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = decodePixelWidth;
            bitmap.UriSource = new Uri(fullPath, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception error)
        {
            _log(error);
            return null;
        }
    }

    public bool CopyTextToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        try
        {
            System.Windows.Clipboard.SetText(text);
            return true;
        }
        catch (Exception error)
        {
            _log(error);
            return false;
        }
    }

    public void PasteCardToTarget(NoteCard card, nint targetWindow)
    {
        if (!CopyTextToClipboard(card.Content)) return;
        if (targetWindow == 0) return;
        _ = Task.Run(() =>
        {
            try { ClipboardTargetPaster.PasteToWindow(targetWindow); }
            catch (Exception error) { _log(error); }
        });
    }

    /// <summary>
    /// 方案 A 的按需抓取入口：从唤起浮窗前的前台窗口读取当前选中文字。
    /// </summary>
    public async Task<(string Text, string WindowTitle)> GrabSelectionFromWindowAsync(nint targetWindow)
    {
        var title = GetWindowTitle(targetWindow);
        if (targetWindow == 0) return ("", title);
        try
        {
            var text = await _grabSelectionAsync(targetWindow) ?? "";
            return (text.Trim(), title);
        }
        catch (Exception error)
        {
            _log(error);
            return ("", title);
        }
    }

    public void PinToScreen(NoteCard card) => _pinCardToScreen(card);

    public void OpenStorageDirectory()
    {
        try
        {
            Directory.CreateDirectory(_store.DirectoryPath);
            Process.Start(new ProcessStartInfo("explorer.exe", _store.DirectoryPath) { UseShellExecute = true });
        }
        catch (Exception error) { _log(error); }
    }

    public void OpenAttachmentFile(string relativePath)
    {
        try
        {
            var fullPath = _store.ResolveAttachmentPath(relativePath);
            if (!File.Exists(fullPath)) return;
            Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
        }
        catch (Exception error) { _log(error); }
    }

    public static string FormatRelativeTime(DateTimeOffset utcTime)
    {
        var local = utcTime.ToLocalTime();
        var now = DateTimeOffset.Now;
        var span = now - local;
        if (span.TotalMinutes < 1) return "刚刚";
        if (span.TotalHours < 1) return $"{(int)span.TotalMinutes} 分钟前";
        if (local.Date == now.Date) return $"今天 {local:HH:mm}";
        if (local.Date == now.Date.AddDays(-1)) return $"昨天 {local:HH:mm}";
        return local.Year == now.Year ? local.ToString("MM-dd HH:mm") : local.ToString("yyyy-MM-dd HH:mm");
    }

    private void LoadStore()
    {
        try
        {
            _store.Load();
            _loadWarning = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            _log(error);
            _loadWarning = "速记索引无法读取，已保留原文件；请恢复 index.json 后重启。";
        }
    }

    private void NotifyChanged()
    {
        if (_dispatcher.HasShutdownStarted) return;
        if (_dispatcher.CheckAccess()) Changed?.Invoke();
        else _dispatcher.BeginInvoke(() => Changed?.Invoke());
    }

    public static string GetWindowTitle(nint hwnd)
    {
        if (hwnd == 0) return "";
        var length = GetWindowTextLengthW(hwnd);
        if (length <= 0) return "";
        var buffer = new StringBuilder(length + 1);
        return GetWindowTextW(hwnd, buffer, buffer.Capacity) > 0 ? buffer.ToString().Trim() : "";
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint hwnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(nint hwnd);
}
