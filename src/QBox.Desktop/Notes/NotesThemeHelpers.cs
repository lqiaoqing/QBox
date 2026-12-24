using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace QBox.Desktop.Notes;

internal sealed record NoteMenuEntry(
    string? Label,
    string? GlyphData,
    Action? Action,
    bool Danger = false,
    bool IsSeparator = false);

/// <summary>
/// 速记模块专属的矢量图标、非抢焦按钮、带图标/占位词搜索框与无灰边自定义弹出菜单。
/// 严格限定于速记内部控件，不改动软件全局样式或其他模块。
/// </summary>
internal static class NotesThemeHelpers
{
    private static int _openPopupCount;

    /// <summary>
    /// 供快捷浮窗全局鼠标钩子查询当前是否有速记子菜单/弹窗处于打开状态，避免点击弹出项时误收起浮窗。
    /// </summary>
    public static bool HasOpenPopup => _openPopupCount > 0;

    public static void TrackPopup(Popup popup)
    {
        popup.Opened += (_, _) => _openPopupCount++;
        popup.Closed += (_, _) => { if (_openPopupCount > 0) _openPopupCount--; };
    }

    /// <summary>在另存为对话框与导出流程期间暂停快捷浮窗的失焦隐藏与外部点击收起。</summary>
    public static IDisposable KeepPopupOpen()
    {
        _openPopupCount++;
        return new PopupScope();
    }

