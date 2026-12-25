using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using QBox.Core.Notes;
using QBox.Desktop.Notes;
using QBox.Desktop.Translation;
using QBox.Notes.Storage;
using QBox.Windows.Clipboard;
using QBox.Windows.Translation;

namespace QBox.Desktop;

public partial class MainWindow
{
    private NotesService? _notes;
    private NotesQuickWindow? _notesQuick;
    private readonly List<NotesPinWindow> _pinnedNoteWindows = [];

    private void InitializeNotes()
    {
        var directory = ResolveNotesDirectory();
        _notes = new NotesService(
            directory,
            Dispatcher,
            _store.Log,
            _settings.NotesDraft,
            PinNoteToScreen,
            PinAttachmentBitmapToScreen,
            GrabSelectionForNotesAsync,
            enableSyntheticSqlite: _options.NotesSqliteStage1);
        InitializeNotesSync();
    }

    private void PinAttachmentBitmapToScreen(BitmapSource bitmap)
    {
        if (_quitting || _capture == null) return;
        var cursor = System.Windows.Forms.Cursor.Position;
        var area = System.Windows.Forms.Screen.FromPoint(cursor).WorkingArea;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        var scaleX = dpi.DpiScaleX <= 0 ? 1.0 : dpi.DpiScaleX;
        var scaleY = dpi.DpiScaleY <= 0 ? 1.0 : dpi.DpiScaleY;
        var dipW = bitmap.PixelWidth / scaleX;
        var dipH = bitmap.PixelHeight / scaleY;
        var maxW = (area.Width / scaleX) * 0.78;
        var maxH = (area.Height / scaleY) * 0.78;
        var ratio = Math.Min(1.0, Math.Min(maxW / Math.Max(1, dipW), maxH / Math.Max(1, dipH)));
        var targetW = Math.Max(120, dipW * ratio);
        var targetH = Math.Max(90, dipH * ratio);
        var left = (area.Left / scaleX) + ((area.Width / scaleX) - targetW) / 2.0;
        var top = (area.Top / scaleY) + ((area.Height / scaleY) - targetH) / 2.0;
        _capture.CreatePin(bitmap, left, top, targetW, targetH);
    }

    private string ResolveNotesDirectory()
    {
        var registry = new LibraryRegistry(_options.StateDirectory);
        var active = registry.ActiveEntry;
        if (string.IsNullOrWhiteSpace(_settings.NotesStorageDirectory))
        {
            return active != null && Directory.Exists(active.LibraryDirectory)
                ? active.LibraryDirectory
                : Path.Combine(_options.StateDirectory, "notes");
        }
        var configured = Path.GetFullPath(_settings.NotesStorageDirectory);
        // 若已有已激活的 SQLite 资料库且配置路径并非 SQLite 库（例如旧缓存默认目录），优先路由到已激活库避免继续写旧库。
        if (active != null &&
            Directory.Exists(active.LibraryDirectory) &&
            !File.Exists(Path.Combine(configured, "notes.db")) &&
            !File.Exists(Path.Combine(configured, "library.marker")))
        {
            return active.LibraryDirectory;
        }
        return configured;
    }

    private async Task<string?> GrabSelectionForNotesAsync(nint targetWindow)
    {
        if (_clipboard == null || targetWindow == 0) return null;
        if (!ClipboardTargetPaster.RestoreFocus(targetWindow)) return null;
        await Task.Delay(35);
        return await SelectionTextGrabber.GrabAsync(
            targetWindow,
            new WindowInteropHelper(this).Handle,
            0,
            AccessibleSelectionReader.ReadAsync,
            _clipboard.SuspendCapture,
            _clipboard.SuppressCaptureSequence,
            _lifetime.Token);
    }

    internal void ToggleNotes()
    {
        if (_quitting || _notes == null) return;
        _notesQuick ??= new NotesQuickWindow(
            _notes,
            ExpandNotesToWorkbench,
            () => (_settings.NotesQuickLeft, _settings.NotesQuickTop),
            (left, top) =>
            {
                _settings = _settings with { NotesQuickLeft = left, NotesQuickTop = top };
                SaveSettings();
            });
        if (_notesQuick.IsVisible)
        {
            _notesQuick.Hide();
            return;
        }
        _notesQuick.ShowAtTarget();
        RecordGraphics("quick-notes");
    }

    internal void ExpandNotesToWorkbench() => ExpandNotesToWorkbench(null);

