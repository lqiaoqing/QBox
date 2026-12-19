using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QBox.Core.Notes;
using QBox.Core.Notes.Sync;
using QBox.Windows.Clipboard;
using QBox.Windows.Notes;

namespace QBox.Desktop.Notes;

/// <summary>
/// 速记桌面服务：协调 NotesStore 持久化、400ms 防抖草稿（文本+附件）、原图贴图展示、纯文本回贴、坚果云同步接入与变更通知。
/// </summary>
internal sealed class NotesService
{
    private readonly Dispatcher _dispatcher;
    private readonly Action<Exception> _log;
    private readonly Action<NoteCard> _pinCardToScreen;
    private readonly Action<BitmapSource> _pinImageToScreen;
    private readonly Func<nint, Task<string?>> _grabSelectionAsync;
    private readonly DispatcherTimer _draftTimer;
    private NotesStore _store;
    private SyncCoordinator? _sync;
    private StoreWriteLock? _writeLock;
    private string? _writeLockError;
    private string _syncBackupDirectory = "";
    private readonly Dictionary<(string Path, int Width, DateTime Stamp), WeakReference<BitmapImage>> _thumbnails = new();
    // 两个窗口可同时修改同一张卡片，按目录和入口隔离未提交的内容。
    internal sealed record EditDraft(NoteCard Original, NoteDraft Draft, string[]? BaseTipRevisionIds = null);
    private readonly Dictionary<(string Directory, bool Compact, string Id), EditDraft> _edits = new();
    public EditDraft? GetEdit(bool compact, string id) => _edits.GetValueOrDefault((StorageDirectory, compact, id));
    public void RememberEdit(bool compact, NoteCard original, NoteDraft draft) =>
        _edits[(StorageDirectory, compact, original.Id)] = new(original, draft, _sync?.GetCurrentTipIds(original.Id));
    public void ForgetEdit(bool compact, string id) => _edits.Remove((StorageDirectory, compact, id));

    private NoteDraft _draft = NoteDraft.Empty;
    private bool _draftDirty;
    private string? _loadWarning;

