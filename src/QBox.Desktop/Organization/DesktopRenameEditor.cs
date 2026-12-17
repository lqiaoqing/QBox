using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace QBox.Desktop.Organization;

internal enum RenameCommitResult
{
    Committed,
    RetryEditing,
    CancelEditing
}

/// <summary>
/// 统一的原位重命名编辑覆盖层会话，对齐 Windows 原生编辑框的视觉、选区、IME 与失焦提交行为。
/// </summary>
internal sealed class DesktopRenameEditor
{
    private static readonly Brush NativeSelectionBrush = CreateFrozenBrush(0, 120, 215);
    private static readonly Brush NativeBorderBrush = CreateFrozenBrush(0, 0, 0);

    private readonly Panel _host;
    private TextBox? _box;
    private Action? _restoreTitle;
    private Func<string, RenameCommitResult>? _commit;
    private Action<bool>? _onTab;
    private Action<bool>? _onClosed;
    private bool _centered;
    private Rect _anchorRect;
    private Rect _boundsRect;
    private bool _composing;
    private bool _committing;
    private bool _closed;

    internal DesktopRenameEditor(Panel host) => _host = host;

    internal bool IsActive => _box != null && !_closed;
    internal string? ActiveTarget { get; private set; }

    internal void Begin(
        string target,
        string editableText,
        int selectionLength,
        Rect titleRect,
        Rect hostBounds,
        bool centered,
        Action hideTitle,
        Action restoreTitle,
        Func<string, RenameCommitResult> commit,
        Action<bool>? onTab = null,
        Action<bool>? onClosed = null)
    {
        Cancel(restoreFocus: false);

        _closed = false;
        _committing = false;
        _composing = false;
        ActiveTarget = target;
        _centered = centered;
        _anchorRect = titleRect;
        _boundsRect = hostBounds;
        _restoreTitle = restoreTitle;
        _commit = commit;
        _onTab = onTab;
        _onClosed = onClosed;

        var (family, fontSize, weight, style) = DesktopTitleRenderer.GetNativeIconFont();
        var box = new TextBox
        {
            Text = editableText,
            FontFamily = family,
            FontSize = fontSize,
            FontWeight = weight,
            FontStyle = style,
            Foreground = Brushes.Black,
            Background = Brushes.White,
            CaretBrush = Brushes.Black,
            BorderBrush = NativeBorderBrush,
            BorderThickness = new Thickness(1),
            SelectionBrush = NativeSelectionBrush,
            SelectionTextBrush = Brushes.White,
            SelectionOpacity = 1.0,
            Padding = new Thickness(0),
            TextAlignment = centered ? TextAlignment.Center : TextAlignment.Left,
            TextWrapping = centered ? TextWrapping.Wrap : TextWrapping.NoWrap,
            AcceptsReturn = false,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            Template = CreateFlatTemplate()
        };

        // 禁止 WPF 默认文本修饰与多余阴影，保持锐利边框并收紧行高对齐原生 Edit 控件。
        box.SnapsToDevicePixels = true;
        box.SetValue(TextOptions.TextFormattingModeProperty, TextFormattingMode.Display);
        if (centered)
        {
            TextBlock.SetLineStackingStrategy(box, LineStackingStrategy.BlockLineHeight);
            TextBlock.SetLineHeight(box, Math.Round(fontSize * 1.32));
        }

        _box = box;
        hideTitle();
        Panel.SetZIndex(box, 100);
        _host.Children.Add(box);
        UpdateLayoutBounds(box);

        box.TextChanged += (_, _) =>
        {
            if (ReferenceEquals(_box, box) && !_closed)
                UpdateLayoutBounds(box);
        };

        TextCompositionManager.AddPreviewTextInputStartHandler(box, (_, _) => _composing = true);
        TextCompositionManager.AddPreviewTextInputUpdateHandler(box, (_, _) => _composing = true);
        TextCompositionManager.AddPreviewTextInputHandler(box, (_, _) => _composing = false);

        box.PreviewKeyDown += (_, e) =>
        {
            if (!ReferenceEquals(_box, box) || _closed) return;
            // IME 组合输入期间按 Enter/Esc 用于确认/取消候选词，不能提前结束重命名。
            if (_composing || e.Key == Key.ImeProcessed) return;

            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Cancel(restoreFocus: true);
            }
            else if (e.Key == Key.Enter)
            {
                e.Handled = true;
                TryCommit(nextTabDirection: null, restoreFocusOnClose: true);
            }
            else if (e.Key == Key.Tab)
            {
                e.Handled = true;
                var backward = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
                TryCommit(nextTabDirection: backward, restoreFocusOnClose: false);
            }
        };