    internal void ExpandNotesToWorkbench(string? focusCardId)
    {
        var wasVisible = IsVisible;
        if (!wasVisible) { _chrome.ShowFromHidden(); Show(); }
        _chrome.TryExpandToFull();
        SetPage("Notes");
        ApplyChromeAfterKindChange();
        if (!wasVisible) PlaceWindow(true);
        WindowState = WindowState.Normal;
        ActivateWindow();
        if (!string.IsNullOrWhiteSpace(focusCardId))
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (ToolHost.Content is QBox.Desktop.Notes.NotesWorkbenchView view)
                    view.FocusCard(focusCardId);
            });
        }
    }

    internal void SaveToNotes(string? content, string sourceTitle, byte[]? imageBytes = null) =>
        _ = TrySaveToNotes(content, sourceTitle, imageBytes);

    /// <summary>
    /// 存入速记并校验卡片正文与附件文件均已落盘可读，确保调用方只在实际成功时提示成功。
    /// </summary>
    internal bool TrySaveToNotes(string? content, string sourceTitle, byte[]? imageBytes = null)
    {
        if (_quitting || _notes == null) return false;
        var saved = _notes.SaveFromExternal(content, sourceTitle, imageBytes);
        if (saved == null) return false;
        if (saved.Attachments is { Length: > 0 })
        {
            var assetsDir = Path.Combine(_notes.StorageDirectory, "assets");
            foreach (var rel in saved.Attachments)
            {
                var full = Path.Combine(_notes.StorageDirectory, rel.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(full))
                    full = Path.Combine(assetsDir, Path.GetFileName(rel));
                if (!File.Exists(full) || new FileInfo(full).Length == 0)
                    return false;
            }
        }
        _tray?.ShowBalloonTip(2000, "QBox 速记", $"已存入速记（{sourceTitle}）", System.Windows.Forms.ToolTipIcon.Info);
        return true;
    }

    private void PinNoteToScreen(NoteCard card)
    {
        if (_quitting || _notes == null) return;
        var existing = _pinnedNoteWindows.Find(w => w.CardId == card.Id);
        if (existing != null)
        {
            existing.Activate();
            return;
        }
        var pin = new NotesPinWindow(card, _notes);
        pin.Closed += (_, _) => _pinnedNoteWindows.Remove(pin);
        _pinnedNoteWindows.Add(pin);
        pin.Show();
    }

    private void ShutdownNotes()
    {
        // 先将未落盘草稿刷入 SQLite（或纯本地 draft.json），再释放数据库与写锁，防止 400ms 内快速关闭丢失草稿！
        _notes?.FlushDraft();
        ShutdownNotesSync();
        foreach (var pin in _pinnedNoteWindows.ToArray())
            pin.Close();
        _pinnedNoteWindows.Clear();
        _notesQuick?.ShutdownClose();
        _notesQuick = null;
    }

    private bool SetNotesHotkey(string setting)
    {
        if (_hotkey?.SetNotes(setting) != true)
        {
            _notice = _hotkey?.LastError == 1409 ? "速记快捷键已被其他功能或软件占用，请换一个组合。" : "速记快捷键注册失败。";
            return false;
        }
        _settings = _settings with { NotesHotkey = _hotkey.NotesSetting };
        SaveSettings();
        _notice = string.IsNullOrEmpty(_hotkey.NotesSetting) ? "已禁用速记快捷键" : $"速记快捷键已设为 {_hotkey.NotesDisplay}";
        return true;
    }

    private void AddNotesSettings(Panel page)
    {
        var group = AddSettingsGroup(page, "速记", groupKey: "notes.sync");
        AddSettingsRow(group, "速记浮窗快捷键", BuildHotkeySelector(
            [new(DesktopDefaults.NotesHotkey, "Ctrl + 3（默认）"), new("", "禁用")],
            _hotkey?.NotesSetting ?? _settings.NotesHotkey,
            HotkeyRegistration.FormatClipboardDisplay,
            SetNotesHotkey,
            () => _hotkey?.NotesSetting ?? _settings.NotesHotkey,
            () => _hotkey?.NotesDisplay ?? HotkeyRegistration.FormatClipboardDisplay(_settings.NotesHotkey)),
            "在任意窗口唤起卡片流速记浮窗，自动保留未发送草稿");

        var dirValue = SettingsValue(ResolveNotesDirectory());
        var dirButtons = new StackPanel { Orientation = Orientation.Horizontal };
        var openBtn = Button("打开目录", (_, _) => _notes?.OpenStorageDirectory());
        openBtn.Margin = new Thickness(0, 0, 6, 0);
        var pickBtn = Button("更改目录", (_, _) =>
        {
            using var dialog = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = "选择 QBox 速记存储目录（保存 .md 卡片与图片附件）",
                SelectedPath = ResolveNotesDirectory()
            };
            if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath))
                return;
            if (_notes != null && !_notes.SwitchStorageDirectory(dialog.SelectedPath, out var switchErr))
            {
                MessageBox.Show(switchErr ?? "目标目录已被占用或不可用，未切换目录。", "更改笔记目录", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _settings = _settings with { NotesStorageDirectory = dialog.SelectedPath };
            SaveSettings();
            dirValue.Text = ResolveNotesDirectory();
        });
        pickBtn.Margin = new Thickness(0);
        dirButtons.Children.Add(openBtn);
        dirButtons.Children.Add(pickBtn);
        AddSettingsRow(group, "本地笔记目录", dirButtons, "启用云同步后使用 SQLite 资料库，卡片可单独导出为 Markdown 文件");
        AddSettingsRow(group, "当前路径", dirValue);
        // 坚果云同步使用自定义单层卡片（带云图标与右侧状态），避免与 AddSettingsGroup 叠加双层边框和重复标题。
        AddNotesSyncSettingsCard(page, () => dirValue.Text = _notes?.StorageDirectory ?? ResolveNotesDirectory());
    }
}