    public NotesService(
        string storageDirectory,
        Dispatcher dispatcher,
        Action<Exception> log,
        string? legacySettingsDraft,
        Action<NoteCard> pinCardToScreen,
        Action<BitmapSource> pinImageToScreen,
        Func<nint, Task<string?>> grabSelectionAsync)
    {
        _dispatcher = dispatcher;
        _log = log;
        _pinCardToScreen = pinCardToScreen;
        _pinImageToScreen = pinImageToScreen;
        _grabSelectionAsync = grabSelectionAsync;
        _draftTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(400) };
        _draftTimer.Tick += (_, _) => FlushDraft();
        _store = new NotesStore(storageDirectory);
        LoadStore(legacySettingsDraft);
    }

    public event Action? Changed;
    public event Action<object?>? DraftChanged;
    public event Action<SyncStatusSnapshot>? SyncStatusChanged;

    public string StorageDirectory => _store.DirectoryPath;
    public string? LoadWarning => _loadWarning;
    public NoteDraft CurrentDraft => _draft;
    public SyncCoordinator? SyncCoordinator => _sync;
    public bool IsSyncEnabled => _sync?.IsEnabled == true;
    public string? WriteLockError => _writeLockError;
    public SyncStatusSnapshot SyncStatus => _sync?.Status ?? SyncStatusSnapshot.Disabled;

    public void ConfigureSync(string backupRootDirectory, ICloudNoteStore? cloudClient = null)
    {
        _syncBackupDirectory = Path.GetFullPath(backupRootDirectory);
        _writeLock?.Dispose();
        _writeLock = StoreWriteLock.TryAcquire(_store.DirectoryPath, out _writeLockError);
        if (_writeLock == null && !string.IsNullOrEmpty(_writeLockError))
        {
            _loadWarning = _writeLockError;
            _sync = null;
            SyncStatusChanged?.Invoke(new SyncStatusSnapshot(SyncStateKind.Error, "速记目录已被其他进程锁定", _writeLockError));
            return;
        }
        _sync = new SyncCoordinator(_store, _syncBackupDirectory);
        _sync.StatusChanged += OnSyncStatusChanged;
        if (cloudClient != null) _sync.AttachCloudClient(cloudClient);
        SyncStatusChanged?.Invoke(_sync.Status);
    }

    public void ShutdownSync()
    {
        if (_sync != null)
        {
            _sync.StatusChanged -= OnSyncStatusChanged;
            _sync.BumpSessionEpoch();
        }
        _writeLock?.Dispose();
        _writeLock = null;
    }

    private void OnSyncStatusChanged(SyncStatusSnapshot snapshot)
    {
        if (_dispatcher.HasShutdownStarted) return;
        if (_dispatcher.CheckAccess()) SyncStatusChanged?.Invoke(snapshot);
        else _dispatcher.BeginInvoke(() => SyncStatusChanged?.Invoke(snapshot));
    }

    /// <summary>
    /// 防抖保存未发送草稿（正文 + 待发送图片附件）至独立的 notes/draft.json，避免每次按键重写 settings.json。
    /// </summary>
    public void UpdateDraft(string text, IReadOnlyList<string> attachments, object? source, bool immediate = false)
    {
        var cleanAttachments = attachments
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var next = new NoteDraft(text ?? "", cleanAttachments);
        if (string.Equals(_draft.Text, next.Text, StringComparison.Ordinal) &&
            _draft.Attachments.SequenceEqual(next.Attachments, StringComparer.OrdinalIgnoreCase))
            return;

        _draft = next;
        _draftDirty = true;
        DraftChanged?.Invoke(source);

        if (immediate)
        {
            FlushDraft();
        }
        else
        {
            _draftTimer.Stop();
            _draftTimer.Start();
        }
    }

    public void FlushDraft()
    {
        _draftTimer.Stop();
        if (!_draftDirty) return;
        _draftDirty = false;
        try { _store.SaveDraft(_draft); }
        catch (Exception error) { _log(error); }
    }

    public bool SwitchStorageDirectory(string nextDirectory, out string? error)
    {
        error = null;
        var full = Path.GetFullPath(nextDirectory);
        if (string.Equals(full, _store.DirectoryPath, StringComparison.OrdinalIgnoreCase)) return true;

        // 先校验并独占锁定目标目录；若失败，保留旧锁、旧目录、旧队列与编辑器状态不变。
        StoreWriteLock? candidateLock = null;
        if (!string.IsNullOrEmpty(_syncBackupDirectory))
        {
            candidateLock = StoreWriteLock.TryAcquire(full, out error);
            if (candidateLock == null)
            {
                SyncStatusChanged?.Invoke(new SyncStatusSnapshot(SyncStateKind.Error, "目标目录已被占用", error ?? "未切换目录，原库保持不变"));
                return false;
            }
        }

        FlushDraft();
        if (_sync != null)
        {
            _sync.StatusChanged -= OnSyncStatusChanged;
            _sync.BumpSessionEpoch();
            _sync.Disconnect();
        }
        _writeLock?.Dispose();
        _writeLock = candidateLock;
        _writeLockError = null;
        _store = new NotesStore(full);
        _thumbnails.Clear();
        LoadStore(null);
        if (!string.IsNullOrEmpty(_syncBackupDirectory))
        {
            _sync = new SyncCoordinator(_store, _syncBackupDirectory);
            _sync.StatusChanged += OnSyncStatusChanged;
            SyncStatusChanged?.Invoke(_sync.Status);
        }
        NotifyChanged();
        DraftChanged?.Invoke(null);
        return true;
    }

    public void SwitchStorageDirectory(string nextDirectory) => SwitchStorageDirectory(nextDirectory, out _);

    public NoteCard[] Query(NoteQuery? query = null) => _store.Query(query);
    public string[] SearchTerms(NoteCard card, string query) => _store.SearchTerms(card, query);
    public NoteStats GetStats() => _store.GetStats();
    public NoteTagCount[] GetTagCounts() => _store.GetTagCounts();
    public NoteCard? GetById(string id) => _store.GetById(id);
    public string ResolveAttachmentPath(string relativePath) => _store.ResolveAttachmentPath(relativePath);

    public NoteCard Create(string content, string? sourceTitle = null, IReadOnlyList<string>? attachments = null, bool isPinned = false)
    {
        var card = _store.Create(content, sourceTitle, attachments, isPinned);
        _sync?.RecordLocalCardChange(card, SyncRevisionKind.Put);
        NotifyChanged();
        return card;
    }

    public NoteCard? Update(string id, string content, IReadOnlyList<string>? attachments = null, Action? beforeNotify = null, string[]? baseTipRevisionIds = null)
    {
        var tips = baseTipRevisionIds ?? _sync?.GetCurrentTipIds(id);
        var card = _store.Update(id, content, attachments);
        if (card != null) _sync?.RecordLocalCardChange(card, SyncRevisionKind.Put, tips);
        if (card != null) beforeNotify?.Invoke();
        if (card != null) NotifyChanged();
        return card;
    }

    public NoteCard? ToggleTodo(string id, int lineIndex)
    {
        var tips = _sync?.GetCurrentTipIds(id);
        var card = _store.ToggleTodo(id, lineIndex);
        if (card != null) _sync?.RecordLocalCardChange(card, SyncRevisionKind.Put, tips);
        if (card != null) NotifyChanged();
        return card;
    }

    public NoteCard? TogglePin(string id)
    {
        var tips = _sync?.GetCurrentTipIds(id);
        var card = _store.TogglePin(id);
        if (card != null) _sync?.RecordLocalCardChange(card, SyncRevisionKind.Put, tips);
        if (card != null) NotifyChanged();
        return card;
    }

    public NoteCard? ToggleArchive(string id)
    {
        var tips = _sync?.GetCurrentTipIds(id);
        var card = _store.ToggleArchive(id);
        if (card != null) _sync?.RecordLocalCardChange(card, SyncRevisionKind.Put, tips);
        if (card != null) NotifyChanged();
        return card;
    }

    public NoteCard? MoveToTrash(string id)
    {
        var tips = _sync?.GetCurrentTipIds(id);
        var card = _store.MoveToTrash(id);
        if (card != null) _sync?.RecordLocalCardChange(card, SyncRevisionKind.Trash, tips);
        if (card != null) NotifyChanged();
        return card;
    }

    public int MoveManyToTrash(IReadOnlyList<string> cardIds)
    {
        var opId = Guid.NewGuid().ToString("N");
        var moved = _store.MoveManyToTrash(cardIds);
        if (moved > 0 && _sync != null)
        {
            foreach (var id in cardIds)
            {
                var card = _store.GetById(id);
                if (card is { IsDeleted: true })
                    _sync.RecordLocalCardChange(card, SyncRevisionKind.Trash, operationId: opId);
            }
        }
        if (moved > 0) NotifyChanged();
        return moved;
    }

    public NoteCard? RestoreFromTrash(string id)
    {
        var tips = _sync?.GetCurrentTipIds(id);
        var card = _store.RestoreFromTrash(id);
        if (card != null) _sync?.RecordLocalCardChange(card, SyncRevisionKind.Restore, tips);
        if (card != null) NotifyChanged();
        return card;
    }

    public bool DeletePermanently(string id)
    {
        if (IsSyncEnabled)
        {
            // 同步库中改为追加删除标记，保留历史与图片以便恢复。
            var existing = _store.GetById(id);
            if (existing == null) return false;
            var tips = _sync?.GetCurrentTipIds(id);
            _store.RemoveCardMarkerFromSync(id);
            _sync?.RecordLocalCardChange(existing with { IsDeleted = true }, SyncRevisionKind.Remove, tips);
            NotifyChanged();
            return true;
        }
        var ok = _store.DeletePermanently(id);
        if (ok) NotifyChanged();
        return ok;
    }

    public int EmptyTrash()
    {
        if (IsSyncEnabled)
        {
            var trashed = _store.Query(new NoteQuery(Filter: NoteFilterKind.Trash));
            if (trashed.Length == 0) return 0;
            var opId = Guid.NewGuid().ToString("N");
            foreach (var card in trashed)
            {
                var tips = _sync?.GetCurrentTipIds(card.Id);
                _store.RemoveCardMarkerFromSync(card.Id);
                _sync?.RecordLocalCardChange(card with { IsDeleted = true }, SyncRevisionKind.Remove, tips, opId);
            }
            NotifyChanged();
            return trashed.Length;
        }
        var count = _store.EmptyTrash();
        if (count > 0) NotifyChanged();
        return count;
    }

    public bool TogglePinTag(string tag)
    {
        var pinned = _store.TogglePinTag(tag);
        _sync?.RecordLocalPinTagChange(tag, pinned);
        NotifyChanged();
        return pinned;
    }

    public TagRenameResult RenameTag(string oldTag, string newTag)
    {
        var result = _store.RenameTag(oldTag, newTag);
        if (result.Status == TagRenameStatus.Success)
        {
            if (_sync != null)
            {
                var opId = Guid.NewGuid().ToString("N");
                foreach (var card in _store.Query(new NoteQuery(Tag: newTag)))
                    _sync.RecordLocalCardChange(card, SyncRevisionKind.Put, operationId: opId);
            }
            NotifyChanged();
        }
        return result;
    }

    public int DeleteTag(string tag, bool moveCardsToTrash)
    {
        var affectedCards = _sync != null ? _store.Query(new NoteQuery(Tag: tag)) : [];
        var affected = _store.DeleteTag(tag, moveCardsToTrash);
        if (affected > 0 && _sync != null)
        {
            var opId = Guid.NewGuid().ToString("N");
            foreach (var card in affectedCards)
            {
                var latest = _store.GetById(card.Id);
                if (latest != null)
                    _sync.RecordLocalCardChange(latest, moveCardsToTrash ? SyncRevisionKind.Trash : SyncRevisionKind.Put, operationId: opId);
            }
        }
        NotifyChanged();
        return affected;
    }

    public NoteCard MergeCards(IReadOnlyList<string> cardIds, bool archiveOriginals = true)
    {
        var merged = _store.MergeCards(cardIds, archiveOriginals);
        if (_sync != null)
        {
            var opId = Guid.NewGuid().ToString("N");
            _sync.RecordLocalCardChange(merged, SyncRevisionKind.Put, [], opId);
            if (archiveOriginals)
            {
                foreach (var id in cardIds)
                {
                    var orig = _store.GetById(id);
                    if (orig != null) _sync.RecordLocalCardChange(orig, SyncRevisionKind.Put, operationId: opId);
                }
            }
        }
        NotifyChanged();
        return merged;
    }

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
            var key = (fullPath, decodePixelWidth, File.GetLastWriteTimeUtc(fullPath));
            if (_thumbnails.TryGetValue(key, out var cached) && cached.TryGetTarget(out var existing)) return existing;
            // 先读尺寸，避免细长截图按宽度解码成超大位图，也不放大小图的解码缓冲。
            using var stream = File.OpenRead(fullPath);
            var header = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            var width = Math.Min(Math.Clamp(decodePixelWidth, 1, 1600), header.PixelWidth);
            var tall = (long)width * header.PixelHeight > 2048L * header.PixelWidth;
            stream.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            if (tall) bitmap.DecodePixelHeight = 2048;
            else bitmap.DecodePixelWidth = width;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            if (_thumbnails.Count >= 96) _thumbnails.Clear();
            _thumbnails[key] = new(bitmap);
            return bitmap;
        }
        catch (Exception error)
        {
            _log(error);
            return null;
        }
    }

    /// <summary>
    /// 无损加载附件原始分辨率位图，供贴图浮窗清晰展示与滚轮缩放。
    /// </summary>
    public BitmapImage? LoadFullImage(string relativePath)
    {
        try
        {
            var fullPath = _store.ResolveAttachmentPath(relativePath);
            if (!File.Exists(fullPath)) return null;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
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

    /// <summary>
    /// 点击速记中的图片附件时，复用 QBox 贴图浮窗（支持缩放、拖动、双击关闭、OCR 与右键复制保存）展示。
    /// </summary>
    public void PreviewAttachmentAsPin(string relativePath)
    {
        var full = LoadFullImage(relativePath);
        if (full != null)
            _pinImageToScreen(full);
        else
            OpenAttachmentFile(relativePath);
    }

    public bool CopyTextToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        // Windows 剪贴板可能被自身监听或其他进程短暂占用（CLIPBRD_E_CANT_OPEN），短间隔重试避免静默复制失败。
        Exception? lastError = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                System.Windows.Clipboard.SetDataObject(text, true);
                return true;
            }
            catch (Exception error)
            {
                lastError = error;
                if (attempt < 4) System.Threading.Thread.Sleep(20);
            }
        }
        if (lastError != null) _log(lastError);
        return false;
    }

    /// <summary>
    /// 复制去除格式标记的干净纯文本（适用于聊天框、文档等日常粘贴）。
    /// </summary>
    public bool CopyCardPlainText(NoteCard card)
    {
        var plain = NoteMarkdownParser.ToPlainText(card.Content);
        return CopyTextToClipboard(string.IsNullOrEmpty(plain) ? card.Content : plain);
    }

    public bool CopyCardMarkdown(NoteCard card) => CopyTextToClipboard(card.Content);

    public string SuggestExportFileName(NoteCard card) =>
        NoteMarkdownExporter.BuildDefaultFileName(card, DateTimeOffset.Now);

    public NoteExportResult ExportCardMarkdown(NoteCard card, string targetPath) =>
        NoteMarkdownExporter.Export(_store, card, targetPath);

    public void PasteCardToTarget(NoteCard card, nint targetWindow)
    {
        if (!CopyCardPlainText(card)) return;
        if (targetWindow == 0) return;
        _ = Task.Run(() =>
        {
            try { ClipboardTargetPaster.PasteToWindow(targetWindow); }
            catch (Exception error) { _log(error); }
        });
    }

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

    private void LoadStore(string? legacySettingsDraft)
    {
        try
        {
            _store.PendingDrafts = () => _edits.Where(e => e.Key.Directory == StorageDirectory)
                .Select(e => e.Value.Draft).Append(_draft);
            _store.Load();
            _draft = _store.LoadDraft();
            if (string.IsNullOrEmpty(_draft.Text) && _draft.Attachments.Length == 0 && !string.IsNullOrEmpty(legacySettingsDraft))
            {
                _draft = new NoteDraft(legacySettingsDraft, []);
                _store.SaveDraft(_draft);
            }
            _loadWarning = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            _log(error);
            _loadWarning = "速记索引无法读取或缺少 index.json，已保留原文件且禁用自动清理；请恢复后重启。";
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