        box.LostKeyboardFocus += (_, _) =>
        {
            if (!ReferenceEquals(_box, box) || _closed || _committing) return;
            TryCommit(nextTabDirection: null, restoreFocusOnClose: false);
        };

        box.Focus();
        Keyboard.Focus(box);
        box.Select(0, Math.Clamp(selectionLength, 0, editableText.Length));
    }

    /// <summary>
    /// 在编辑期间列表刷新或图标重排后同步更新编辑框锚点与尺寸，不销毁重建 TextBox 以保留输入与 IME 状态。
    /// </summary>
    internal void UpdateAnchor(Rect titleRect, Rect hostBounds)
    {
        if (_box is not { } box || _closed) return;
        _anchorRect = titleRect;
        _boundsRect = hostBounds;
        UpdateLayoutBounds(box);
    }

    internal void Cancel(bool restoreFocus = false)
    {
        if (_box == null) return;
        CloseCore(restoreFocus);
    }

    private void TryCommit(bool? nextTabDirection, bool restoreFocusOnClose)
    {
        if (_box is not { } box || _closed || _committing) return;
        _committing = true;
        var text = box.Text;
        RenameCommitResult result;
        try
        {
            result = _commit?.Invoke(text) ?? RenameCommitResult.CancelEditing;
        }
        finally
        {
            _committing = false;
        }

        if (_closed || !ReferenceEquals(_box, box)) return;

        if (result == RenameCommitResult.RetryEditing)
        {
            box.Focus();
            Keyboard.Focus(box);
            return;
        }

        var onTab = _onTab;
        var willTab = result == RenameCommitResult.Committed && nextTabDirection.HasValue && onTab != null;
        CloseCore(restoreFocus: restoreFocusOnClose && !willTab);
        if (willTab)
            onTab!(nextTabDirection!.Value);
    }

    private void CloseCore(bool restoreFocus)
    {
        if (_closed && _box == null) return;
        _closed = true;
        _composing = false;
        var box = _box;
        var restore = _restoreTitle;
        var onClosed = _onClosed;
        _box = null;
        ActiveTarget = null;
        _restoreTitle = null;
        _commit = null;
        _onTab = null;
        _onClosed = null;

        restore?.Invoke();
        onClosed?.Invoke(restoreFocus);
        if (box != null) _host.Children.Remove(box);
    }

    private void UpdateLayoutBounds(TextBox box)
    {
        var minWidth = _centered ? Math.Min(36, _boundsRect.Width) : Math.Min(80, Math.Max(24, _boundsRect.Right - _anchorRect.Left));
        var maxWidth = _centered
            ? Math.Max(minWidth, Math.Min(_anchorRect.Width + 6, _boundsRect.Width))
            : Math.Max(minWidth, _boundsRect.Right - (_anchorRect.Left - 2) - 4);

        box.MaxWidth = maxWidth;
        box.Width = double.NaN;
        box.Height = double.NaN;
        box.Measure(new Size(maxWidth, Math.Max(24, _boundsRect.Height)));

        var width = Math.Clamp(Math.Ceiling(box.DesiredSize.Width + 4), minWidth, maxWidth);
        var height = Math.Max(Math.Ceiling(box.DesiredSize.Height), Math.Ceiling(_anchorRect.Height));

        double left;
        double top;
        if (_centered)
        {
            left = _anchorRect.Left + (_anchorRect.Width - width) / 2;
            top = _anchorRect.Top - 1;
        }
        else
        {
            left = _anchorRect.Left - 2;
            top = _anchorRect.Top + (_anchorRect.Height - height) / 2;
        }

        left = Math.Round(Math.Clamp(left, _boundsRect.Left, Math.Max(_boundsRect.Left, _boundsRect.Right - width)));
        top = Math.Round(Math.Clamp(top, _boundsRect.Top, Math.Max(_boundsRect.Top, _boundsRect.Bottom - height)));

        box.Width = Math.Round(width);
        box.MinHeight = Math.Ceiling(_anchorRect.Height);
        box.Height = double.NaN;
        Canvas.SetLeft(box, left);
        Canvas.SetTop(box, top);
    }

    private static ControlTemplate CreateFlatTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        border.SetValue(Border.SnapsToDevicePixelsProperty, true);

        var scroll = new FrameworkElementFactory(typeof(ScrollViewer)) { Name = "PART_ContentHost" };
        scroll.SetValue(FrameworkElement.MarginProperty, new Thickness(0));
        scroll.SetValue(Control.VerticalContentAlignmentProperty, new TemplateBindingExtension(Control.VerticalContentAlignmentProperty));
        border.AppendChild(scroll);

        return new ControlTemplate(typeof(TextBox)) { VisualTree = border };
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
