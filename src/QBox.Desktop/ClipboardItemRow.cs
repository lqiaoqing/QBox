using System.ComponentModel;
using System.Windows.Media;
using QBox.Core.Clipboard;

namespace QBox.Desktop;

/// <summary>
/// 剪贴板列表行视图模型，支持图片缩略图按需异步填充与快捷序号、置顶分组标识。
/// </summary>
internal sealed class ClipboardItemRow(ClipboardEntry entry, int index = -1, bool isLastPinned = false) : INotifyPropertyChanged
{
    private ImageSource? _thumbnail;
    private bool _thumbnailRequested;

    public ClipboardEntry Entry { get; } = entry;
    public string Id => Entry.Id;
    public string Summary => Entry.Summary;
    public ClipboardEntryKind Kind => Entry.Kind;
    public bool IsPinned => Entry.IsPinned;
    public bool IsImage => Entry.Kind == ClipboardEntryKind.Image;
    public bool CanEdit => Entry.Kind is ClipboardEntryKind.Text or ClipboardEntryKind.Html;
    public bool IsLastPinned { get; } = isLastPinned;
    public string IndexHint => index is >= 0 and < 9 ? (index + 1).ToString() : "";
    public string PinGlyph => Entry.IsPinned ? "★" : "☆";
    public string PinTooltip => Entry.IsPinned ? "取消置顶 (Ctrl+P)" : "置顶 (Ctrl+P)";

    public string TypeBadge => Entry.Kind switch
    {
        ClipboardEntryKind.Image => "图片",
        ClipboardEntryKind.Files => "文件",
        ClipboardEntryKind.Html => "富文本",
        _ => "文字"
    };

    public string MetaText
    {
        get
        {
            var time = Entry.UpdatedAt.ToLocalTime().ToString("MM-dd HH:mm");
            var app = string.IsNullOrEmpty(Entry.SourceApp) ? "" : Entry.SourceApp + " · ";
            var pin = Entry.IsPinned ? "置顶 · " : "";
            return pin + app + time;
        }
    }

    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (ReferenceEquals(_thumbnail, value)) return;
            _thumbnail = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
        }
    }

    public bool TryMarkThumbnailRequested()
    {
        if (_thumbnailRequested) return false;
        _thumbnailRequested = true;
        return true;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