    private sealed class PopupScope : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_openPopupCount > 0) _openPopupCount--;
        }
    }

    public const string SearchGlyph = "M7,2 A5,5 0 1 0 7,12 A5,5 0 1 0 7,2 M11,11 L15.5,15.5";
    public const string ImageGlyph = "M2.5,3.5 H15.5 Q16.5,3.5 16.5,4.5 V13.5 Q16.5,14.5 15.5,14.5 H2.5 Q1.5,14.5 1.5,13.5 V4.5 Q1.5,3.5 2.5,3.5 Z M6,7.2 A1.2,1.2 0 1 0 6,7.21 M2.5,13 L6.2,9.5 L9,12 L11.5,9.5 L15.5,13";
    public const string DateGlyph = "M3,4.5 H15 Q16,4.5 16,5.5 V14.5 Q16,15.5 15,15.5 H3 Q2,15.5 2,14.5 V5.5 Q2,4.5 3,4.5 Z M2,8 H16 M6,2.5 V5.5 M12,2.5 V5.5";
    public const string BulletListGlyph = "M6.5,4.5 H15.5 M6.5,9 H15.5 M6.5,13.5 H15.5 M2.8,4.5 A0.8,0.8 0 1 0 2.8,4.51 M2.8,9 A0.8,0.8 0 1 0 2.8,9.01 M2.8,13.5 A0.8,0.8 0 1 0 2.8,13.51";
    // 有序列表清晰三行：左侧 1/2/3 简笔 + 右侧水平横线
    public const string OrderedListGlyph = "M7.5,4.5 H15.5 M7.5,9 H15.5 M7.5,13.5 H15.5 M3.3,3.2 V5.8 M2.4,8.2 C2.4,7.4 4.2,7.4 4.2,8.3 C4.2,9 2.4,9.6 2.4,10.3 H4.4 M2.4,12.5 H4.2 L3.1,13.6 C4.3,13.7 4.4,15 2.4,14.8";
    public const string TodoGlyph = "M3,3 H15 Q16,3 16,4 V14 Q16,15 15,15 H3 Q2,15 2,14 V4 Q2,3 3,3 Z M5.8,9.2 L8,11.4 L12.4,6.8";
    public const string CodeGlyph = "M6.2,5 L2.5,9 L6.2,13 M11.8,5 L15.5,9 L11.8,13 M10,3.8 L8,14.2";
    // 精准矢量 B / U / 斜头荧光笔（彻底避免系统字体下划线错位与铅笔混淆）
    public const string BoldGlyph = "M5,3.5 H10.2 C12,3.5 13,4.5 13,6 C13,7.3 12.1,8.3 10.6,8.6 C12.4,8.9 13.5,10 13.5,11.6 C13.5,13.4 12.2,14.5 10.2,14.5 H5 Z M5,8.7 H10";
    public const string HeadingGlyph = "M4.5,3.5 V14.5 M13.5,3.5 V14.5 M4.5,9 H13.5";
    public const string ItalicGlyph = "M7,3.5 H13.5 M4.5,14.5 H11 M10.5,3.5 L7.5,14.5";
    public const string UnderlineGlyph = "M5,3.5 V9 C5,11.3 6.8,12.8 9,12.8 C11.2,12.8 13,11.3 13,9 V3.5 M4,15.5 H14";
    public const string StrikeGlyph = "M12.5,5.2 C11.8,3.6 7,3.3 6.2,5.3 C5.6,6.8 7.5,7.8 9.4,8.4 M5.5,12.8 C6.4,14.6 11.4,14.7 12.2,12.5 C12.6,11.4 11.7,10.5 10.2,10 M2.8,9 H15.2";
    public const string HighlighterGlyph = "M5.5,3 H12.5 L11.8,9.5 L10.2,11.5 V14.5 L7.8,13.2 V11.5 L6.2,9.5 Z M6.3,9.2 H11.7";
    // 经典双引号图标，与列表图标清晰区分
    public const string QuoteGlyph = "M3.5,9.5 H7.2 V13.5 H3.5 Z M3.5,9.5 C3.5,6.5 5.2,4.8 7.5,4.2 M10.8,9.5 H14.5 V13.5 H10.8 Z M10.8,9.5 C10.8,6.5 12.5,4.8 14.8,4.2";
    public const string SourceModeGlyph = "M2.5,4 H15.5 Q16.5,4 16.5,5 V13 Q16.5,14 15.5,14 H2.5 Q1.5,14 1.5,13 V5 Q1.5,4 2.5,4 Z M4.5,11.5 V6.5 L7,9.5 L9.5,6.5 V11.5 M12.8,6.5 V11.2 M11.2,9.8 L12.8,11.5 L14.4,9.8";

    public const string MoreDotsGlyph = "M4,9 A1.1,1.1 0 1 0 4,9.01 M9,9 A1.1,1.1 0 1 0 9,9.01 M14,9 A1.1,1.1 0 1 0 14,9.01";
    public const string PinGlyph = "M6,3 H12 L11,8 L13.5,10.5 V11.5 H9.5 V16 L9,16.5 L8.5,16 V11.5 H4.5 V10.5 L7,8 Z";
    // 简洁四向圆角全屏/收起方框图标（纯横竖线条，低字号下无斜线锯齿）
    public const string ExpandGlyph = "M3,7 V4.5 Q3,3 4.5,3 H7 M15,7 V4.5 Q15,3 13.5,3 H11 M3,11 V13.5 Q3,15 4.5,15 H7 M15,11 V13.5 Q15,15 13.5,15 H11";
    public const string EditGlyph = "M12.5,3 L15,5.5 L6.8,13.7 L3.5,14.5 L4.3,11.2 Z M10.6,4.9 L13.1,7.4";
    public const string CopyGlyph = "M6,6 H14 Q15,6 15,7 V15 Q15,16 14,16 H6 Q5,16 5,15 V7 Q5,6 6,6 Z M12,6 V4 Q12,3 11,3 H4 Q3,3 3,4 V12 Q3,13 4,13 H5";
    public const string FloatCardGlyph = "M3,4 H15 Q16,4 16,5 V13 Q16,14 15,14 H3 Q2,14 2,13 V5 Q2,4 3,4 Z M5.5,7.5 H12.5 M5.5,10.5 H9.5";
    public const string ArchiveGlyph = "M2.5,4 H15.5 V7 H2.5 Z M4,7 V14.5 Q4,15.5 5,15.5 H13 Q14,15.5 14,14.5 V7 M7.5,10.5 H10.5";
    public const string RestoreGlyph = "M4.5,8.5 A5,5 0 1 1 6,13 M4.5,4.5 V8.5 H8.5";
    public const string TrashGlyph = "M3.5,5 H14.5 M6.5,5 V3.5 Q6.5,2.8 7.2,2.8 H10.8 Q11.5,2.8 11.5,3.5 V5 M5,5 L5.8,14.5 Q5.9,15.5 6.8,15.5 H11.2 Q12.1,15.5 12.2,14.5 L13,5 M7.8,8 V12.5 M10.2,8 V12.5";
    public const string TagGlyph = "M6.5,3 L4.8,15 M12.2,3 L10.5,15 M3.5,6.8 H14.5 M2.8,11.2 H13.8";
    public const string ChevronDownGlyph = "M4.5,6.5 L9,11.2 L13.5,6.5";
    public const string ChevronUpGlyph = "M4.5,11.5 L9,6.8 L13.5,11.5";
    public const string ChevronRightGlyph = "M6.5,4.5 L11.2,9 L6.5,13.5";
    public const string CollapseGlyph = "M7,3 V5.5 Q7,7 5.5,7 H3 M11,3 V5.5 Q11,7 12.5,7 H15 M7,15 V12.5 Q7,11 5.5,11 H3 M11,15 V12.5 Q11,11 12.5,11 H15";
    public const string SortGlyph = "M3.5,5 H14.5 M3.5,9 H11.2 M3.5,13 H8";
    public const string CheckGlyph = "M3.8,9.2 L7.2,12.6 L14.2,5.4";
    public const string ExportGlyph = "M9,2.5 V10 M6.2,7.4 L9,10.2 L11.8,7.4 M3.5,11.5 V13.5 Q3.5,14.5 4.5,14.5 H13.5 Q14.5,14.5 14.5,13.5 V11.5";
    public const string SidebarGlyph = "M3,3.5 H15 Q16,3.5 16,4.5 V13.5 Q16,14.5 15,14.5 H3 Q2,14.5 2,13.5 V4.5 Q2,3.5 3,3.5 Z M6.5,3.5 V14.5";

    public static System.Windows.Shapes.Path CreateGlyph(string data, double size = 14.5, string brushKey = "WarmMuted", double thickness = 1.45)
    {
        var path = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(data),
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = false
        };
        path.SetResourceReference(Shape.StrokeProperty, brushKey);
        return path;
    }

    public static ControlTemplate CreateFlatButtonTemplate(double cornerRadius = 7, HorizontalAlignment contentHorizontal = HorizontalAlignment.Center)
    {
        var borderFactory = new FrameworkElementFactory(typeof(Border), "PART_Surface");
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(cornerRadius));
        borderFactory.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        borderFactory.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        borderFactory.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        borderFactory.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, contentHorizontal);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        borderFactory.AppendChild(presenter);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = borderFactory };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(UIElement.OpacityProperty, 0.85, "PART_Surface"));
        template.Triggers.Add(hover);
        return template;
    }

    public static Button CreateIconButton(
        string? glyphData,
        string? textLabel,
        string tooltip,
        Action onClick,
        bool active = false,
        double size = 28,
        bool focusable = false,
        double glyphSize = 14.5,
        double glyphThickness = 1.45)
    {
        var btn = new Button
        {
            Width = textLabel == null ? size : double.NaN,
            Height = size,
            Padding = textLabel == null ? new Thickness(0) : new Thickness(7, 0, 7, 0),
            Margin = new Thickness(0, 0, 2, 0),
            ToolTip = tooltip,
            Cursor = Cursors.Hand,
            Focusable = focusable,
            BorderThickness = new Thickness(0),
            Template = CreateFlatButtonTemplate(6)
        };
        if (active)
        {
            btn.SetResourceReference(Control.BackgroundProperty, "WarmSelected");
            btn.SetResourceReference(Control.ForegroundProperty, "WarmSelectedText");
        }
        else
        {
            btn.Background = Brushes.Transparent;
            btn.SetResourceReference(Control.ForegroundProperty, "WarmMuted");
        }

        if (glyphData != null)
            btn.Content = CreateGlyph(glyphData, glyphSize, active ? "WarmSelectedText" : "WarmMuted", glyphThickness);
        else
            btn.Content = new TextBlock { Text = textLabel, FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };

        btn.Click += (_, _) => onClick();
        return btn;
    }

    public static Button CreatePillButton(string label, Action onClick, bool primary = false, bool accentSoft = false, bool danger = false, double cornerRadius = 7, bool focusable = false)
    {
        var btn = new Button
        {
            Content = label,
            FontSize = 12,
            FontWeight = primary || accentSoft ? FontWeights.SemiBold : FontWeights.Normal,
            Padding = new Thickness(10, 4.5, 10, 4.5),
            Margin = new Thickness(0, 0, 6, 0),
            Cursor = Cursors.Hand,
            Focusable = focusable,
            BorderThickness = new Thickness(primary || accentSoft ? 0 : 1),
            Template = CreateFlatButtonTemplate(cornerRadius)
        };
        if (primary)
        {
            btn.SetResourceReference(Control.BackgroundProperty, "WarmAccent");
            btn.SetResourceReference(Control.ForegroundProperty, "WarmOnAccent");
        }
        else if (accentSoft)
        {
            btn.SetResourceReference(Control.BackgroundProperty, "WarmSelected");
            btn.SetResourceReference(Control.ForegroundProperty, "WarmSelectedText");
        }
        else if (danger)
        {
            btn.SetResourceReference(Control.BackgroundProperty, "WarmSurface");
            btn.SetResourceReference(Control.ForegroundProperty, "WarmDanger");
            btn.SetResourceReference(Control.BorderBrushProperty, "WarmBorder");
        }
        else
        {
            btn.SetResourceReference(Control.BackgroundProperty, "WarmSurface");
            btn.SetResourceReference(Control.ForegroundProperty, "WarmInk");
            btn.SetResourceReference(Control.BorderBrushProperty, "WarmBorder");
        }
        btn.Click += (_, _) => onClick();
        return btn;
    }

    /// <summary>
    /// 弹出带矢量图标、无系统灰边的精致圆角浮层菜单（替代 WPF 默认 ContextMenu）。
    /// </summary>
    public static Popup ShowIconPopupMenu(UIElement anchor, IReadOnlyList<NoteMenuEntry> entries, double minWidth = 152)
    {
        var popup = new Popup
        {
            PlacementTarget = anchor,
            Placement = PlacementMode.Bottom,
            HorizontalOffset = -minWidth + 28,
            VerticalOffset = 4,
            StaysOpen = false,
            AllowsTransparency = true
        };
        TrackPopup(popup);

        var stack = new StackPanel();
        foreach (var entry in entries)
        {
            if (entry.IsSeparator)
            {
                var sep = new Border { Height = 1, Margin = new Thickness(6, 4, 6, 4), Opacity = 0.7 };
                sep.SetResourceReference(Border.BackgroundProperty, "WarmBorder");
                stack.Children.Add(sep);
                continue;
            }

            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (!string.IsNullOrEmpty(entry.GlyphData))
            {
                var glyph = CreateGlyph(entry.GlyphData, 14, entry.Danger ? "WarmDanger" : "WarmMuted", 1.45);
                glyph.Margin = new Thickness(0, 0, 9, 0);
                row.Children.Add(glyph);
            }
            var label = new TextBlock
            {
                Text = entry.Label ?? "",
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, entry.Danger ? "WarmDanger" : "WarmInk");
            row.Children.Add(label);

            var currentAction = entry.Action;
            var itemBtn = new Button
            {
                Content = row,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 6.5, 12, 6.5),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                Focusable = false,
                Template = CreateFlatButtonTemplate(6, HorizontalAlignment.Left)
            };
            itemBtn.MouseEnter += (_, _) => itemBtn.SetResourceReference(Control.BackgroundProperty, entry.Danger ? "WarmDangerSurface" : "WarmResult");
            itemBtn.MouseLeave += (_, _) => itemBtn.Background = Brushes.Transparent;
            itemBtn.Click += (_, _) =>
            {
                popup.IsOpen = false;
                currentAction?.Invoke();
            };
            stack.Children.Add(itemBtn);
        }

        var surface = new Border
        {
            MinWidth = minWidth,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(5, 5, 5, 5),
            Margin = new Thickness(8),
            Child = stack,
            Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Opacity = 0.16, Color = Colors.Black }
        };
        surface.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        surface.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        popup.Child = surface;
        popup.IsOpen = true;
        return popup;
    }

    /// <summary>
    /// 轻量标签重命名弹窗：支持自定义校验（如拦截同名标签）并在对话框内直接给出红色错误提示。
    /// </summary>
    public static string? ShowTagRenameDialog(Window? owner, string oldTag, Func<string, string?>? validate = null)
    {
        var dialog = new Window
        {
            Title = "重命名标签",
            Width = 336,
            SizeToContent = SizeToContent.Height,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            ShowInTaskbar = false,
            Owner = owner,
            FontFamily = new FontFamily("Microsoft YaHei UI")
        };
        dialog.SetResourceReference(Window.BackgroundProperty, "WarmCanvas");
        dialog.SetResourceReference(Window.ForegroundProperty, "WarmInk");

        var shell = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 14, 16, 14) };
        shell.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        shell.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        var stack = new StackPanel();
        var title = new TextBlock { Text = $"重命名标签 #{oldTag}", FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) };
        stack.Children.Add(title);

        var input = new TextBox
        {
            Text = oldTag,
            FontSize = 13,
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 6)
        };
        input.SetResourceReference(Control.BackgroundProperty, "WarmCanvas");
        input.SetResourceReference(Control.ForegroundProperty, "WarmInk");
        input.SetResourceReference(Control.BorderBrushProperty, "WarmBorder");
        stack.Children.Add(input);

        var errorText = new TextBlock
        {
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 0, 10),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        errorText.SetResourceReference(TextBlock.ForegroundProperty, "WarmDanger");
        stack.Children.Add(errorText);

        string? result = null;
        void TryConfirm()
        {
            var candidate = input.Text.Trim().TrimStart('#').Trim('/');
            if (string.IsNullOrWhiteSpace(candidate))
            {
                errorText.Text = "标签名称不能为空。";
                errorText.Visibility = Visibility.Visible;
                return;
            }
            if (candidate.Any(char.IsWhiteSpace))
            {
                errorText.Text = "标签名称不能包含空格。";
                errorText.Visibility = Visibility.Visible;
                return;
            }
            if (validate != null && validate(candidate) is { Length: > 0 } err)
            {
                errorText.Text = err;
                errorText.Visibility = Visibility.Visible;
                return;
            }
            result = candidate;
            dialog.Close();
        }

        input.TextChanged += (_, _) =>
        {
            if (errorText.Visibility == Visibility.Visible) errorText.Visibility = Visibility.Collapsed;
        };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 4, 0, 0) };
        buttons.Children.Add(CreatePillButton("取消", () => dialog.Close(), focusable: true));
        var confirmBtn = CreatePillButton("确认重命名", TryConfirm, primary: true, focusable: true);
        confirmBtn.Margin = new Thickness(0);
        buttons.Children.Add(confirmBtn);
        stack.Children.Add(buttons);

        input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; TryConfirm(); }
            else if (e.Key == Key.Escape) dialog.Close();
        };

        shell.Child = stack;
        dialog.Content = shell;
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        _openPopupCount++;
        try { dialog.ShowDialog(); }
        finally { if (_openPopupCount > 0) _openPopupCount--; }
        return string.IsNullOrWhiteSpace(result) ? null : result;
    }

    /// <summary>
    /// 轻量二次确认弹窗（用于清空回收站等不可逆操作防误触）。
    /// </summary>
    public static bool ShowConfirmDialog(Window? owner, string title, string message, string confirmLabel, bool danger = true)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 340,
            SizeToContent = SizeToContent.Height,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            ShowInTaskbar = false,
            Owner = owner,
            FontFamily = new FontFamily("Microsoft YaHei UI")
        };
        dialog.SetResourceReference(Window.BackgroundProperty, "WarmCanvas");
        dialog.SetResourceReference(Window.ForegroundProperty, "WarmInk");

        var shell = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 14, 16, 14) };
        shell.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        shell.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        var desc = new TextBlock { Text = message, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) };
        desc.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        stack.Children.Add(desc);

        var confirmed = false;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(CreatePillButton("取消", () => dialog.Close(), focusable: true));
        var okBtn = CreatePillButton(confirmLabel, () => { confirmed = true; dialog.Close(); }, primary: !danger, danger: danger, focusable: true);
        if (danger)
        {
            okBtn.SetResourceReference(Control.BackgroundProperty, "WarmDangerSurface");
            okBtn.SetResourceReference(Control.BorderBrushProperty, "WarmDanger");
        }
        okBtn.Margin = new Thickness(0);
        buttons.Children.Add(okBtn);
        stack.Children.Add(buttons);

        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.Close(); };
        shell.Child = stack;
        dialog.Content = shell;
        _openPopupCount++;
        try { dialog.ShowDialog(); }
        finally { if (_openPopupCount > 0) _openPopupCount--; }
        return confirmed;
    }

    /// <summary>轻量提示/选择弹窗：返回是否点击了主按钮。</summary>
    public static bool ShowChoiceDialog(Window? owner, string title, string message, string primaryLabel, string? secondaryLabel)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 380,
            SizeToContent = SizeToContent.Height,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            ShowInTaskbar = false,
            Owner = owner,
            FontFamily = new FontFamily("Microsoft YaHei UI")
        };
        dialog.SetResourceReference(Window.BackgroundProperty, "WarmCanvas");
        dialog.SetResourceReference(Window.ForegroundProperty, "WarmInk");

        var shell = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 14, 16, 14) };
        shell.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        shell.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        var desc = new TextBlock { Text = message, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) };
        desc.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        stack.Children.Add(desc);

        var primary = false;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        if (secondaryLabel != null)
            buttons.Children.Add(CreatePillButton(secondaryLabel, () => dialog.Close(), focusable: true));
        var primaryBtn = CreatePillButton(primaryLabel, () => { primary = true; dialog.Close(); }, primary: true, focusable: true);
        primaryBtn.Margin = new Thickness(0);
        buttons.Children.Add(primaryBtn);
        stack.Children.Add(buttons);

        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.Close(); };
        shell.Child = stack;
        dialog.Content = shell;
        dialog.Loaded += (_, _) => primaryBtn.Focus();
        _openPopupCount++;
        try { dialog.ShowDialog(); }
        finally { if (_openPopupCount > 0) _openPopupCount--; }
        return primary;
    }

    public static (Border Container, TextBox Input) CreateSearchBox(string placeholder, Action<string> onChanged, double fontSize = 12.5, double height = 30)
    {
        var container = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Height = height,
            Padding = new Thickness(9, 0, 6, 0)
        };
        container.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        container.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = CreateGlyph(SearchGlyph, 13.5, "WarmMuted", 1.5);
        icon.Margin = new Thickness(0, 0, 7, 0);
        Grid.SetColumn(icon, 0);
        grid.Children.Add(icon);

        var textHost = new Grid { VerticalAlignment = VerticalAlignment.Center };
        var input = new TextBox
        {
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            FontSize = fontSize,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(0)
        };
        input.SetResourceReference(Control.ForegroundProperty, "WarmInk");
        input.SetResourceReference(TextBox.CaretBrushProperty, "WarmAccent");

        var hint = new TextBlock
        {
            Text = placeholder,
            FontSize = fontSize,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Opacity = 0.72,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");

        textHost.Children.Add(input);
        textHost.Children.Add(hint);
        Grid.SetColumn(textHost, 1);
        grid.Children.Add(textHost);

        var clearBtn = new Button
        {
            Content = "×",
            Width = 20,
            Height = 20,
            FontSize = 13,
            Cursor = Cursors.Hand,
            Focusable = false,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Visibility = Visibility.Collapsed,
            Template = CreateFlatButtonTemplate(4)
        };
        clearBtn.SetResourceReference(Control.ForegroundProperty, "WarmMuted");
        clearBtn.Click += (_, _) =>
        {
            input.Text = "";
            input.Focus();
        };
        Grid.SetColumn(clearBtn, 2);
        grid.Children.Add(clearBtn);

        input.TextChanged += (_, _) =>
        {
            var hasText = !string.IsNullOrEmpty(input.Text);
            hint.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
            clearBtn.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
            onChanged(input.Text);
        };
        input.GotKeyboardFocus += (_, _) => container.SetResourceReference(Border.BorderBrushProperty, "WarmAccent");
        input.LostKeyboardFocus += (_, _) => container.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        container.Child = grid;
        return (container, input);
    }
}
